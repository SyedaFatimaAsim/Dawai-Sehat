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
            return NumberTaken();
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: ForeignKeyViolation })
        {
            // The token is still valid but the caregiver row is gone (deleted): treat the token as no longer good.
            return Results.Unauthorized();
        }

        return Results.Created($"/patients/{patient.Id}", new { id = patient.Id });
    }

    private static async Task<IResult> List(ClaimsPrincipal principal, CareDbContext db)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();

        // Filter by owner in the query itself, so other caregivers' rows are never loaded.
        var patients = await db.Patients
            .AsNoTracking()
            .Where(p => p.CaregiverId == caregiverId)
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
}
