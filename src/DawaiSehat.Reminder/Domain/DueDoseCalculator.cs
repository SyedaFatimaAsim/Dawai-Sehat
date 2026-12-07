using System.Text.RegularExpressions;

namespace DawaiSehat.Reminder.Domain;

/// <summary>One medicine at one local time of day. A plain copy of a row of patient_schedules, so this class needs no database.</summary>
public record ScheduleEntry(
    string MedicationName,
    string? Strength,
    DateOnly StartDate,
    DateOnly? EndDate,
    TimeOnly TimeOfDay,
    IReadOnlyCollection<short> DaysOfWeek);

/// <summary>A dose that is due: the exact moment (UTC) and the medicines to take then, as one line of text.</summary>
public record DueDose(DateTimeOffset ScheduledAt, string Medicines);

/// <summary>
/// Answers one question: "which doses of this patient are due right now?". Pure code, no database, no clock of its own
/// (the caller passes "now"), so it is easy to unit test.
/// </summary>
public static class DueDoseCalculator
{
    /// <summary>
    /// A dose is still worth reminding for 10 minutes after its time. After that we do NOT catch up: a reminder
    /// hours late is wrong for the patient (the missed-dose logic handles that case later).
    /// </summary>
    public static readonly TimeSpan GraceWindow = TimeSpan.FromMinutes(10);

    /// <summary>WhatsApp template parameters may not be longer than 1024 characters (see WhatsappTemplates). We stay below it.</summary>
    internal const int MaxMedicinesLength = 1000;

    public static IReadOnlyList<DueDose> Calculate(DateTimeOffset nowUtc, TimeZoneInfo zone, IEnumerable<ScheduleEntry> schedules)
    {
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);

        // Two local dates, not one: a dose at 23:58 local is still inside its grace window at 00:03 the next local day.
        var localDates = new[] { localToday.AddDays(-1), localToday };

        // Group by the exact UTC moment, so two medicines at the same time become ONE dose (and one message).
        var byMoment = new SortedDictionary<DateTimeOffset, List<string>>();

        foreach (var schedule in schedules)
        {
            foreach (var date in localDates)
            {
                if (!RunsOn(schedule, date)) continue;

                var scheduledAt = ToUtc(date, schedule.TimeOfDay, zone);
                var age = nowUtc - scheduledAt;
                if (age < TimeSpan.Zero || age > GraceWindow) continue; // not yet due, or too late

                if (!byMoment.TryGetValue(scheduledAt, out var labels))
                    byMoment[scheduledAt] = labels = [];
                labels.Add(Label(schedule));
            }
        }

        return byMoment.Select(pair => new DueDose(pair.Key, JoinMedicines(pair.Value))).ToList();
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
    /// Local wall-clock time to a UTC moment (DS-06: Karachi 08:00 is 03:00 UTC).
    /// Pakistan has no daylight saving, but other zones do, and the code must not crash on those two odd days a year:
    /// - a time that does not exist (clocks jump forward): we use the zone's standard offset, so the reminder goes out
    ///   when the clock would have shown that time without the jump (for example 01:30 becomes 02:30);
    /// - a time that happens twice (clocks go back): we take the first one, so the reminder is sent once.
    /// </summary>
    internal static DateTimeOffset ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone)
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
        CollapseSpaces(string.IsNullOrWhiteSpace(schedule.Strength)
            ? schedule.MedicationName
            : $"{schedule.MedicationName} {schedule.Strength}");

    /// <summary>
    /// Joins the medicines with ", " (sorted, so the text is always the same for the same medicines).
    /// If the list is too long for a WhatsApp parameter, whole medicines are dropped from the end and "..." is added,
    /// instead of cutting a name in the middle.
    /// </summary>
    internal static string JoinMedicines(IEnumerable<string> labels)
    {
        var sorted = labels.Where(l => l.Length > 0).Distinct().Order().ToList();
        var joined = string.Join(", ", sorted);
        if (joined.Length <= MaxMedicinesLength) return joined;

        var kept = new List<string>();
        var length = 0;
        foreach (var label in sorted)
        {
            var extra = (kept.Count == 0 ? 0 : 2) + label.Length;
            if (length + extra > MaxMedicinesLength - 5) break; // room for ", ..."
            kept.Add(label);
            length += extra;
        }

        return kept.Count == 0
            ? sorted[0][..(MaxMedicinesLength - 3)] + "..."
            : string.Join(", ", kept) + ", ...";
    }

    private static string CollapseSpaces(string text) => Regex.Replace(text, @"\s+", " ").Trim();
}
