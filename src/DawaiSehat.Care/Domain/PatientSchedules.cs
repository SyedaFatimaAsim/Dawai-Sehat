namespace DawaiSehat.Care.Domain;

/// <summary>Small helpers shared by the "today" and "adherence" screens: the patient's time zone and the schedule entries of a medicine.</summary>
public static class PatientSchedules
{
    /// <summary>A stored zone the server cannot resolve must not give a 500: use the default (start-up checks that it resolves).</summary>
    public static TimeZoneInfo ZoneOf(Patient patient) =>
        TimeZoneInfo.FindSystemTimeZoneById(TimeZones.IsValidId(patient.TimeZone) ? patient.TimeZone : Patient.DefaultTimeZone);

    public static IEnumerable<ScheduleEntry> ToEntries(Medication m) =>
        m.Schedules.Select(s => new ScheduleEntry(m.Name, m.Strength, m.StartDate, m.EndDate, s.TimeOfDay, s.DaysOfWeek));
}
