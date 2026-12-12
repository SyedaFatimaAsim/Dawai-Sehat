using DawaiSehat.Care.Features.Alerts;
using FluentAssertions;

namespace DawaiSehat.Care.Tests.Alerts;

// Test plan: CA-131. Fast test: no Kafka needed, only the client settings are read.
public sealed class KafkaConsumerConfigTests
{
    [Fact]
    public void CreateConfig_FindsNewTopicsQuickly()
    {
        // Found while running the demo on a fresh Kafka: topic "doses" did not exist yet, and with the default 5 minute
        // metadata refresh the first missed-dose alert came 5 minutes late.
        var config = KafkaEventConsumer.CreateConfig("localhost:9092");

        config.TopicMetadataRefreshIntervalMs.Should().Be(5_000);
        config.GroupId.Should().Be("care");
        config.EnableAutoCommit.Should().BeFalse();
    }
}
