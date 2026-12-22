using System.Diagnostics;
using DawaiSehat.Prescription.Data;
using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Extraction;
using DawaiSehat.Prescription.Features.Matching;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Prescription.Features.Prescriptions;

public record PrescriptionSummary(Guid Id, string Status, DateTime CreatedAt, DateTime? ConfirmedAt);

/// <summary>Every error answer has this shape, for example { "error": "File is empty." }.</summary>
public record ApiError(string Error);

public record PrescriptionItemDto(
    Guid Id, int Position, string Name, string? Strength, string? Dose, int? TimesPerDay, string? Duration, string? FoodInstruction, string Status,
    MedicineMatchDto? Match);

/// <summary>The suggested catalog entry. It never replaces what was read: the caregiver decides.</summary>
public record MedicineMatchDto(
    Guid MedicineId, string BrandName, string GenericName, string Strength, string Form, double Confidence, bool LowConfidence, bool StrengthMismatch,
    bool StrengthUnverified, bool FormMismatch);

public record PrescriptionDetail(
    Guid Id, string Status, DateTime CreatedAt, DateTime? ConfirmedAt, string? FailureReason, string ContentType, int SizeBytes,
    List<PrescriptionItemDto> Items);

public static class PrescriptionEndpoints
{
    /// <summary>The photo itself may be 5 MB (see <see cref="UploadRules.MaxImageBytes"/>); the rest of the form needs a little room.</summary>
    private const long MaxRequestBytes = 6 * 1024 * 1024;

    public static void MapPrescriptions(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/prescriptions").RequireAuthorization();
        group.MapGet("/", ListMine);
        group.MapPost("/", Upload); // no antiforgery: the form is read by hand, not bound, and callers use a Bearer token (no cookie)
        group.MapGet("/{id:guid}", GetOne);
        group.MapGet("/{id:guid}/image", GetImage);
        group.MapDelete("/{id:guid}", Delete);
        group.MapReview(); // item status and confirm
    }

    // Only the caller's own prescriptions, newest first.
    private static async Task<IResult> ListMine(HttpContext http, PrescriptionDbContext db, CancellationToken ct)
    {
        if (CurrentCaregiver.Id(http.User) is not { } caregiverId) return Results.Unauthorized();

        var items = await db.Prescriptions
            .Where(p => p.CaregiverId == caregiverId)
            .OrderByDescending(p => p.CreatedAt)
            .Select(p => new PrescriptionSummary(p.Id, p.Status.ToString(), p.CreatedAt, p.ConfirmedAt))
            .ToListAsync(ct);
        return Results.Ok(items);
    }

    /// <summary>
    /// Upload a photo (multipart field "file") and read it. Order of the checks: reader configured (503), daily limit (429,
    /// a cheap look at the counter BEFORE the body is read), file rules (400/413/415), then the limit is counted for real
    /// together with saving the photo in one transaction (429 again if a parallel upload took the last place).
    /// If the READER fails, the photo is kept with status Failed and the answer is still 201: the caregiver can see
    /// the failure, look at the photo and delete it. Prescription content is never logged.
    /// </summary>
    private static async Task<IResult> Upload(
        HttpContext http, PrescriptionDbContext db, IConfiguration config, TimeProvider time, ILoggerFactory loggers,
        [FromServices] IPrescriptionReader? reader, ItemMatcher matcher, CancellationToken ct) // [FromServices]: without it an unregistered interface would be read from the body
    {
        if (CurrentCaregiver.Id(http.User) is not { } caregiverId) return Results.Unauthorized();
        if (reader is null) return Error(StatusCodes.Status503ServiceUnavailable, "Prescription reading is not configured.");

        var now = time.GetUtcNow().UtcDateTime;
        var day = DateOnly.FromDateTime(now);
        var limit = config.GetValue("Prescriptions:DailyUploadLimit", 20); // 0 = off
        if (limit > 0 && await db.UploadCounters.AnyAsync(c => c.CaregiverId == caregiverId && c.Day == day && c.Count >= limit, ct))
        {
            return TooManyUploads(http, now);
        }

        // Kestrel then refuses a bigger body (413) while it is read.
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit) bodyLimit.MaxRequestBodySize = MaxRequestBytes;

        var (file, fileError) = await ReadUploadAsync(http, ct);
        if (fileError is not null) return fileError;

        var draft = new PrescriptionDraft
        {
            Id = Guid.NewGuid(),
            CaregiverId = caregiverId,
            Image = file!.Bytes,
            ContentType = file.ContentType,
            SizeBytes = file.Bytes.Length,
            Status = PrescriptionStatus.Draft,
            CreatedAt = now,
        };
        if (!await TrySaveNewDraftAsync(db, draft, caregiverId, day, limit, ct)) return TooManyUploads(http, now);

        var logger = loggers.CreateLogger("DawaiSehat.Prescription.Upload");
        var (result, errorType, statusCode, durationMs) = await RunReaderAsync(reader, draft, ct);

        // CancellationToken.None: even if the caller disconnected, the outcome (Ready or Failed) must be saved.
        var items = result is null ? [] : ExtractedMedicineCleaner.Clean(result.Items);
        ApplyOutcome(draft, items, errorType);
        db.ExtractionRuns.Add(new ExtractionRun
        {
            Id = Guid.NewGuid(),
            PrescriptionId = draft.Id,
            Model = result?.Model ?? reader.ModelName,
            InputTokens = result?.InputTokens ?? 0,
            OutputTokens = result?.OutputTokens ?? 0,
            DurationMs = durationMs,
            ErrorType = draft.FailureReason,
            CreatedAt = time.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(CancellationToken.None);

        // After the save on purpose: whatever happens while matching, the read medicines are already stored.
        await matcher.MatchAsync(draft); // no request token: matching has its own time budget

        // Ids, sizes, counts, the error type and the HTTP status number only.
        logger.LogInformation("Prescription {PrescriptionId} uploaded: {SizeBytes} bytes, status {Status}, {ItemCount} items, {DurationMs} ms, error {ErrorType}, reader status {StatusCode}",
            draft.Id, draft.SizeBytes, draft.Status, draft.Items.Count, durationMs, draft.FailureReason ?? "none", statusCode);
        return Results.Created($"/prescriptions/{draft.Id}", await ToDetailAsync(draft, db, config, CancellationToken.None));
    }

    /// <summary>
    /// Counts the upload and saves the draft in ONE transaction. The counter row is increased only while it is below the
    /// limit, in one SQL statement (INSERT ... ON CONFLICT DO UPDATE ... WHERE count &lt; limit), so parallel uploads of the
    /// same caregiver cannot get past the limit: the database serialises them on the counter row. 0 rows changed = limit
    /// reached. The counter never goes down, so deleting a prescription does not give the place back.
    /// </summary>
    private static async Task<bool> TrySaveNewDraftAsync(PrescriptionDbContext db, PrescriptionDraft draft, Guid caregiverId, DateOnly day, int limit, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (limit > 0)
        {
            var changed = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO upload_counters (caregiver_id, day, count) VALUES ({caregiverId}, {day}, 1)
                ON CONFLICT (caregiver_id, day) DO UPDATE SET count = upload_counters.count + 1 WHERE upload_counters.count < {limit}
                """, ct);
            if (changed == 0) return false; // leaving without Commit rolls the transaction back
        }
        db.Prescriptions.Add(draft);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static IResult TooManyUploads(HttpContext http, DateTime now)
    {
        http.Response.Headers.RetryAfter = ((int)Math.Ceiling((now.Date.AddDays(1) - now).TotalSeconds)).ToString();
        return Error(StatusCodes.Status429TooManyRequests, "Daily upload limit reached. Try again tomorrow.");
    }

    private static async Task<(ReaderResult? Result, string? ErrorType, int? StatusCode, int DurationMs)> RunReaderAsync(
        IPrescriptionReader reader, PrescriptionDraft draft, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await reader.ReadAsync(draft.Image, draft.ContentType, ct);
            return (result, null, null, (int)stopwatch.ElapsedMilliseconds);
        }
        catch (PrescriptionReaderException ex)
        {
            return (null, ex.ErrorType, ex.StatusCode, (int)stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (null, "Cancelled", null, (int)stopwatch.ElapsedMilliseconds);
        }
        catch (Exception)
        {
            return (null, "ReaderError", null, (int)stopwatch.ElapsedMilliseconds); // the exception text is not stored: it could hold content
        }
    }

    private static void ApplyOutcome(PrescriptionDraft draft, List<ExtractedMedicine> items, string? errorType)
    {
        if (errorType is not null)
        {
            draft.Status = PrescriptionStatus.Failed;
            draft.FailureReason = ReaderErrorTypes.Normalize(errorType);
            return;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = new PrescriptionItem
            {
                // No Id here on purpose: a new item with an empty key is seen as NEW when it is added to draft.Items (EF makes the key).
                // With a ready Guid, EF would think the item already exists and try an UPDATE.
                Position = i + 1,
                ExtractedName = items[i].Name,
                Strength = items[i].Strength,
                Dose = items[i].Dose,
                Times = items[i].TimesPerDay?.ToString(),
                Duration = items[i].Duration,
                FoodInstruction = items[i].Food,
                Status = PrescriptionItemStatus.Pending,
            };
            draft.Items.Add(item);
        }
        draft.Status = PrescriptionStatus.Ready;
    }

    private static async Task<(ValidatedImage? File, IResult? Error)> ReadUploadAsync(HttpContext http, CancellationToken ct)
    {
        if (!http.Request.HasFormContentType)
        {
            return (null, Error(StatusCodes.Status415UnsupportedMediaType, "Send the photo as multipart/form-data with the field \"file\"."));
        }

        IFormFile? file;
        try
        {
            var form = await http.Request.ReadFormAsync(ct);
            file = form.Files.GetFile("file");
        }
        catch (BadHttpRequestException ex)
        {
            return (null, Error(ex.StatusCode, ex.StatusCode == StatusCodes.Status413PayloadTooLarge ? "Upload is too large." : "The upload could not be read."));
        }
        catch (InvalidDataException)
        {
            return (null, Error(StatusCodes.Status400BadRequest, "The upload could not be read."));
        }

        if (UploadRules.CheckHeader(file) is { } headerError) return (null, Error(headerError.Status, headerError.Message));

        await using var stream = file!.OpenReadStream();
        var bytes = new byte[file.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        var contentType = UploadRules.CanonicalContentType(file.ContentType)!;
        if (!UploadRules.MagicBytesMatch(bytes, contentType))
        {
            return (null, Error(StatusCodes.Status415UnsupportedMediaType, "The file is not a real JPEG or PNG image."));
        }
        return (new ValidatedImage(bytes, contentType), null);
    }

    private static async Task<IResult> GetOne(Guid id, HttpContext http, PrescriptionDbContext db, IConfiguration config, CancellationToken ct)
    {
        if (CurrentCaregiver.Id(http.User) is not { } caregiverId) return Results.Unauthorized();

        var draft = await db.Prescriptions.AsNoTracking().Include(p => p.Items)
            .FirstOrDefaultAsync(p => p.Id == id && p.CaregiverId == caregiverId, ct);
        return draft is null ? Results.NotFound() : Results.Ok(await ToDetailAsync(draft, db, config, ct)); // foreign and missing look the same
    }

    private static async Task<IResult> GetImage(Guid id, HttpContext http, PrescriptionDbContext db, CancellationToken ct)
    {
        if (CurrentCaregiver.Id(http.User) is not { } caregiverId) return Results.Unauthorized();

        var photo = await db.Prescriptions.AsNoTracking()
            .Where(p => p.Id == id && p.CaregiverId == caregiverId)
            .Select(p => new { p.Image, p.ContentType })
            .FirstOrDefaultAsync(ct);
        if (photo is null) return Results.NotFound();

        // Health data: no shared caches, and the browser must not guess another type from the bytes.
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(photo.Image, photo.ContentType);
    }

    // Items and extraction runs go with it (foreign keys with ON DELETE CASCADE in the database).
    private static async Task<IResult> Delete(Guid id, HttpContext http, PrescriptionDbContext db, CancellationToken ct)
    {
        if (CurrentCaregiver.Id(http.User) is not { } caregiverId) return Results.Unauthorized();

        var deleted = await db.Prescriptions.Where(p => p.Id == id && p.CaregiverId == caregiverId).ExecuteDeleteAsync(ct);
        return deleted == 0 ? Results.NotFound() : Results.NoContent();
    }

    // The matched catalog rows are read in one query.
    internal static async Task<PrescriptionDetail> ToDetailAsync(PrescriptionDraft p, PrescriptionDbContext db, IConfiguration config, CancellationToken ct)
    {
        var ids = p.Items.Where(i => i.MatchedMedicineId != null).Select(i => i.MatchedMedicineId!.Value).Distinct().ToList();
        var catalog = ids.Count == 0 ? [] : await db.MedicineCatalog.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var threshold = config.GetValue("Prescriptions:LowConfidenceThreshold", MatchSafety.DefaultLowConfidenceThreshold);

        return new PrescriptionDetail(
            p.Id, p.Status.ToString(), p.CreatedAt, p.ConfirmedAt, p.FailureReason, p.ContentType, p.SizeBytes,
            p.Items.OrderBy(i => i.Position).Select(i => new PrescriptionItemDto(
                i.Id, i.Position, i.ExtractedName, i.Strength, i.Dose, int.TryParse(i.Times, out var times) ? times : null,
                i.Duration, i.FoodInstruction, i.Status.ToString(), ToMatch(i, catalog, threshold))).ToList());
    }

    private static MedicineMatchDto? ToMatch(PrescriptionItem item, Dictionary<Guid, MedicineCatalogItem> catalog, double threshold)
    {
        if (item.MatchedMedicineId is not { } id || !catalog.TryGetValue(id, out var medicine)) return null;
        var safe = new SafeMatch(item.Confidence ?? 0, item.StrengthMismatch, item.StrengthUnverified, item.FormMismatch);
        return new MedicineMatchDto(
            medicine.Id, medicine.BrandName, medicine.GenericName, medicine.Strength, medicine.Form,
            safe.Confidence, MatchSafety.IsLowConfidence(safe, threshold), safe.StrengthMismatch, safe.StrengthUnverified, safe.FormMismatch);
    }

    internal static IResult Error(int status, string message) => Results.Json(new ApiError(message), statusCode: status);
}
