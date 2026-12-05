namespace DawaiSehat.Care.Domain;

/// <summary>One daily time for a medicine, on the given days of the week.</summary>
public class MedicationSchedule
{
    public Guid Id { get; set; }

    public Guid MedicationId { get; set; }

    /// <summary>
    /// Wall-clock time in the PATIENT's time zone (08:00 means 08:00 there), not UTC. Turning it into UTC is the
    /// Reminder service's job, because a fixed UTC time would drift when daylight saving changes.
    /// </summary>
    public TimeOnly TimeOfDay { get; set; }

    /// <summary>1 = Monday ... 7 = Sunday. Saved as a PostgreSQL smallint[] column.</summary>
    public short[] DaysOfWeek { get; set; } = EveryDay();

    // A method, not a shared static array: arrays can be changed, and one schedule must not change another.
    public static short[] EveryDay() => [1, 2, 3, 4, 5, 6, 7];
}
