namespace DawaiSehat.Care.Domain;

/// <summary>One medicine at one local time of day. A plain copy of a medicine and one of its schedules, so the calculator needs no database.</summary>
public record ScheduleEntry(
    string MedicationName,
    string? Strength,
    DateOnly StartDate,
    DateOnly? EndDate,
    TimeOnly TimeOfDay,
    IReadOnlyCollection<short> DaysOfWeek);

/// <summary>A dose planned for a day: the exact moment (UTC), the local wall-clock time and the medicines on one line.</summary>
public record PlannedDose(DateTimeOffset ScheduledAt, TimeOnly LocalTime, string Medicines);

/// <summary>
/// Answers one question: "which doses does this patient have on this local date?". Pure code, no database and no clock.
/// It follows the same rules as the Reminder service's DueDoseCalculator (the code is copied on purpose: services do not
/// share code), so the moment of a dose here is the same UTC moment that Reminder stores. That moment is how Care
/// finds the Taken / Missed row of a dose.
/// </summary>
public static class DayPlan
{
    public static IReadOnlyList<PlannedDose> ForDate(DateOnly date, TimeZoneInfo zone, IEnumerable<ScheduleEntry> schedules)
    {
        // Group by the exact UTC moment, so two medicines at the same time become ONE dose.
        var byMoment = new SortedDictionary<DateTimeOffset, (TimeOnly LocalTime, List<string> Labels)>();

        foreach (var schedule in schedules)
        {
            if (!RunsOn(schedule, date)) continue;

            var scheduledAt = ToUtc(date, schedule.TimeOfDay, zone);
            if (!byMoment.TryGetValue(scheduledAt, out var entry))
                byMoment[scheduledAt] = entry = (schedule.TimeOfDay, []);
            entry.Labels.Add(Label(schedule));
        }

        return byMoment.Select(pair => new PlannedDose(pair.Key, pair.Value.LocalTime, string.Join(", ", pair.Value.Labels.Distinct().Order())))
            .ToList();
    }

    /// <summary>True when the schedule is valid on this local date: inside start/end dates and on a chosen weekday.</summary>
    private static bool RunsOn(ScheduleEntry schedule, DateOnly date)
    {
        if (date < schedule.StartDate) return false;
        if (schedule.EndDate is { } end && date > end) return false;

        // The schedule uses 1 = Monday ... 7 = Sunday. DayOfWeek uses 0 = Sunday, so Sunday needs a special case.
        var isoDay = date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;
        return schedule.DaysOfWeek.Contains((short)isoDay);
    }

    /// <summary>
    /// Local wall-clock time to a UTC moment (Karachi 08:00 is 03:00 UTC), the same way as the Reminder service:
    /// - a time that does not exist (clocks jump forward): the zone's standard offset is used;
    /// - a time that happens twice (clocks go back): the first one is used.
    /// </summary>
    public static DateTimeOffset ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);

        TimeSpan offset;
        if (zone.IsInvalidTime(local))
            offset = zone.BaseUtcOffset;
        else if (zone.IsAmbiguousTime(local))
            offset = zone.GetAmbiguousTimeOffsets(local).Max(); // larger offset = earlier moment
        else
            offset = zone.GetUtcOffset(local);

        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>"Panadol 500mg" when there is a strength, otherwise just "Panadol".</summary>
    private static string Label(ScheduleEntry schedule) =>
        System.Text.RegularExpressions.Regex.Replace(
            string.IsNullOrWhiteSpace(schedule.Strength) ? schedule.MedicationName : $"{schedule.MedicationName} {schedule.Strength}",
            @"\s+", " ").Trim();
}
