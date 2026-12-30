namespace DawaiSehat.Care.Features.Retention;

/// <summary>
/// Bound to the "Retention" configuration section (environment variable Retention__AlertsDays, and so on).
/// For every "...Days" setting: 0 = never delete that table, a negative number is refused at start.
/// </summary>
public class RetentionOptions
{
    public const int DefaultOutboxSentDays = 7;
    public const int DefaultProcessedEventsDays = 30;
    public const int DefaultDoseStatusDays = 90;
    public const int DefaultAlertsDays = 180;

    /// <summary>
    /// How long the Kafka topics keep messages, in days (Kafka default 7; set it to the real topic setting). processed_events must be kept
    /// LONGER than this (or 0 = forever), otherwise an event Kafka delivers again could be applied twice. Minimum 1.
    /// </summary>
    public int KafkaRetentionDays { get; set; } = 7;

    /// <summary>false = the cleanup job does not start at all.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the job runs. Minimum 1.</summary>
    public int IntervalMinutes { get; set; } = 60;

    /// <summary>Rows deleted by one DELETE statement. Minimum 1. Small batches keep every lock short.</summary>
    public int BatchSize { get; set; } = 1000;

    /// <summary>outbox_messages that were already sent to Kafka (unsent rows are never deleted).</summary>
    public int OutboxSentDays { get; set; } = DefaultOutboxSentDays;

    /// <summary>processed_events (the "I already handled this event" list). Must be longer than the Kafka retention.</summary>
    public int ProcessedEventsDays { get; set; } = DefaultProcessedEventsDays;

    /// <summary>dose_status, counted from the time the dose was due (scheduled_at).</summary>
    public int DoseStatusDays { get; set; } = DefaultDoseStatusDays;

    /// <summary>caregiver_alerts, counted from created_at.</summary>
    public int AlertsDays { get; set; } = DefaultAlertsDays;
}
