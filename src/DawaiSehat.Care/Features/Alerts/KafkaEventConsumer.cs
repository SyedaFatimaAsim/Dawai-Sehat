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

    /// <summary>How often the client looks for new topics (milliseconds). See <see cref="CreateConfig"/>.</summary>
    public const int MetadataRefreshMilliseconds = 5_000;

    /// <summary>The client settings, in one place so a test can check them.</summary>
    public static ConsumerConfig CreateConfig(string bootstrapServers) => new()
    {
        BootstrapServers = bootstrapServers,
        GroupId = GroupId,
        // We commit by hand, only after the alert is saved (at-least-once, nothing lost).
        EnableAutoCommit = false,
        AutoOffsetReset = AutoOffsetReset.Earliest,
        // Lets the first run work when Reminder has not created the topic yet (local development).
        AllowAutoCreateTopics = true,
        // A topic that does not exist yet is found only at the next metadata refresh. The default is 5 minutes, so on a
        // fresh Kafka the first events of a new topic would wait up to 5 minutes. 5 seconds is cheap and fixes it.
        TopicMetadataRefreshIntervalMs = MetadataRefreshMilliseconds,
    };

    // The setting "ConnectionStrings:kafka" is the bootstrap servers text (Aspire sets it that way).
    public KafkaEventConsumer(string bootstrapServers, ILogger<KafkaEventConsumer> logger)
    {
        _consumer = new ConsumerBuilder<string, string>(CreateConfig(bootstrapServers))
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
