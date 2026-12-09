using Confluent.Kafka;

namespace DawaiSehat.Reminder.Data.Outbox;

/// <summary>The real producer, built on Confluent.Kafka.</summary>
public sealed class KafkaEventProducer : IEventProducer, IDisposable
{
    public const string TypeHeader = "event-type";

    private readonly IProducer<string, string> _producer;

    // The setting "ConnectionStrings:kafka" is the bootstrap servers text (Aspire sets it that way).
    public KafkaEventProducer(string bootstrapServers)
    {
        _producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = bootstrapServers,
            // Acks.All: the message counts as sent only when all in-sync copies have it (no loss on a broker crash).
            Acks = Acks.All,
            // Idempotence: if the producer retries by itself, Kafka drops the duplicate it already has.
            EnableIdempotence = true,
        }).Build();
    }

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
