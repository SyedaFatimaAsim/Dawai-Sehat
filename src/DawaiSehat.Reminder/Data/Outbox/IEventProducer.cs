namespace DawaiSehat.Reminder.Data.Outbox;

/// <summary>
/// Sends one event to Kafka. A small interface so tests use a fake and never need a real Kafka.
/// </summary>
public interface IEventProducer
{
    /// <summary>Returns only when Kafka has confirmed the message. Throws when it could not be sent.</summary>
    Task ProduceAsync(string topic, string key, string type, string payload, CancellationToken cancellationToken);
}
