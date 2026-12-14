namespace DawaiSehat.Reminder.Data;

// Reminder's own copy of what Care sent through Kafka. Two events feed two separate tables, so neither event
// can overwrite the other: PatientRegistered writes `patients`, MedicationScheduleChanged writes `patient_schedules`.
// The scheduler joins them by patient id. There is deliberately NO foreign key: a schedule event may arrive before
// the patient event (different topics, no order between them) and must not be lost.

/// <summary>Who the patient is and where to send. Written by PatientRegistered.</summary>
public class PatientRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string WhatsappNumber { get; set; } = "";
    public string Language { get; set; } = "";
    public string TimeZone { get; set; } = "";
    public bool IsActive { get; set; }

    /// <summary>
    /// Set when the patient replied STOP. The scheduler skips the patient from then on. Only Reminder owns this value:
    /// patient events from Care never touch it. (Set by Features/HandleReplies when the patient writes STOP.)
    /// </summary>
    public DateTimeOffset? OptedOutAt { get; set; }

    /// <summary>
    /// When the welcome_consent message was sent. Null = not yet. Only Reminder owns this value: patient events from Care
    /// never touch it. Rows that existed when the column was added were marked as welcomed by the migration.
    /// </summary>
    public DateTimeOffset? WelcomedAt { get; set; }

    /// <summary>How many welcome sends were tried (claimed). The scheduler stops at <c>DoseEventStore.MaxWelcomeAttempts</c>.</summary>
    public int WelcomeAttempts { get; set; }

    /// <summary>OccurredAt of the newest patient event applied. An older event arriving later is ignored.</summary>
    public DateTimeOffset AppliedAt { get; set; }
}

/// <summary>One medicine at one time of day. Written by MedicationScheduleChanged (whole snapshot per patient).</summary>
public class PatientScheduleRow
{
    public Guid Id { get; set; }
    public Guid PatientId { get; set; }
    public Guid MedicationId { get; set; }
    public string MedicationName { get; set; } = "";
    public string? Strength { get; set; }
    public decimal DoseQuantity { get; set; }
    public string Instructions { get; set; } = "";
    public DateOnly StartDate { get; set; }
    public DateOnly? EndDate { get; set; }

    /// <summary>Local wall-clock time in the patient's time zone. The scheduler converts to UTC.</summary>
    public TimeOnly TimeOfDay { get; set; }

    /// <summary>1 = Monday ... 7 = Sunday.</summary>
    public short[] DaysOfWeek { get; set; } = [];
}

/// <summary>
/// Which snapshot is the newest one applied for a patient. Needed as its own table because an EMPTY snapshot
/// leaves no schedule rows to remember it by, and a schedule can arrive before the patient exists.
/// </summary>
public class ScheduleVersionRow
{
    public Guid PatientId { get; set; }
    public DateTimeOffset AppliedAt { get; set; }
}

/// <summary>An event id we already applied. A second delivery of the same event is skipped.</summary>
public class ProcessedEventRow
{
    public Guid EventId { get; set; }
    public DateTimeOffset ProcessedAt { get; set; }
}
