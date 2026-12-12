using System.Text.Json;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Alerts;
using DawaiSehat.Care.Tests.Integration;
using DawaiSehat.Contracts;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DawaiSehat.Care.Tests.Alerts.AlertWorld;

namespace DawaiSehat.Care.Tests.Alerts;

// Test plan: CA-119 to CA-126, CA-129 to CA-130. DoseTaken and DoseMissed keep the dose_status table (the "today" screen).
// Fake WhatsApp sender, real PostgreSQL (Docker must be running).
[Collection("postgres")]
[Trait("Category", "Integration")]
public class DoseStatusHandlerTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Dose0800 = new(2026, 12, 7, 3, 0, 0, TimeSpan.Zero);

    private async Task<AlertWorld> NewWorldAsync()
    {
        var world = new AlertWorld(await postgres.CreateMigratedDatabaseAsync());
        await world.SeedAsync();
        return world;
    }

    private static async Task<HandleResult> Handle(AlertWorld world, string? type, string payload)
    {
        using var scope = world.ScopeFactory.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<AlertEventHandler>();
        return await handler.HandleAsync(type, payload, CancellationToken.None);
    }

    private static string Taken(Guid patientId, Guid? eventId = null, DateTimeOffset? scheduledAt = null, Guid? doseId = null,
        DateTimeOffset? takenAt = null) =>
        JsonSerializer.Serialize(new DoseTaken(eventId ?? Guid.NewGuid(), Now, patientId, doseId ?? Guid.NewGuid(),
            scheduledAt ?? Dose0800, takenAt ?? Now), Json);

    private static async Task<List<DoseStatusEntry>> Statuses(AlertWorld world)
    {
        await using var db = world.NewDb();
        return await db.DoseStatuses.AsNoTracking().ToListAsync();
    }

    [Fact] // CA-119
    public async Task DoseTaken_SavesTheStatus_ButMakesNoAlertAndSendsNoMessage()
    {
        using var world = await NewWorldAsync();
        var doseId = Guid.NewGuid();

        var result = await Handle(world, nameof(DoseTaken), Taken(world.PatientId, doseId: doseId));

        result.Should().Be(HandleResult.Applied);
        var row = (await Statuses(world)).Should().ContainSingle().Subject;
        row.PatientId.Should().Be(world.PatientId);
        row.ScheduledAt.Should().Be(Dose0800);
        row.DoseId.Should().Be(doseId);
        row.Status.Should().Be(DoseOutcome.Taken);
        row.UpdatedAt.Should().Be(Now);
        await using var db = world.NewDb();
        (await db.CaregiverAlerts.CountAsync()).Should().Be(0);
        (await db.ProcessedEvents.CountAsync()).Should().Be(1);
        world.Sender.Calls.Should().Be(0);
    }

    [Fact] // CA-120
    public async Task DoseMissed_SavesTheAlert_AndTheMissedStatus()
    {
        using var world = await NewWorldAsync();

        await Handle(world, nameof(DoseMissed), Missed(world.PatientId, scheduledAt: Dose0800));

        var row = (await Statuses(world)).Should().ContainSingle().Subject;
        row.Status.Should().Be(DoseOutcome.Missed);
        row.ScheduledAt.Should().Be(Dose0800);
        await using var db = world.NewDb();
        (await db.CaregiverAlerts.CountAsync()).Should().Be(1);
    }

    [Fact] // CA-121: Taken beats Missed, in both orders
    public async Task TakenThenMissed_StaysTaken_AndTheMissedAlertIsStillSaved()
    {
        using var world = await NewWorldAsync();

        await Handle(world, nameof(DoseTaken), Taken(world.PatientId));
        await Handle(world, nameof(DoseMissed), Missed(world.PatientId, scheduledAt: Dose0800));

        (await Statuses(world)).Should().ContainSingle().Which.Status.Should().Be(DoseOutcome.Taken);
        await using var db = world.NewDb();
        (await db.CaregiverAlerts.CountAsync()).Should().Be(1); // the alert is a record of what happened; only the status is merged
    }

    [Fact] // CA-121
    public async Task MissedThenTaken_BecomesTaken_AndKeepsOneRow()
    {
        using var world = await NewWorldAsync();
        var takenDose = Guid.NewGuid();

        await Handle(world, nameof(DoseMissed), Missed(world.PatientId, scheduledAt: Dose0800));
        await Handle(world, nameof(DoseTaken), Taken(world.PatientId, doseId: takenDose));

        var row = (await Statuses(world)).Should().ContainSingle().Subject;
        row.Status.Should().Be(DoseOutcome.Taken);
        row.DoseId.Should().Be(takenDose);
    }

    [Fact] // CA-122
    public async Task DifferentDoses_GetDifferentRows()
    {
        using var world = await NewWorldAsync();

        await Handle(world, nameof(DoseTaken), Taken(world.PatientId, scheduledAt: Dose0800));
        await Handle(world, nameof(DoseMissed), Missed(world.PatientId, scheduledAt: Dose0800.AddHours(6)));

        (await Statuses(world)).Select(s => (s.ScheduledAt, s.Status)).Should().BeEquivalentTo(
            [(Dose0800, DoseOutcome.Taken), (Dose0800.AddHours(6), DoseOutcome.Missed)]);
    }

    [Fact] // CA-123
    public async Task SameDoseTakenEventTwice_IsADuplicate()
    {
        using var world = await NewWorldAsync();
        var payload = Taken(world.PatientId, Guid.NewGuid());

        var first = await Handle(world, nameof(DoseTaken), payload);
        var second = await Handle(world, nameof(DoseTaken), payload);

        first.Should().Be(HandleResult.Applied);
        second.Should().Be(HandleResult.Duplicate);
        (await Statuses(world)).Should().HaveCount(1);
    }

    [Fact] // CA-124
    public async Task DoseTaken_ForAnUnknownPatient_IsSkipped_AndLogsOnlyIds()
    {
        using var world = await NewWorldAsync();
        var stranger = Guid.NewGuid();

        var result = await Handle(world, nameof(DoseTaken), Taken(stranger));

        result.Should().Be(HandleResult.UnknownPatient);
        (await Statuses(world)).Should().BeEmpty();
        await using var db = world.NewDb();
        (await db.ProcessedEvents.CountAsync()).Should().Be(0);
        world.HandlerLog.AllText.Should().Contain(stranger.ToString());
    }

    [Theory] // CA-125
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("null")]
    public async Task UnreadableDoseTaken_IsReported_AndSavesNothing(string payload)
    {
        using var world = await NewWorldAsync();

        var result = await Handle(world, nameof(DoseTaken), payload);

        result.Should().Be(HandleResult.Unreadable);
        (await Statuses(world)).Should().BeEmpty();
    }

    [Fact] // CA-125
    public async Task DoseTakenWithoutADoseTime_IsUnreadable()
    {
        using var world = await NewWorldAsync();
        var payload = JsonSerializer.Serialize(
            new DoseTaken(Guid.NewGuid(), Now, world.PatientId, Guid.NewGuid(), default, Now), Json);

        (await Handle(world, nameof(DoseTaken), payload)).Should().Be(HandleResult.Unreadable);
    }

    [Fact] // CA-126: the consumer accepts the new event type and commits its offset
    public async Task Consumer_ProcessesADoseTakenMessage_AndCommitsIt()
    {
        using var world = await NewWorldAsync();
        var consumer = new FakeEventConsumer();
        var service = world.NewService(consumer);
        var message = Message(nameof(DoseTaken), Taken(world.PatientId), offset: 21);

        var done = await service.ProcessOnceAsync(message, CancellationToken.None);

        done.Should().BeTrue();
        consumer.Committed.Should().ContainSingle().Which.Offset.Should().Be(21);
        (await Statuses(world)).Should().ContainSingle().Which.Status.Should().Be(DoseOutcome.Taken);
        world.ServiceLog.TextAt(Microsoft.Extensions.Logging.LogLevel.Warning).Should().NotContain("Unreadable");
    }

    [Fact] // CA-129
    public async Task DoseTaken_UsesTheTakenTimeAsUpdatedAt_AndWithoutOneIsUnreadable()
    {
        using var world = await NewWorldAsync();
        var takenAt = Now.AddMinutes(-7);

        await Handle(world, nameof(DoseTaken), Taken(world.PatientId, takenAt: takenAt));

        (await Statuses(world)).Should().ContainSingle().Which.UpdatedAt.Should().Be(takenAt);

        var noTakenAt = JsonSerializer.Serialize(
            new DoseTaken(Guid.NewGuid(), Now, world.PatientId, Guid.NewGuid(), Dose0800.AddHours(6), default), Json);
        (await Handle(world, nameof(DoseTaken), noTakenAt)).Should().Be(HandleResult.Unreadable);
    }

    [Fact] // CA-130: the dose status never puts an alert at risk
    public async Task DoseMissed_WhenTheStatusTableIsGone_StillSavesTheAlert_SendsIt_AndCommitsTheOffset()
    {
        using var world = await NewWorldAsync();
        await using (var db = world.NewDb())
            await db.Database.ExecuteSqlRawAsync("DROP TABLE dose_status");
        var consumer = new FakeEventConsumer();
        var service = world.NewService(consumer);
        var eventId = Guid.NewGuid();
        var message = Message(nameof(DoseMissed), Missed(world.PatientId, eventId, scheduledAt: Dose0800), offset: 31);

        var done = await service.ProcessOnceAsync(message, CancellationToken.None);

        done.Should().BeTrue();
        consumer.Committed.Should().ContainSingle().Which.Offset.Should().Be(31);
        await using var check = world.NewDb();
        var alert = await check.CaregiverAlerts.SingleAsync();
        alert.SourceEventId.Should().Be(eventId);
        alert.WhatsappSentAt.Should().Be(Now);
        world.Sender.Sent.Should().ContainSingle();
        world.HandlerLog.TextAt(Microsoft.Extensions.Logging.LogLevel.Error)
            .Should().Contain("Saving the Missed dose status failed").And.Contain(world.PatientId.ToString())
            .And.NotContain("Panadol").And.NotContain(CaregiverNumber);
    }
}
