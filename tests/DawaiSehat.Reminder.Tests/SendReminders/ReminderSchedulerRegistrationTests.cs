using DawaiSehat.Reminder.Features.SendReminders;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DawaiSehat.Reminder.Tests.SendReminders;

// Test plan: RM-32. Fast test: no database and no Docker.
public class ReminderSchedulerRegistrationTests
{
    [Fact] // RM-32
    public void AddReminderScheduler_IsOffWithoutDatabase_AndOnWithIt()
    {
        var off = new ServiceCollection();
        var on = new ServiceCollection();

        off.AddReminderScheduler(new ConfigurationBuilder().Build()).Should().BeFalse();
        on.AddReminderScheduler(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:reminder-db"] = "Host=x" }).Build()).Should().BeTrue();

        off.Should().NotContain(s => s.ImplementationType == typeof(ReminderScheduler));
        on.Should().Contain(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType == typeof(ReminderScheduler));
    }
}
