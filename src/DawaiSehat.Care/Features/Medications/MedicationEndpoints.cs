using System.Security.Claims;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Data.Outbox;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Patients;
using DawaiSehat.Contracts;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Features.Medications;

public static class MedicationEndpoints
{
    // Same answer for "does not exist" and "belongs to someone else", so ids cannot be probed (404, not 403).
    private static IResult PatientNotFound() => Results.NotFound(new { error = "Patient not found." });

    private static IResult MedicationNotFound() => Results.NotFound(new { error = "Medicine not found." });

    public static void MapMedications(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/patients/{patientId:guid}/medications").RequireAuthorization();
        group.MapPost("/", Create);
        group.MapGet("/", List);
        group.MapDelete("/{id:guid}", Delete);
    }

    // The ownership check, used first by every endpoint: the patient must be this caregiver's.
    // The caregiver id comes only from the token. Never log medicine or patient data in these handlers.
    private static Task<Patient?> FindOwnPatient(CareDbContext db, Guid patientId, Guid caregiverId) =>
        db.Patients.AsNoTracking().SingleOrDefaultAsync(p => p.Id == patientId && p.CaregiverId == caregiverId);

    private static async Task<IResult> Create(
        Guid patientId, CreateMedicationRequest request, ClaimsPrincipal principal, CareDbContext db, TimeProvider clock)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();
        if (await FindOwnPatient(db, patientId, caregiverId) is not { } patient) return PatientNotFound();

        // "Today" depends on where the patient lives: 01:00 in Karachi is still yesterday in UTC.
        // A stored zone the server cannot resolve (for example missing tzdata) must not give a 500: use the default.
        // Startup already checks that the default resolves (see docs/deployment-handoff.md, tzdata).
        var zoneId = TimeZones.IsValidId(patient.TimeZone) ? patient.TimeZone : Patient.DefaultTimeZone;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);

        var errors = request.Validate(today);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        // Lock the patient row first: changes to one patient's medicines run one after another, so the snapshot
        // below is never stale and outbox rows are written in commit order. The lock is held until Commit.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await PatientLock.AcquireAsync(db, patientId);

        // Checked again inside the lock: an archive that ran at the same moment has committed by now.
        // An archived patient gets no new medicines (restore the patient first).
        var isActive = await db.Patients.AsNoTracking().Where(p => p.Id == patientId).Select(p => p.IsActive).SingleAsync();
        if (!isActive)
            return Results.Conflict(new { error = "This patient is archived. Restore the patient before adding medicines." });

        // The lock also makes count-then-insert safe for one patient: a parallel request waits for the lock, then counts
        // again and sees this insert. (Different patients do not block each other.)
        var count = await db.Medications.CountAsync(m => m.PatientId == patientId);
        if (count >= MedicationLimits.MaxMedicationsPerPatient)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["medication"] = [$"A patient can have at most {MedicationLimits.MaxMedicationsPerPatient} medicines."],
            });

        // CreatedAt is set inside the locked section, so its order matches the commit order for this patient.
        var medication = new Medication
        {
            Id = Guid.NewGuid(),
            PatientId = patientId,
            Name = request.Name!.Trim(),
            Strength = request.EffectiveStrength,
            DoseQuantity = request.DoseQuantity!.Value,
            Instructions = request.Instructions!,
            StartDate = request.EffectiveStartDate(today),
            EndDate = request.EndDate,
            CreatedAt = clock.GetUtcNow(),
            Schedules = request.ParsedTimes().Select(time => new MedicationSchedule
            {
                Id = Guid.NewGuid(),
                TimeOfDay = time,
                DaysOfWeek = request.EffectiveDays(),
            }).ToList(),
        };
        // The snapshot is all of the patient's medicines after this change. Saved in the same transaction as the medicine.
        var snapshot = await MedicationSnapshots.BuildAsync(db, patientId, added: medication);
        OutboxWriter.Add(db, new MedicationScheduleChanged(Guid.NewGuid(), medication.CreatedAt, patientId, snapshot));
        db.Medications.Add(medication); // the schedules are saved with it, in one transaction
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        return Results.Created($"/patients/{patientId}/medications/{medication.Id}", new { id = medication.Id });
    }

    private static async Task<IResult> List(Guid patientId, ClaimsPrincipal principal, CareDbContext db)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();
        if (await FindOwnPatient(db, patientId, caregiverId) is null) return PatientNotFound();

        var medications = await db.Medications
            .AsNoTracking()
            .Include(m => m.Schedules)
            .Where(m => m.PatientId == patientId)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync();

        return Results.Ok(medications.Select(MedicationResponse.From));
    }

    private static async Task<IResult> Delete(
        Guid patientId, Guid id, ClaimsPrincipal principal, CareDbContext db, TimeProvider clock)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();
        if (await FindOwnPatient(db, patientId, caregiverId) is null) return PatientNotFound();

        // Same lock as Create: one patient's changes run one after another (see Create).
        await using var transaction = await db.Database.BeginTransactionAsync();
        await PatientLock.AcquireAsync(db, patientId);

        // PatientId is part of the lookup, so a medicine of another patient is "not found" even with a real id.
        var medication = await db.Medications.SingleOrDefaultAsync(m => m.Id == id && m.PatientId == patientId);
        if (medication is null) return MedicationNotFound();

        // The snapshot leaves out the deleted medicine (it is still in the database until SaveChanges).
        var snapshot = await MedicationSnapshots.BuildAsync(db, patientId, excludeMedicationId: id);
        OutboxWriter.Add(db, new MedicationScheduleChanged(Guid.NewGuid(), clock.GetUtcNow(), patientId, snapshot));
        db.Medications.Remove(medication); // the database deletes its schedules (ON DELETE CASCADE)
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return Results.NoContent();
    }
}
