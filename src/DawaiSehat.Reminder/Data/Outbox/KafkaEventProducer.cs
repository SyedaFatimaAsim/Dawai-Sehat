using Confluent.Kafka;

namespace DawaiSehat.Reminder.Data.Outbox;

/// <summary>The real producer, built on Confluent.Kafka.</summary>
public sealed class KafkaEventProducer : IEventProducer, IDisposable
{
    public const string TypeHeader = "event-type";
    public const int MessageTimeoutMilliseconds = 15000;

    private readonly IProducer<string, string> _producer;

    // The setting "ConnectionStrings:kafka" is the bootstrap servers text (Aspire sets it that way).
    public KafkaEventProducer(string bootstrapServers)
    {
        _producer = new ProducerBuilder<string, string>(CreateConfig(bootstrapServers)).Build();
    }

    /// <summary>The producer settings. Public so a test can check them without a broker.</summary>
    public static ProducerConfig CreateConfig(string bootstrapServers) =>
        new()
        {
            BootstrapServers = bootstrapServers,
            // Acks.All: the message counts as sent only when all in-sync copies have it (no loss on a broker crash).
            Acks = Acks.All,
            // Idempotence: if the producer retries by itself, Kafka drops the duplicate it already has.
            EnableIdempotence = true,
            // A message that cannot be delivered fails after 15 s (default: 5 minutes). The outbox publisher holds a database transaction
            // and row locks (SKIP LOCKED) while it waits, and stops its batch at the first failure, so a down Kafka costs at most
            // about 15 s per poll, not 5 minutes.
            MessageTimeoutMs = MessageTimeoutMilliseconds,
        };

    public async Task ProduceAsync(string topic, string key, string type, string payload, CancellationToken cancellationToken)
    {
        var message = new Message<string, string>
        {
            Key = key,
            Value = payload,
            Headers = [new Header(TypeHeader, System.Text.Encoding.UTF8.GetBytes(type))],
        };
        await _producer.ProduceAsync(topic, message, cancellationToken);
    }

    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(5));
        _producer.Dispose();
    }
}
