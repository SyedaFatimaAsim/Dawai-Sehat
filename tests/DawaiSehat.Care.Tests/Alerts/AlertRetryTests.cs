using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Alerts;
using DawaiSehat.Care.Tests.Integration;
using DawaiSehat.Contracts;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DawaiSehat.Care.Tests.Alerts.AlertWorld;

namespace DawaiSehat.Care.Tests.Alerts;

// Test plan: CA-87 to CA-97. WhatsApp retry job, name and number fallbacks, error logs.
// Fake WhatsApp sender, real PostgreSQL (Docker must be running).
[Collection("postgres")]
[Trait("Category", "Integration")]
public class AlertRetryTests(PostgresFixture postgres)
{
    private async Task<AlertWorld> NewWorldAsync(string timeZone = "Asia/Karachi", string caregiverNumber = CaregiverNumber,
        string caregiverName = CaregiverName, string patientName = PatientName)
    {
        var world = new AlertWorld(await postgres.CreateMigratedDatabaseAsync());
        await world.SeedAsync(timeZone, caregiverNumber, caregiverName, patientName);
        return world;
    }

    private static async Task<HandleResult> Handle(AlertWorld world, string eventType, string payload)
    {
        using var scope = world.ScopeFactory.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AlertEventHandler>().HandleAsync(eventType, payload, CancellationToken.None);
    }

    /// <summary>An alert exactly as the handler leaves it before the send: saved, never tried.</summary>
    private static async Task<Guid> AddUnsentAlertAsync(AlertWorld world, DateTimeOffset? createdAt = null, int attempts = 0)
    {
        await using var db = world.NewDb();
        var alert = new CaregiverAlert
        {
            Id = Guid.NewGuid(), SourceEventId = Guid.NewGuid(), CaregiverId = world.CaregiverId, PatientId = world.PatientId,
            Type = AlertType.Unwell, CreatedAt = createdAt ?? Now, WhatsappAttempts = attempts,
        };
        db.CaregiverAlerts.Add(alert);
        await db.SaveChangesAsync();
        return alert.Id;
    }

    private static async Task<CaregiverAlert> ReadAsync(AlertWorld world, Guid id)
    {
        await using var db = world.NewDb();
        return await db.CaregiverAlerts.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    [Fact] // CA-87
    public async Task Sweep_AlertSavedButNeverSent_SendsItOnce()
    {
        using var world = await NewWorldAsync();
        var id = await AddUnsentAlertAsync(world); // the crash window: committed, the send never happened
        var retry = world.NewRetryService();

        var first = await retry.SweepAsync(CancellationToken.None);
        var second = await retry.SweepAsync(CancellationToken.None);

        first.Should().Be(1);
        second.Should().Be(0);
        world.Sender.Sent.Should().ContainSingle().Which.Template.Name.Should().Be("caregiver_unwell_alert");
        var alert = await ReadAsync(world, id);
        alert.WhatsappSentAt.Should().Be(Now);
        alert.WhatsappAttempts.Should().Be(1);
    }

    [Fact] // CA-88
    public async Task FailedFirstSend_ThenSweepSucceeds_SetsSentTimeAndCountsTwoAttempts()
    {
        using var world = await NewWorldAsync();
        world.Sender.Failure = new InvalidOperationException("down");
        await Handle(world, nameof(PatientUnwell), Unwell(world.PatientId));
        var id = (await world.NewDb().CaregiverAlerts.SingleAsync()).Id;
        (await ReadAsync(world, id)).WhatsappAttempts.Should().Be(1);
        (await ReadAsync(world, id)).WhatsappSentAt.Should().BeNull();

        world.Sender.Failure = null;
        var sent = await world.NewRetryService().SweepAsync(CancellationToken.None);

        sent.Should().Be(1);
        var alert = await ReadAsync(world, id);
        alert.WhatsappSentAt.Should().Be(Now);
        alert.WhatsappAttempts.Should().Be(2);
    }

    [Fact] // CA-89
    public async Task Sweep_StopsAfterFiveAttempts()
    {
        using var world = await NewWorldAsync();
        world.Sender.Failure = new InvalidOperationException("down");
        await Handle(world, nameof(PatientUnwell), Unwell(world.PatientId)); // attempt 1
        var retry = world.NewRetryService();

        for (var i = 0; i < 8; i++) await retry.SweepAsync(CancellationToken.None);

        world.Sender.Calls.Should().Be(CaregiverAlert.MaxWhatsappAttempts);
        await using var db = world.NewDb();
        var alert = await db.CaregiverAlerts.SingleAsync();
        alert.WhatsappAttempts.Should().Be(5);
        alert.WhatsappSentAt.Should().BeNull();
    }

    [Fact] // CA-90
    public async Task Sweep_IgnoresAlertsOlderThan24Hours_AndAlertsAlreadySent()
    {
        using var world = await NewWorldAsync();
        var old = await AddUnsentAlertAsync(world, createdAt: Now.AddHours(-25));
        var fresh = await AddUnsentAlertAsync(world, createdAt: Now.AddHours(-23));
        var retry = world.NewRetryService();

        await retry.SweepAsync(CancellationToken.None);
        await retry.SweepAsync(CancellationToken.None);

        world.Sender.Calls.Should().Be(1);
        (await ReadAsync(world, old)).WhatsappAttempts.Should().Be(0);
        (await ReadAsync(world, fresh)).WhatsappSentAt.Should().NotBeNull();
    }

    [Fact] // CA-91
    public async Task Sweep_SendsTheOldestFirst_InBatchesOfTwenty()
    {
        using var world = await NewWorldAsync();
        for (var i = 0; i < 25; i++) await AddUnsentAlertAsync(world, createdAt: Now.AddMinutes(-i));
        var retry = world.NewRetryService();

        (await retry.SweepAsync(CancellationToken.None)).Should().Be(20);
        (await retry.SweepAsync(CancellationToken.None)).Should().Be(5);
    }

    [Fact] // CA-92
    public async Task EmptyCaregiverNumber_NeverCallsTheSender_AndStopsRetrying()
    {
        using var world = await NewWorldAsync(caregiverNumber: "");

        await Handle(world, nameof(PatientUnwell), Unwell(world.PatientId));
        await world.NewRetryService().SweepAsync(CancellationToken.None);

        world.Sender.Calls.Should().Be(0);
        await using var db = world.NewDb();
        var alert = await db.CaregiverAlerts.SingleAsync();
        alert.WhatsappAttempts.Should().Be(CaregiverAlert.MaxWhatsappAttempts);
        alert.WhatsappSentAt.Should().BeNull();
        world.SenderLog.AllText.Should().Contain("no number").And.Contain(alert.Id.ToString());
    }

    [Fact] // CA-93
    public async Task UnusableNames_FallBackToFixedWords_InsteadOfDroppingTheAlert()
    {
        using var world = await NewWorldAsync(caregiverName: "   ", patientName: " ");

        await Handle(world, nameof(DoseMissed), Missed(world.PatientId));

        world.Sender.Sent.Should().ContainSingle().Which.Template.BodyParameters
            .Should().Equal("Caregiver", "Patient", "Panadol 500mg, Brufen", "13:00");
    }

    [Fact] // CA-94
    public async Task UnknownTimeZone_ShowsTheTimeInAsiaKarachi()
    {
        using var world = await NewWorldAsync(timeZone: "Not/AZone");

        await Handle(world, nameof(DoseMissed), Missed(world.PatientId)); // 08:00 UTC

        world.Sender.Sent.Should().ContainSingle().Which.Template.BodyParameters[3].Should().Be("13:00");
    }

    [Fact] // CA-95
    public async Task UnwellForUnknownPatient_LogsAnError_ButMissedLogsOnlyAWarning()
    {
        using var world = await NewWorldAsync();
        var stranger = Guid.NewGuid();

        await Handle(world, nameof(PatientUnwell), Unwell(stranger));
        world.HandlerLog.TextAt(LogLevel.Error).Should().Contain(stranger.ToString());
        world.HandlerLog.TextAt(LogLevel.Warning).Should().BeEmpty();

        await Handle(world, nameof(DoseMissed), Missed(stranger));
        world.HandlerLog.TextAt(LogLevel.Warning).Should().Contain(stranger.ToString());
        world.HandlerLog.TextAt(LogLevel.Error).Split('\n').Should().HaveCount(1); // still only the unwell one
    }

    [Fact] // CA-96
    public async Task TwoOverlappingSweeps_SendOneMessage()
    {
        using var world = await NewWorldAsync();
        var id = await AddUnsentAlertAsync(world);
        world.Sender.Delay = TimeSpan.FromMilliseconds(300); // the first send is still running when the second sweep starts

        var results = await Task.WhenAll(
            world.NewRetryService().SweepAsync(CancellationToken.None),
            world.NewRetryService().SweepAsync(CancellationToken.None));

        results.Sum().Should().Be(1);
        world.Sender.Calls.Should().Be(1);
        (await ReadAsync(world, id)).WhatsappAttempts.Should().Be(1);
    }

    [Theory] // CA-97
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    [InlineData(20, true)]
    public async Task RepeatedFailure_IsLoggedAsErrorEveryTenthTry_WithPositionOnly(int failures, bool expectError)
    {
        using var world = await NewWorldAsync();
        var service = world.NewService(new FakeEventConsumer());

        service.LogRepeatedFailure(Message(nameof(DoseMissed), "Secretmedicine", offset: 42), failures);

        var errors = world.ServiceLog.TextAt(LogLevel.Error);
        (errors.Length > 0).Should().Be(expectError);
        if (expectError) errors.Should().Contain("42").And.NotContain("Secretmedicine");
    }
}
