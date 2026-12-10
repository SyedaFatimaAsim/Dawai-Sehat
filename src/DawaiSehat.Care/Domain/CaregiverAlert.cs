namespace DawaiSehat.Care.Domain;

/// <summary>
/// One alert for a caregiver: a patient missed a dose, or wrote that they feel unwell. Saved BEFORE the WhatsApp
/// message is sent, so the dashboard always shows it, even when WhatsApp fails.
/// </summary>
public class CaregiverAlert
{
    public const int MaxMedicinesLength = 500;

    /// <summary>The WhatsApp message is tried at most this many times (the first try and the retries together).</summary>
    public const int MaxWhatsappAttempts = 5;

    /// <summary>An alert older than this is no longer retried: a missed-dose message hours later would only confuse.</summary>
    public static readonly TimeSpan RetryWindow = TimeSpan.FromHours(24);

    public Guid Id { get; set; }

    /// <summary>The event that caused this alert (EventId from Kafka). Unique: one event never makes two alerts.</summary>
    public Guid SourceEventId { get; set; }

    /// <summary>Copied from the patient when the alert is made: who has to see it.</summary>
    public Guid CaregiverId { get; set; }

    public Guid PatientId { get; set; }

    /// <summary>See <see cref="AlertType"/>.</summary>
    public string Type { get; set; } = AlertType.Missed;

    /// <summary>Missed alerts only: the dose in the Reminder service (not a foreign key, another service's data).</summary>
    public Guid? DoseId { get; set; }

    /// <summary>Missed alerts only: when the dose was due, UTC.</summary>
    public DateTimeOffset? ScheduledAt { get; set; }

    /// <summary>Missed alerts only: the medicines on one line, cut to <see cref="MaxMedicinesLength"/> characters.</summary>
    public string? Medicines { get; set; }

    /// <summary>UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>UTC. Null until the caregiver marks it seen on the dashboard.</summary>
    public DateTimeOffset? SeenAt { get; set; }

    /// <summary>UTC. Set only when the WhatsApp message was sent successfully. Null = not sent (or failed).</summary>
    public DateTimeOffset? WhatsappSentAt { get; set; }

    /// <summary>How many times the WhatsApp message was tried. At <see cref="MaxWhatsappAttempts"/> the retries stop.</summary>
    public int WhatsappAttempts { get; set; }
}
