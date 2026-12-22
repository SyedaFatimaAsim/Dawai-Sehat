using System.Text.Json;
using DawaiSehat.Prescription.Data;
using DawaiSehat.Prescription.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DawaiSehat.Prescription.Features.Prescriptions;

/// <summary>
/// The confirm step: the caregiver records what happened to each read medicine, then confirms the prescription.
/// The dashboard adds medicines to Care itself; this service never edits what was read and calls no other service.
/// Both endpoints first lock the prescription row, so they run one after another for the same prescription and a
/// Confirmed prescription can never end up with a Pending item.
/// </summary>
public static class ReviewEndpoints
{
    public static void MapReview(this RouteGroupBuilder prescriptions)
    {
        prescriptions.MapPost("/{id:guid}/items/{itemId:guid}/status", SetItemStatus);
        prescriptions.MapPost("/{id:guid}/confirm", Confirm);
    }

    // Body: { "status": "Added" | "Rejected" | "Pending" }.
    private static async Task<IResult> SetItemStatus(
        Guid id, Guid itemId, HttpContext http, PrescriptionDbContext db, IConfiguration config, CancellationToken ct)
    {
        if (CurrentCaregiver.Id(http.User) is not { } caregiverId) return Results.Unauthorized();
        if (await ReadStatusAsync(http.Request, ct) is not { } status)
        {
            return PrescriptionEndpoints.Error(StatusCodes.Status400BadRequest, "Status must be \"Added\", \"Rejected\" or \"Pending\".");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var draft = await LockAndLoadAsync(db, id, caregiverId, ct);
        var item = draft?.Items.FirstOrDefault(i => i.Id == itemId);
        if (draft is null || item is null) return Results.NotFound();

        if (draft.Status != PrescriptionStatus.Ready) return Conflict("Items can only be changed while the prescription is Ready.");
        // Added is final: the medicine already exists in Care, so it cannot be taken back here.
        if (item.Status == PrescriptionItemStatus.Added && status != PrescriptionItemStatus.Added)
        {
            return Conflict("An added medicine cannot be changed.");
        }

        item.Status = status;
        return await SaveAndShowAsync(draft, db, transaction, config, ct);
    }

    private static async Task<IResult> Confirm(
        Guid id, HttpContext http, PrescriptionDbContext db, IConfiguration config, TimeProvider time, CancellationToken ct)
    {
        if (CurrentCaregiver.Id(http.User) is not { } caregiverId) return Results.Unauthorized();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var draft = await LockAndLoadAsync(db, id, caregiverId, ct);
        if (draft is null) return Results.NotFound();

        // A repeated confirm changes nothing: ConfirmedAt stays the time of the first one.
        if (draft.Status != PrescriptionStatus.Confirmed)
        {
            if (ConfirmError(draft) is { } error) return Conflict(error);
            draft.Status = PrescriptionStatus.Confirmed;
            draft.ConfirmedAt = UtcNowInMicroseconds(time);
        }
        return await SaveAndShowAsync(draft, db, transaction, config, ct);
    }

    private static string? ConfirmError(PrescriptionDraft draft)
    {
        if (draft.Status != PrescriptionStatus.Ready) return "Only a Ready prescription can be confirmed.";
        if (draft.Items.Count == 0) return "There is nothing to confirm. Delete this prescription.";
        var undecided = draft.Items.Any(i => i.Status is PrescriptionItemStatus.Pending or PrescriptionItemStatus.Accepted);
        return undecided ? "Add or reject every medicine first." : null;
    }

    /// <summary>
    /// Locks the caller's prescription row until the transaction ends, then reads it. The read comes AFTER the lock
    /// on purpose: a request that had to wait sees what the earlier one saved. Null = missing or someone else's.
    /// </summary>
    private static async Task<PrescriptionDraft?> LockAndLoadAsync(PrescriptionDbContext db, Guid id, Guid caregiverId, CancellationToken ct)
    {
        var locked = await db.Database
            .SqlQuery<Guid>($"SELECT id FROM prescriptions WHERE id = {id} AND caregiver_id = {caregiverId} FOR UPDATE")
            .ToListAsync(ct);
        return locked.Count == 0 ? null : await db.Prescriptions.Include(p => p.Items).SingleAsync(p => p.Id == id, ct);
    }

    private static async Task<IResult> SaveAndShowAsync(
        PrescriptionDraft draft, PrescriptionDbContext db, IDbContextTransaction transaction, IConfiguration config, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Results.Ok(await PrescriptionEndpoints.ToDetailAsync(draft, db, config, ct));
    }

    /// <summary>
    /// Reads the body by hand so that every bad body gets the usual ApiError answer. Only the three exact words are
    /// accepted: no numbers, no other casing and not "Accepted".
    /// </summary>
    private static async Task<PrescriptionItemStatus?> ReadStatusAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasJsonContentType()) return null;
        try
        {
            var body = await request.ReadFromJsonAsync<JsonElement>(ct);
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("status", out var status)) return null;
            if (status.ValueKind != JsonValueKind.String) return null;
            return status.GetString() switch
            {
                "Added" => PrescriptionItemStatus.Added,
                "Rejected" => PrescriptionItemStatus.Rejected,
                "Pending" => PrescriptionItemStatus.Pending,
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // PostgreSQL keeps microseconds. Cutting here makes the first answer show the same time as every later one.
    private static DateTime UtcNowInMicroseconds(TimeProvider time)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    private static IResult Conflict(string message) => PrescriptionEndpoints.Error(StatusCodes.Status409Conflict, message);
}
