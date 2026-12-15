using System.Security.Claims;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Data.Outbox;
using DawaiSehat.Care.Domain;
using DawaiSehat.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DawaiSehat.Care.Features.Patients;

public static class PatientEndpoints
{
    // PostgreSQL error code for "unique constraint violated".
    private const string UniqueViolation = "23505";

    // ... and "foreign key violated" (the caregiver no longer exists).
    private const string ForeignKeyViolation = "23503";

    // One answer for "does not exist" and "belongs to someone else", so a caregiver cannot find out
    // which patient ids exist (404, not 403).
    private static IResult PatientNotFound() => Results.NotFound(new { error = "Patient not found." });

    private static IResult NumberTaken() =>
        Results.Conflict(new { error = "A patient with this WhatsApp number already exists." });

    public static void MapPatients(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/patients").RequireAuthorization();
        group.MapPost("/", Create);
        group.MapGet("/", List);
        group.MapGet("/{id:guid}", Get);
        group.MapPut("/{id:guid}", Update);
        group.MapPost("/{id:guid}/archive", Archive);
        group.MapPost("/{id:guid}/restore", Restore);
    }

    // Never log patient names or numbers in these handlers.
    private static async Task<IResult> Create(
        CreatePatientRequest request, ClaimsPrincipal principal, CareDbContext db, TimeProvider clock)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();

        var errors = request.Validate();
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            CaregiverId = caregiverId,
            Name = request.Name!.Trim(),
            WhatsappNumber = request.WhatsappNumber!,
            Language = request.Language!,
            TimeZone = request.EffectiveTimeZone,
            IsActive = true,
            CreatedAt = clock.GetUtcNow(),
        };
        db.Patients.Add(patient);
        // The event is saved in the same SaveChangesAsync (one transaction): no patient without its event, no event without its patient.
        OutboxWriter.Add(db, new PatientRegistered(
            Guid.NewGuid(), patient.CreatedAt, patient.Id, patient.Name, patient.WhatsappNumber,
            patient.Language, patient.TimeZone, patient.IsActive));

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: UniqueViolation })
        {
            // No "is the number free?" check first: two requests at the same moment would both pass it.
            // The unique index decides, and the loser gets the same 409.
            return await NumberTakenAsync(db, caregiverId, patient.WhatsappNumber);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: ForeignKeyViolation })
        {
            // The token is still valid but the caregiver row is gone (deleted): treat the token as no longer good.
            return Results.Unauthorized();
        }

        return Results.Created($"/patients/{patient.Id}", new { id = patient.Id });
    }

    // 409 after the unique index said "taken". If the number belongs to an ARCHIVED patient of the SAME caregiver,
    // say so (the caregiver can restore that patient). For anyone else keep the plain message, so a caregiver
    // learns nothing about another caregiver's archived patients.
    private static async Task<IResult> NumberTakenAsync(CareDbContext db, Guid caregiverId, string number)
    {
        var ownArchived = await db.Patients.AsNoTracking()
            .AnyAsync(p => p.WhatsappNumber == number && p.CaregiverId == caregiverId && !p.IsActive);
        return ownArchived
            ? Results.Conflict(new { error = "A patient with this WhatsApp number is archived. Show archived patients and restore it." })
            : NumberTaken();
    }

    private static async Task<IResult> List(ClaimsPrincipal principal, CareDbContext db, bool includeArchived = false)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();

        // Filter by owner in the query itself, so other caregivers' rows are never loaded.
        // Archived patients (IsActive = false) are hidden unless ?includeArchived=true.
        var patients = await db.Patients
            .AsNoTracking()
            .Where(p => p.CaregiverId == caregiverId && (includeArchived || p.IsActive))
            .OrderByDescending(p => p.CreatedAt)
            .ThenBy(p => p.Id)
            .ToListAsync();

        return Results.Ok(patients.Select(PatientResponse.From));
    }

    private static async Task<IResult> Get(Guid id, ClaimsPrincipal principal, CareDbContext db)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();

        var patient = await db.Patients
            .AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == id && p.CaregiverId == caregiverId);

        return patient is null ? PatientNotFound() : Results.Ok(PatientResponse.From(patient));
    }

    // Edit name, language and time zone. The WhatsApp number is not part of the request and never changes.
    // A time-zone change only affects doses that are not yet due: Reminder reads the zone every tick.
    private static async Task<IResult> Update(
        Guid id, UpdatePatientRequest request, ClaimsPrincipal principal, CareDbContext db, TimeProvider clock)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();
        if (!await OwnsPatient(db, id, caregiverId)) return PatientNotFound();

        var errors = request.Validate();
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var name = request.Name!.Trim();
        return await ChangeAsync(db, clock, id, caregiverId, patient =>
        {
            var changed = patient.Name != name || patient.Language != request.Language || patient.TimeZone != request.EffectiveTimeZone;
            patient.Name = name;
            patient.Language = request.Language!;
            patient.TimeZone = request.EffectiveTimeZone;
            return changed;
        });
    }

    // Archive = IsActive false. Nothing is deleted. Archiving an already archived patient answers 200 and
    // publishes no new event (same for restore): the result is what the caller asked for, and nothing changed.
    private static Task<IResult> Archive(Guid id, ClaimsPrincipal principal, CareDbContext db, TimeProvider clock) =>
        SetActiveAsync(id, false, principal, db, clock);

    private static Task<IResult> Restore(Guid id, ClaimsPrincipal principal, CareDbContext db, TimeProvider clock) =>
        SetActiveAsync(id, true, principal, db, clock);

    private static async Task<IResult> SetActiveAsync(
        Guid id, bool isActive, ClaimsPrincipal principal, CareDbContext db, TimeProvider clock)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();
        if (!await OwnsPatient(db, id, caregiverId)) return PatientNotFound();

        return await ChangeAsync(db, clock, id, caregiverId, patient =>
        {
            var changed = patient.IsActive != isActive;
            patient.IsActive = isActive;
            return changed;
        });
    }

    private static Task<bool> OwnsPatient(CareDbContext db, Guid id, Guid caregiverId) =>
        db.Patients.AsNoTracking().AnyAsync(p => p.Id == id && p.CaregiverId == caregiverId);

    // The shared part of edit, archive and restore: lock the patient row, load it, apply the change and, only when
    // something really changed, write the outbox row in the same transaction. The event is the existing
    // PatientRegistered with a NEW event id and a new OccurredAt (Reminder treats it as "latest values of this patient").
    private static async Task<IResult> ChangeAsync(
        CareDbContext db, TimeProvider clock, Guid id, Guid caregiverId, Func<Patient, bool> apply)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await PatientLock.AcquireAsync(db, id);

        // Loaded AFTER the lock, so we never change values that a parallel request has just changed.
        var patient = await db.Patients.SingleOrDefaultAsync(p => p.Id == id && p.CaregiverId == caregiverId);
        if (patient is null) return PatientNotFound();

        if (apply(patient))
        {
            OutboxWriter.Add(db, new PatientRegistered(
                Guid.NewGuid(), clock.GetUtcNow(), patient.Id, patient.Name, patient.WhatsappNumber,
                patient.Language, patient.TimeZone, patient.IsActive));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        return Results.Ok(PatientResponse.From(patient));
    }
}
