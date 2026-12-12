using DawaiSehat.Reminder.Features.SyncSchedules;
using FluentAssertions;

namespace DawaiSehat.Reminder.Tests.SyncSchedules;

// Test plan: RM-80. Fast test: no Kafka needed, only the client settings are read.
public sealed class KafkaConsumerConfigTests
{
    [Fact]
    public void CreateConfig_FindsNewTopicsQuickly()
    {
        // Found while running the demo on a fresh Kafka: topic "care.medications" was created after Reminder had
        // subscribed, and with the default 5 minute metadata refresh the first medicine reached Reminder 3.5 minutes late.
        var config = KafkaEventConsumer.CreateConfig("localhost:9092");

        config.TopicMetadataRefreshIntervalMs.Should().Be(5_000);
        config.GroupId.Should().Be("reminder");
        config.EnableAutoCommit.Should().BeFalse();
    }
}
