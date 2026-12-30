using System.Globalization;
using System.Security.Claims;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Patients;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Features.Adherence;

public static class AdherenceEndpoints
{
    public const int DefaultDays = 7;
    public const int MaxDays = 14; // dose_status is kept 90 days (retention), so 14 is always safe

    public static void MapAdherence(this IEndpointRouteBuilder app)
    {
        app.MapGet("/patients/{id:guid}/adherence", Get).RequireAuthorization();
    }

    // Never log names or medicines in this handler. Archived patients are allowed: the view is read-only.
    private static async Task<IResult> Get(
        Guid id, ClaimsPrincipal principal, CareDbContext db, TimeProvider clock, int? days = null)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();

        var count = days ?? DefaultDays;
        if (count < 1 || count > MaxDays)
            return Results.BadRequest(new { error = $"days must be between 1 and {MaxDays}." });

        // Ownership in the query itself: a foreign or missing patient is the same 404.
        var patient = await db.Patients.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && p.CaregiverId == caregiverId);
        if (patient is null) return Results.NotFound(new { error = "Patient not found." });

        var now = clock.GetUtcNow();
        var zone = PatientSchedules.ZoneOf(patient);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);

        // Query 1: the patient's medicines with their schedules.
        var medications = await db.Medications.AsNoTracking().Include(m => m.Schedules)
            .Where(m => m.PatientId == id).ToListAsync();

        // Query 2: the outcomes of the whole range. A local day is at most 25 hours long and starts at most 14 hours from
        // UTC midnight, so two extra days on each side always cover it; the exact doses are matched by their moment.
        var from = now.AddDays(-(count + 2));
        var until = now.AddDays(2);
        var recorded = await db.DoseStatuses.AsNoTracking()
            .Where(s => s.PatientId == id && s.ScheduledAt >= from && s.ScheduledAt <= until)
            .ToListAsync();
        var byMoment = recorded.ToDictionary(s => s.ScheduledAt.ToUniversalTime(), s => s.Status);

        var entries = medications.SelectMany(PatientSchedules.ToEntries).ToList();
        var result = AdherenceCalculator.Calculate(entries, zone, today, count, now, byMoment);

        return Results.Ok(AdherenceResponse.From(patient, result));
    }
}

public record AdherenceDoseResponse(DateTimeOffset ScheduledAt, string LocalTime, string Medicines, string Status);

public record AdherenceDayResponse(
    string Date, int Taken, int Missed, int NoRecord, int Upcoming, int Waiting, IReadOnlyList<AdherenceDoseResponse> Doses);

/// <summary>Days are newest first; Date is the patient's local date "yyyy-MM-dd". AdherencePercent is null with fewer than 3 answered (Taken + Missed) doses; it is rounded down.</summary>
public record AdherenceResponse(
    Guid PatientId, string TimeZone, int TakenCount, int MissedCount, int NoRecordCount, int AnsweredCount,
    int? AdherencePercent, IReadOnlyList<AdherenceDayResponse> Days)
{
    public static AdherenceResponse From(Patient patient, AdherenceResult r) => new(
        patient.Id, PatientSchedules.ZoneOf(patient).Id, r.TakenCount, r.MissedCount, r.NoRecordCount,
        r.AnsweredCount, r.AdherencePercent,
        r.Days.Select(d => new AdherenceDayResponse(
            d.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), d.Taken, d.Missed, d.NoRecord, d.Upcoming, d.Waiting,
            d.Doses.Select(x => new AdherenceDoseResponse(
                x.ScheduledAt, x.LocalTime.ToString("HH:mm", CultureInfo.InvariantCulture), x.Medicines, x.Status)).ToList())).ToList());
}
