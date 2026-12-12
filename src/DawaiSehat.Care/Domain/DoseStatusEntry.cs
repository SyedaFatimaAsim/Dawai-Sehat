namespace DawaiSehat.Care.Domain;

/// <summary>
/// One row of dose_status: the outcome (Taken or Missed) of one dose of one patient, copied from a Reminder event.
/// The dose is identified by (patient, scheduled UTC moment), the same pair that makes a dose unique in the Reminder
/// service, so the "today" screen can find it from the medicine schedules without sharing any database.
/// Rule: Taken beats Missed. A late Taken replaces a Missed, and a Missed that arrives after a Taken changes nothing.
/// </summary>
public class DoseStatusEntry
{
    public Guid PatientId { get; set; }

    /// <summary>When the dose was due, UTC.</summary>
    public DateTimeOffset ScheduledAt { get; set; }

    /// <summary>The dose row in the Reminder service (not a foreign key, another service's data).</summary>
    public Guid DoseId { get; set; }

    /// <summary>One of <see cref="DoseOutcome"/>.</summary>
    public string Status { get; set; } = DoseOutcome.Taken;

    /// <summary>UTC. When Care last changed this row.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}
