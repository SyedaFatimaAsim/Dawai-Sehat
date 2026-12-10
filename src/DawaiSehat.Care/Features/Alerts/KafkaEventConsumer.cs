using System.Text;
using Confluent.Kafka;

namespace DawaiSehat.Care.Features.Alerts;

/// <summary>The real consumer, built on Confluent.Kafka.</summary>
public sealed class KafkaEventConsumer : IEventConsumer, IDisposable
{
    /// <summary>All Care instances share this group: Kafka gives each partition to only one of them.</summary>
    public const string GroupId = "care";

    /// <summary>The header the Reminder outbox publisher sets with the event name.</summary>
    public const string TypeHeader = "event-type";

    private readonly IConsumer<string, string> _consumer;

    // The setting "ConnectionStrings:kafka" is the bootstrap servers text (Aspire sets it that way).
    public KafkaEventConsumer(string bootstrapServers, ILogger<KafkaEventConsumer> logger)
    {
        _consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrapServers,
            GroupId = GroupId,
            // We commit by hand, only after the alert is saved (at-least-once, nothing lost).
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            // Lets the first run work when Reminder has not created the topic yet (local development).
            AllowAutoCreateTopics = true,
        })
        // Log the code only: the reason text can contain broker host names.
        .SetErrorHandler((_, e) => logger.LogWarning("Kafka client error (code {Code}).", e.Code))
        .Build();
    }

    public void Subscribe(IEnumerable<string> topics) => _consumer.Subscribe(topics);

    public ConsumedMessage? Consume(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = _consumer.Consume(timeout);
        if (result is null) return null;

        string? eventType = null;
        if (result.Message.Headers is { } headers && headers.TryGetLastBytes(TypeHeader, out var bytes))
            eventType = Encoding.UTF8.GetString(bytes);

        // An empty value (tombstone) becomes an empty payload; the handler treats it as unreadable.
        return new ConsumedMessage(result.Topic, result.Partition.Value, result.Offset.Value, result.Message.Value ?? "", eventType);
    }

    public void Commit(ConsumedMessage message) =>
        // Kafka wants the offset of the NEXT message to read, so +1.
        _consumer.Commit([new TopicPartitionOffset(message.Topic, new Partition(message.Partition), new Offset(message.Offset + 1))]);

    public void Dispose()
    {
        try { _consumer.Close(); } catch (Exception) { /* shutting down; the group simply rebalances */ }
        _consumer.Dispose();
    }
}
