using Confluent.Kafka;
using DawaiSehat.Reminder.Data.Outbox;
using FluentAssertions;

namespace DawaiSehat.Reminder.Tests.Outbox;

// Test plan: RM-121. Fast test: no broker, only the settings are checked.
public class KafkaEventProducerConfigTests
{
    [Fact] // RM-121
    public void ProducerSettings_GiveUpAfterFifteenSeconds_AndKeepTheSafetySettings()
    {
        var config = KafkaEventProducer.CreateConfig("broker:9092");

        // Without this a down Kafka would hold the outbox transaction and its row locks for the default 5 minutes.
        config.MessageTimeoutMs.Should().Be(15000);
        config.Acks.Should().Be(Acks.All);
        config.EnableIdempotence.Should().BeTrue();
        config.BootstrapServers.Should().Be("broker:9092");
    }
}
