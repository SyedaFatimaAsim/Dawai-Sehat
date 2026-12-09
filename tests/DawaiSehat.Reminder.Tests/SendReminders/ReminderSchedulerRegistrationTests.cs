using DawaiSehat.Reminder.Features.SendReminders;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Reminder.Tests.SendReminders;

// Test plan: RM-32, RM-56. Fast test: no database and no Docker.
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

    private static ServiceProvider Provider(params (string Key, string Value)[] settings)
    {
        var values = settings.ToDictionary(x => x.Key, x => (string?)x.Value);
        values["ConnectionStrings:reminder-db"] = "Host=x";
        var services = new ServiceCollection();
        services.AddReminderScheduler(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        return services.BuildServiceProvider();
    }

    [Fact] // RM-56
    public void TheTimers_DefaultToThirtyMinutes_AndCanBeSetFromConfiguration()
    {
        Provider().GetRequiredService<IOptions<ReminderSchedulerOptions>>().Value
            .Should().Match<ReminderSchedulerOptions>(o => o.SecondReminderAfterMinutes == 30 && o.MissedAfterSecondMinutes == 30);

        Provider(("Reminder:SecondReminderAfterMinutes", "2"), ("Reminder:MissedAfterSecondMinutes", "3"))
            .GetRequiredService<IOptions<ReminderSchedulerOptions>>().Value
            .Should().Match<ReminderSchedulerOptions>(o => o.SecondReminderAfterMinutes == 2 && o.MissedAfterSecondMinutes == 3);
    }

    [Theory] // RM-56
    [InlineData("Reminder:SecondReminderAfterMinutes", "0")]
    [InlineData("Reminder:SecondReminderAfterMinutes", "-5")]
    [InlineData("Reminder:MissedAfterSecondMinutes", "0")]
    public void ATimerBelowOneMinute_IsRejected(string key, string value)
    {
        var options = Provider((key, value)).GetRequiredService<IOptions<ReminderSchedulerOptions>>();

        var act = () => options.Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*at least 1*");
    }
}
