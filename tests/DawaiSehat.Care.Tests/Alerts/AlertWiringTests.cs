using DawaiSehat.Care.Features.Alerts;
using DawaiSehat.Care.Messaging;
using DawaiSehat.Care.Tests.Auth;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Care.Tests.Alerts;

// Test plan: CA-82 to CA-86. Fast tests: no database, no Kafka. (CareTestApp without a connection string only warns.)
public sealed class AlertWiringTests
{
    private static Dictionary<string, string?> Meta(bool useFake, string token = "test-token", string phoneNumberId = "000000000000000") => new()
    {
        ["WhatsApp:UseFake"] = useFake.ToString(),
        ["WhatsApp:Token"] = token,
        ["WhatsApp:PhoneNumberId"] = phoneNumberId,
    };

    [Fact] // CA-82
    public void AddAlerts_WithoutKafkaSetting_StaysOff()
    {
        var services = new ServiceCollection();

        var on = services.AddAlerts(new ConfigurationBuilder().Build());

        on.Should().BeFalse();
        services.Should().NotContain(d => d.ServiceType == typeof(IHostedService));
        services.Should().NotContain(d => d.ServiceType == typeof(IEventConsumer));
    }

    [Fact] // CA-82
    public void AddAlerts_WithKafkaSetting_RegistersTheConsumerAndTheService()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:kafka"] = "localhost:9092" }).Build();

        var on = services.AddAlerts(config);

        on.Should().BeTrue();
        services.Should().Contain(d => d.ServiceType == typeof(IEventConsumer)); // registered, not created: no broker is contacted
        services.Should().Contain(d => d.ServiceType == typeof(IHostedService));
        KafkaEventConsumer.GroupId.Should().Be("care");
    }

    [Fact] // CA-83
    public void Start_UseFakeWithoutAnyMetaSettings_Starts_AndUsesTheFakeSender()
    {
        using var app = new CareTestApp(null, settings: Meta(useFake: true, token: "", phoneNumberId: ""));

        var act = () => app.CreateClient();

        act.Should().NotThrow();
        app.Services.GetRequiredService<IWhatsappSender>().Should().BeOfType<FakeWhatsappSender>();
    }

    [Theory] // CA-84
    [InlineData("", "000000000000000", "WhatsApp:Token")]
    [InlineData("test-token", "", "WhatsApp:PhoneNumberId")]
    public void Start_RealSenderWithAMissingSetting_FailsAndNamesTheSetting(string token, string phoneNumberId, string name)
    {
        using var app = new CareTestApp(null, settings: Meta(useFake: false, token, phoneNumberId));

        var act = () => app.CreateClient();

        act.Should().Throw<Exception>().Where(e => e.ToString().Contains(name));
    }

    [Fact] // CA-85
    public void Start_RealSenderWithAllSettings_UsesTheMetaSender()
    {
        using var app = new CareTestApp(null, settings: Meta(useFake: false));

        app.CreateClient();

        app.Services.GetRequiredService<IWhatsappSender>().Should().BeOfType<MetaWhatsappSender>();
    }

    [Fact] // CA-98
    public void Start_RealSender_HasATenSecondTimeout()
    {
        using var app = new CareTestApp(null, settings: Meta(useFake: false));
        app.CreateClient();

        var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IWhatsappSender));

        client.Timeout.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Fact] // CA-99
    public void AddAlerts_RetryJobIsOnlyAddedWithADatabase_AndDefaultsToThirtySeconds()
    {
        var without = new ServiceCollection();
        without.AddAlerts(new ConfigurationBuilder().Build());
        var with = new ServiceCollection();
        with.AddAlerts(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:care-db"] = "Host=localhost" }).Build());

        without.Should().NotContain(d => d.ImplementationType == typeof(AlertRetryService));
        with.Should().Contain(d => d.ImplementationType == typeof(AlertRetryService));
        new AlertOptions().RetrySeconds.Should().Be(30);
    }

    [Fact] // CA-99
    public void AddAlerts_RetrySecondsBelowOne_IsRefused()
    {
        var services = new ServiceCollection();
        services.AddAlerts(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:care-db"] = "Host=localhost",
            ["Alerts:RetrySeconds"] = "0",
        }).Build());
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<AlertOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain("Alerts:RetrySeconds");
    }

    [Fact] // CA-86
    public void Templates_UseTheApprovedNamesAndParameterOrder_AndCleanWhitespace()
    {
        var templates = new WhatsappTemplates(Options.Create(new WhatsappOptions { TemplateLanguage = "en" }));

        var missed = templates.MissedDose("Care", "Pat", "Panadol\n500mg", "13:00");
        var unwell = templates.UnwellAlert("Care", "Pat");

        missed.Name.Should().Be("caregiver_missed_dose");
        missed.BodyParameters.Should().Equal("Care", "Pat", "Panadol 500mg", "13:00");
        unwell.Name.Should().Be("caregiver_unwell_alert");
        unwell.BodyParameters.Should().Equal("Care", "Pat");
        new Action(() => templates.UnwellAlert("", "Pat")).Should().Throw<ArgumentException>();
    }

    [Theory] // CA-86
    [InlineData("Asia/Karachi", "13:00")]
    [InlineData("UTC", "08:00")]
    [InlineData("Not/AZone", "13:00")] // unknown zone: the default zone, Asia/Karachi, not UTC
    public void FormatLocalTime_ShowsThePatientsZone_AndFallsBackToTheDefaultZone(string zone, string expected)
    {
        AlertWhatsappSender.FormatLocalTime(new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero), zone).Should().Be(expected);
    }
}
