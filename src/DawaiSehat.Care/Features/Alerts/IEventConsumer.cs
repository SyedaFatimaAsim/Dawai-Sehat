namespace DawaiSehat.Care.Features.Alerts;

/// <summary>
/// One message read from Kafka. The payload is patient data: never log it.
/// EventType is the "event-type" header the Reminder outbox sets ("DoseMissed", "DoseTaken" or "PatientUnwell"); null when missing.
/// </summary>
public sealed record ConsumedMessage(string Topic, int Partition, long Offset, string Payload, string? EventType = null);

/// <summary>
/// The reading side of Kafka, as a small interface so tests can use a fake and need no broker.
/// (Same shape as in the Reminder service, copied on purpose: services do not share code.)
/// Commit means "I am done with everything up to and including this message".
/// </summary>
public interface IEventConsumer
{
    void Subscribe(IEnumerable<string> topics);

    /// <summary>Waits up to <paramref name="timeout"/> for the next message; null when there is none.</summary>
    ConsumedMessage? Consume(TimeSpan timeout, CancellationToken cancellationToken);

    void Commit(ConsumedMessage message);
}
