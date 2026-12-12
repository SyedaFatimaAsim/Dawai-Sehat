using System.Globalization;
using System.Security.Claims;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Patients;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Features.Today;

public static class TodayEndpoints
{
    public static void MapToday(this IEndpointRouteBuilder app)
    {
        app.MapGet("/today", Get).RequireAuthorization();
    }

    // Never log names or medicines in this handler.
    private static async Task<IResult> Get(ClaimsPrincipal principal, CareDbContext db, TimeProvider clock)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();

        var now = clock.GetUtcNow();

        // Only this caregiver's patients, filtered in the query itself. Inactive patients get no reminders, so a
        // "Waiting" for them would be wrong: they are left out.
        var patients = await db.Patients.AsNoTracking()
            .Where(p => p.CaregiverId == caregiverId && p.IsActive)
            .OrderBy(p => p.Name).ThenBy(p => p.Id)
            .ToListAsync();
        if (patients.Count == 0) return Results.Ok(Array.Empty<TodayPatientResponse>());

        var patientIds = patients.Select(p => p.Id).ToList();
        var medications = await db.Medications.AsNoTracking().Include(m => m.Schedules)
            .Where(m => patientIds.Contains(m.PatientId))
            .ToListAsync();

        // A local day is at most 25 hours long and starts at most 14 hours from UTC midnight, so two days either side of
        // "now" always cover today. The exact doses of today are picked from this list by their moment.
        var from = now.AddDays(-2);
        var until = now.AddDays(2);
        var recorded = await db.DoseStatuses.AsNoTracking()
            .Where(s => patientIds.Contains(s.PatientId) && s.ScheduledAt >= from && s.ScheduledAt <= until)
            .ToListAsync();
        var statusByDose = recorded.ToDictionary(s => (s.PatientId, s.ScheduledAt.ToUniversalTime()), s => s.Status);

        var result = patients.Select(patient =>
        {
            var zone = ZoneOf(patient);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            var entries = medications.Where(m => m.PatientId == patient.Id).SelectMany(ToEntries);

            var doses = DayPlan.ForDate(today, zone, entries).Select(dose =>
            {
                statusByDose.TryGetValue((patient.Id, dose.ScheduledAt), out var status);
                return new TodayDoseResponse(
                    dose.ScheduledAt,
                    dose.LocalTime.ToString("HH:mm", CultureInfo.InvariantCulture),
                    dose.Medicines,
                    TodayStatus.Resolve(dose.ScheduledAt, status, now));
            }).ToList();

            return new TodayPatientResponse(patient.Id, patient.Name, doses);
        }).ToList();

        return Results.Ok(result);
    }

    // A stored zone the server cannot resolve must not give a 500: use the default (start-up checks that it resolves).
    private static TimeZoneInfo ZoneOf(Patient patient) =>
        TimeZoneInfo.FindSystemTimeZoneById(TimeZones.IsValidId(patient.TimeZone) ? patient.TimeZone : Patient.DefaultTimeZone);

    private static IEnumerable<ScheduleEntry> ToEntries(Medication m) =>
        m.Schedules.Select(s => new ScheduleEntry(m.Name, m.Strength, m.StartDate, m.EndDate, s.TimeOfDay, s.DaysOfWeek));
}

/// <summary>One dose of today. LocalTime is the wall-clock time in the patient's time zone ("HH:mm"); Status is one of <see cref="TodayStatus"/>.</summary>
public record TodayDoseResponse(DateTimeOffset ScheduledAt, string LocalTime, string Medicines, string Status);

/// <summary>One patient with today's doses, earliest first. No phone numbers.</summary>
public record TodayPatientResponse(Guid PatientId, string PatientName, IReadOnlyList<TodayDoseResponse> Doses);
