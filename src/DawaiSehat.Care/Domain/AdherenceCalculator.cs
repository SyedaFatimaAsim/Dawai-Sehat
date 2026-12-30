namespace DawaiSehat.Care.Domain;

/// <summary>One dose in the adherence view: its UTC moment, the local time, the medicines and the status (see <see cref="TodayStatus"/>).</summary>
public record AdherenceDose(DateTimeOffset ScheduledAt, TimeOnly LocalTime, string Medicines, string Status);

/// <summary>One local day with its doses (earliest first) and a count per status.</summary>
public record AdherenceDay(
    DateOnly Date, int Taken, int Missed, int NoRecord, int Upcoming, int Waiting, IReadOnlyList<AdherenceDose> Doses);

/// <summary>The days (newest first) and the totals over all of them.</summary>
public record AdherenceResult(
    IReadOnlyList<AdherenceDay> Days, int TakenCount, int MissedCount, int NoRecordCount, int ScheduledPastCount, int? AdherencePercent);

/// <summary>
/// Answers: "how did the last N local days go?". Pure code, no database and no clock: the caller passes the schedules, the
/// recorded outcomes (dose_status rows of this patient, by UTC moment) and "now".
///
/// Each dose gets its status from <see cref="TodayStatus.Resolve"/>, exactly like the "today" screen. A dose is
/// Taken or Missed only when a dose_status row says so (Taken beats Missed, that rule lives in the table).
///
/// The percentage is Taken / (Taken + Missed): only doses with a known OUTCOME. "No record" (the time is long past and
/// Care never learned what happened: unwell reply, opted-out patient, Reminder down, lost event) is NOT a failure, so it is
/// not in the denominator and is counted separately. Without any outcome the percentage is null, never 0 or 100.
/// </summary>
public static class AdherenceCalculator
{
    public static AdherenceResult Calculate(
        IReadOnlyCollection<ScheduleEntry> schedules,
        TimeZoneInfo zone,
        DateOnly today,
        int days,
        DateTimeOffset now,
        IReadOnlyDictionary<DateTimeOffset, string> recordedByMoment)
    {
        var result = new List<AdherenceDay>(days);

        // Newest first: today, yesterday, ...
        for (var offset = 0; offset < days; offset++)
        {
            var date = today.AddDays(-offset);
            var doses = DayPlan.ForDate(date, zone, schedules).Select(planned =>
            {
                recordedByMoment.TryGetValue(planned.ScheduledAt, out var recorded);
                return new AdherenceDose(planned.ScheduledAt, planned.LocalTime, planned.Medicines,
                    TodayStatus.Resolve(planned.ScheduledAt, recorded, now));
            }).ToList();

            result.Add(new AdherenceDay(
                date,
                Count(doses, TodayStatus.Taken), Count(doses, TodayStatus.Missed), Count(doses, TodayStatus.NoRecord),
                Count(doses, TodayStatus.Upcoming), Count(doses, TodayStatus.Waiting), doses));
        }

        var taken = result.Sum(d => d.Taken);
        var missed = result.Sum(d => d.Missed);
        var noRecord = result.Sum(d => d.NoRecord);
        var waiting = result.Sum(d => d.Waiting);
        var outcomes = taken + missed;
        int? percent = outcomes == 0 ? null : (int)Math.Round(100.0 * taken / outcomes, MidpointRounding.AwayFromZero);

        // "Past" = the dose time has come: everything except Upcoming.
        return new AdherenceResult(result, taken, missed, noRecord, taken + missed + noRecord + waiting, percent);
    }

    private static int Count(List<AdherenceDose> doses, string status) => doses.Count(d => d.Status == status);
}
