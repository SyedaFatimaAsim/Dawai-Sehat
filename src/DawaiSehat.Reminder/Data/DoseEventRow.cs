namespace DawaiSehat.Reminder.Data;

/// <summary>
/// One dose that was due: ONE row per patient and time, however many medicines are in it.
/// The unique index (patient_id, scheduled_at) is what makes "run the scheduler twice" safe.
/// </summary>
public class DoseEventRow
{
    public Guid Id { get; set; }
    public Guid PatientId { get; set; }

    /// <summary>The moment the dose was due, UTC.</summary>
    public DateTimeOffset ScheduledAt { get; set; }

    /// <summary>The medicines of this dose on one line, for example "Panadol 500mg, Brufen".</summary>
    public string Medicines { get; set; } = "";

    /// <summary>One of <see cref="DoseStatus"/>.</summary>
    public string Status { get; set; } = DoseStatus.Pending;

    public int RemindersSent { get; set; }
    public DateTimeOffset? LastSentAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the patient's last reply that counted for this dose arrived (UTC). Null = no reply yet.</summary>
    public DateTimeOffset? RespondedAt { get; set; }

    /// <summary>The <c>ReplyIntent</c> name of that reply, for example "Taken" or "Later". Null = no reply yet.</summary>
    public string? ResponseIntent { get; set; }
}

/// <summary>Stored as text. Only Pending is used so far; the others are filled when replies and missed doses are built.</summary>
public static class DoseStatus
{
    public const string Pending = "Pending";
    public const string Taken = "Taken";
    public const string Late = "Late";
    public const string Missed = "Missed";
    public const string Unwell = "Unwell";
}
