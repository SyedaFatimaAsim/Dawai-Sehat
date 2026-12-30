using DawaiSehat.Care.Features.Retention;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Care.Tests.Retention;

// Test plan: CA-179 to CA-182. No database needed: these check the settings and what AddRetention registers.
public class RetentionOptionsTests
{
    private static ValidateOptionsResult Validate(Action<RetentionOptions> change)
    {
        var options = new RetentionOptions();
        change(options);
        return new RetentionOptionsValidator().Validate(null, options);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact] // CA-179
    public void Defaults_AreValid_AndAreThePlannedPeriods()
    {
        var options = new RetentionOptions();

        new RetentionOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
        (options.OutboxSentDays, options.ProcessedEventsDays, options.DoseStatusDays, options.AlertsDays).Should().Be((7, 30, 90, 180));
        (options.Enabled, options.IntervalMinutes, options.BatchSize, options.KafkaRetentionDays).Should().Be((true, 60, 1000, 7));
    }

    [Fact] // CA-179
    public void ZeroDays_MeansNeverDelete_AndIsAllowed()
    {
        Validate(o => { o.OutboxSentDays = 0; o.ProcessedEventsDays = 0; o.DoseStatusDays = 0; o.AlertsDays = 0; })
            .Succeeded.Should().BeTrue();
    }

    [Theory] // CA-180
    [InlineData("OutboxSentDays")]
    [InlineData("ProcessedEventsDays")]
    [InlineData("DoseStatusDays")]
    [InlineData("AlertsDays")]
    [InlineData("IntervalMinutes")]
    [InlineData("BatchSize")]
    [InlineData("KafkaRetentionDays")]
    public void NegativeOrTooSmallSettings_AreRefused(string setting)
    {
        var result = Validate(o => typeof(RetentionOptions).GetProperty(setting)!.SetValue(o, setting is "IntervalMinutes" or "BatchSize" or "KafkaRetentionDays" ? 0 : -1));

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(setting);
    }

    [Theory] // CA-181
    [InlineData(1)]
    [InlineData(7)]
    public void ProcessedEventsDays_NotLongerThanTheKafkaRetention_IsRefused(int days)
    {
        var result = Validate(o => o.ProcessedEventsDays = days);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Kafka");
    }

    [Fact] // CA-181
    public void ProcessedEventsDays_Eight_IsTheShortestAllowed()
    {
        Validate(o => o.ProcessedEventsDays = 8).Succeeded.Should().BeTrue();
    }

    [Theory] // CA-181
    [InlineData(14, 14, false)]
    [InlineData(14, 15, true)]
    [InlineData(30, 20, false)]
    [InlineData(3, 4, true)]
    [InlineData(14, 0, true)] // 0 = never delete, always fine
    public void ProcessedEventsDays_MustBeLongerThan_TheConfiguredKafkaRetention(int kafkaDays, int processedDays, bool allowed)
    {
        var result = Validate(o => { o.KafkaRetentionDays = kafkaDays; o.ProcessedEventsDays = processedDays; });

        result.Succeeded.Should().Be(allowed);
        if (!allowed) result.FailureMessage.Should().Contain("KafkaRetentionDays");
    }

    [Fact] // CA-181
    public void ABadSettingStopsTheStart_EvenWhenTheJobIsDisabled()
    {
        var services = new ServiceCollection();
        services.AddRetention(Config(("Retention:ProcessedEventsDays", "3"), ("Retention:Enabled", "false")));
        using var provider = services.BuildServiceProvider();

        var read = () => provider.GetRequiredService<IOptions<RetentionOptions>>().Value;

        read.Should().Throw<OptionsValidationException>();
    }

    [Theory] // CA-182
    [InlineData("Host=x", null, true)]
    [InlineData("Host=x", "false", false)]
    [InlineData(null, null, false)]
    public void TheJobStartsOnlyWithADatabaseAndWhenNotDisabled(string? connectionString, string? enabled, bool expected)
    {
        var services = new ServiceCollection();

        var added = services.AddRetention(Config(("ConnectionStrings:care-db", connectionString), ("Retention:Enabled", enabled)));

        added.Should().Be(expected);
        services.Any(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType == typeof(RetentionService)).Should().Be(expected);
    }
}
