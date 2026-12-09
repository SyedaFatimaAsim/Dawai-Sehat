namespace DawaiSehat.Reminder.Data.Outbox;

/// <summary>
/// One event waiting to go to Kafka. It is saved in the SAME transaction as the change it describes, so a
/// change and its event are either both saved or both not saved. The publisher sends it later.
/// </summary>
public class OutboxMessage
{
    /// <summary>Same value as the event's EventId, so one id follows the event everywhere.</summary>
    public Guid Id { get; set; }

    public string Topic { get; set; } = "";

    /// <summary>Kafka message key (the patient id): events of one patient stay in order.</summary>
    public string Key { get; set; } = "";

    /// <summary>The event record name, for example "PatientRegistered".</summary>
    public string Type { get; set; } = "";

    /// <summary>The event as JSON text. Contains patient data: never log it.</summary>
    public string Payload { get; set; } = "";

    /// <summary>UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>UTC. Null = not sent yet.</summary>
    public DateTimeOffset? SentAt { get; set; }

    /// <summary>How many times sending was tried (successes and failures).</summary>
    public int Attempts { get; set; }
}
