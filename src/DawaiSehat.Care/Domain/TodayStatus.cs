namespace DawaiSehat.Care.Domain;

/// <summary>The four states of a dose on the "today" screen.</summary>
public static class TodayStatus
{
    public const string Taken = "Taken";
    public const string Missed = "Missed";

    /// <summary>The dose time has come and there is no answer yet.</summary>
    public const string Waiting = "Waiting";

    /// <summary>The dose time is still in the future.</summary>
    public const string Upcoming = "Upcoming";

    /// <summary>
    /// The dose time is long past and Care never learned an outcome. This is NOT "missed": it also covers a patient who
    /// reported feeling unwell (the caregiver gets an Unwell alert instead), an opted-out patient, a medicine added after
    /// its time today, a Reminder service that was down, and a lost DoseTaken or DoseMissed event.
    /// The Care alerts stay the source for Unwell and Missed.
    /// </summary>
    public const string NoRecord = "NoRecord";

    /// <summary>
    /// How long after its time a dose without an outcome still counts as Waiting: 30 minutes to the second reminder, 30
    /// minutes to the Missed mark (the Reminder defaults, SecondReminderAfterMinutes and MissedAfterSecondMinutes), plus the
    /// 10 minute escalation grace, plus 5 minutes of slack for the scheduler tick and Kafka. After that Reminder has
    /// either decided or will never decide, so "Waiting" would be a lie. A constant, not read from Reminder's settings
    /// (services do not share settings): change it together with those timers.
    /// </summary>
    public static readonly TimeSpan WaitingWindow = TimeSpan.FromMinutes(75);

    /// <summary>
    /// Merges the plan with what Care learned from events. <paramref name="recorded"/> is the dose_status value for this
    /// dose (a <see cref="DoseOutcome"/>) or null when no event arrived. A recorded outcome always wins; without one
    /// the clock decides: Upcoming, then Waiting for <see cref="WaitingWindow"/>, then NoRecord.
    /// </summary>
    public static string Resolve(DateTimeOffset scheduledAt, string? recorded, DateTimeOffset now) => recorded switch
    {
        DoseOutcome.Taken => Taken,
        DoseOutcome.Missed => Missed,
        _ when scheduledAt > now => Upcoming,
        _ when now - scheduledAt <= WaitingWindow => Waiting,
        _ => NoRecord,
    };
}
