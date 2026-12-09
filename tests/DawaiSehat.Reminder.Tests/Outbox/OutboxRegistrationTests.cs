using DawaiSehat.Reminder.Data.Outbox;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DawaiSehat.Reminder.Tests.Outbox;

// Test plan: RM-61. Fast tests: no database, no Kafka.
public sealed class OutboxRegistrationTests
{
    [Fact] // RM-61
    public void AddOutboxPublisher_WithoutKafkaSetting_StaysOff()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();

        var on = services.AddOutboxPublisher(config);

        on.Should().BeFalse();
        services.Should().BeEmpty();
    }

    [Fact] // RM-61
    public void AddOutboxPublisher_WithKafkaSetting_RegistersTheProducerAndThePublisher()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:kafka"] = "localhost:9092" })
            .Build();

        var on = services.AddOutboxPublisher(config);

        on.Should().BeTrue();
        services.Should().Contain(d => d.ServiceType == typeof(IEventProducer)); // registered, not created: no broker is contacted
        services.Should().Contain(d => d.ServiceType == typeof(IHostedService));
    }
}
