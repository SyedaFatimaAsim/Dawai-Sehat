using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Alerts;
using DawaiSehat.Care.Tests.Integration;
using DawaiSehat.Contracts;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static DawaiSehat.Care.Tests.Alerts.AlertWorld;

namespace DawaiSehat.Care.Tests.Alerts;

// Test plan: CA-64 to CA-75. Fake WhatsApp sender, real PostgreSQL (Docker must be running).
[Collection("postgres")]
[Trait("Category", "Integration")]
public class AlertEventHandlerTests(PostgresFixture postgres)
{
    private async Task<AlertWorld> NewWorldAsync(string timeZone = "Asia/Karachi")
    {
        var world = new AlertWorld(await postgres.CreateMigratedDatabaseAsync());
        await world.SeedAsync(timeZone);
        return world;
    }

    private static async Task<HandleResult> Handle(AlertWorld world, string? type, string payload)
    {
        using var scope = world.ScopeFactory.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<AlertEventHandler>();
        return await handler.HandleAsync(type, payload, CancellationToken.None);
    }

    [Fact] // CA-64
    public async Task DoseMissed_SavesOneAlertAndSendsOneTemplateWithTheRightParameters()
    {
        using var world = await NewWorldAsync();
        var eventId = Guid.NewGuid();

        var result = await Handle(world, nameof(DoseMissed), Missed(world.PatientId, eventId));

        result.Should().Be(HandleResult.Applied);
        await using var db = world.NewDb();
        var alert = await db.CaregiverAlerts.SingleAsync();
        alert.Type.Should().Be(AlertType.Missed);
        alert.SourceEventId.Should().Be(eventId);
        alert.CaregiverId.Should().Be(world.CaregiverId);
        alert.PatientId.Should().Be(world.PatientId);
        alert.Medicines.Should().Be("Panadol 500mg, Brufen");
        alert.ScheduledAt.Should().Be(new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero));
        alert.DoseId.Should().NotBeNull();
        alert.SeenAt.Should().BeNull();
        alert.CreatedAt.Should().Be(Now);
        alert.WhatsappSentAt.Should().Be(Now);
        alert.WhatsappAttempts.Should().Be(1); // the first send counts as attempt 1

        var sent = world.Sender.Sent.Should().ContainSingle().Subject;
        sent.PhoneNumber.Should().Be(CaregiverNumber);
        sent.Template.Name.Should().Be("caregiver_missed_dose");
        sent.Template.Language.Should().Be("en");
        // 08:00 UTC is 13:00 in Asia/Karachi (UTC+5).
        sent.Template.BodyParameters.Should().Equal(CaregiverName, PatientName, "Panadol 500mg, Brufen", "13:00");
    }

    [Fact] // CA-65
    public async Task PatientUnwell_SavesAnUnwellAlertAndSendsTheUnwellTemplate()
    {
        using var world = await NewWorldAsync();

        var result = await Handle(world, nameof(PatientUnwell), Unwell(world.PatientId));

        result.Should().Be(HandleResult.Applied);
        await using var db = world.NewDb();
        var alert = await db.CaregiverAlerts.SingleAsync();
        alert.Type.Should().Be(AlertType.Unwell);
        alert.DoseId.Should().BeNull();
        alert.ScheduledAt.Should().BeNull();
        alert.Medicines.Should().BeNull();
        alert.WhatsappSentAt.Should().Be(Now);

        var sent = world.Sender.Sent.Should().ContainSingle().Subject;
        sent.Template.Name.Should().Be("caregiver_unwell_alert");
        sent.Template.BodyParameters.Should().Equal(CaregiverName, PatientName);
    }

    [Fact] // CA-66
    public async Task SameEventTwice_MakesOneAlertAndOneSend()
    {
        using var world = await NewWorldAsync();
        var payload = Missed(world.PatientId, Guid.NewGuid());

        var first = await Handle(world, nameof(DoseMissed), payload);
        var second = await Handle(world, nameof(DoseMissed), payload);

        first.Should().Be(HandleResult.Applied);
        second.Should().Be(HandleResult.Duplicate);
        await using var db = world.NewDb();
        (await db.CaregiverAlerts.CountAsync()).Should().Be(1);
        (await db.ProcessedEvents.CountAsync()).Should().Be(1);
        world.Sender.Sent.Should().HaveCount(1);
    }

    [Fact] // CA-67
    public async Task UnknownPatient_IsSkippedWithoutAlertOrSend_AndLogsOnlyIds()
    {
        using var world = await NewWorldAsync();
        var stranger = Guid.NewGuid();

        var result = await Handle(world, nameof(DoseMissed), Missed(stranger, medicines: "Secretmedicine"));

        result.Should().Be(HandleResult.UnknownPatient);
        await using var db = world.NewDb();
        (await db.CaregiverAlerts.CountAsync()).Should().Be(0);
        (await db.ProcessedEvents.CountAsync()).Should().Be(0);
        world.Sender.Sent.Should().BeEmpty();
        world.HandlerLog.AllText.Should().Contain(stranger.ToString()).And.NotContain("Secretmedicine");
    }

    [Theory] // CA-68
    [InlineData(null, "{}")]
    [InlineData("SomethingElse", "{}")]
    [InlineData(nameof(DoseMissed), "this is not json")]
    [InlineData(nameof(DoseMissed), "")]
    [InlineData(nameof(DoseMissed), "null")]
    [InlineData(nameof(PatientUnwell), "{}")]
    public async Task UnreadableMessage_IsReportedAndSavesNothing(string? type, string payload)
    {
        using var world = await NewWorldAsync();

        var result = await Handle(world, type, payload);

        result.Should().Be(HandleResult.Unreadable);
        await using var db = world.NewDb();
        (await db.CaregiverAlerts.CountAsync()).Should().Be(0);
        world.Sender.Sent.Should().BeEmpty();
    }

    [Fact] // CA-68
    public async Task DoseMissedWithoutMedicines_IsUnreadable()
    {
        using var world = await NewWorldAsync();

        var result = await Handle(world, nameof(DoseMissed), Missed(world.PatientId, medicines: "   "));

        result.Should().Be(HandleResult.Unreadable);
    }

    [Fact] // CA-69
    public async Task WhatsappFails_AlertStaysWithoutSentTime_AndOnlyIdsAndErrorTypeAreLogged()
    {
        using var world = await NewWorldAsync();
        world.Sender.Failure = new InvalidOperationException("boom 920000000001 Secretpatient");

        var result = await Handle(world, nameof(DoseMissed), Missed(world.PatientId, medicines: "Secretmedicine"));

        result.Should().Be(HandleResult.Applied);
        await using var db = world.NewDb();
        var alert = await db.CaregiverAlerts.SingleAsync();
        alert.WhatsappSentAt.Should().BeNull();
        alert.WhatsappAttempts.Should().Be(1);
        world.AllLogs.Should().Contain(alert.Id.ToString()).And.Contain(nameof(InvalidOperationException))
            .And.NotContain("920000000001").And.NotContain("Secretpatient").And.NotContain("Secretmedicine");
    }

    [Fact] // CA-69
    public async Task ProcessOnce_WhatsappFails_StillCommitsTheOffset()
    {
        using var world = await NewWorldAsync();
        world.Sender.Failure = new InvalidOperationException("boom");
        var consumer = new FakeEventConsumer();
        var service = world.NewService(consumer);
        var message = Message(nameof(DoseMissed), Missed(world.PatientId), offset: 11);

        var finished = await service.ProcessOnceAsync(message, CancellationToken.None);

        finished.Should().BeTrue();
        consumer.Committed.Should().ContainSingle().Which.Offset.Should().Be(11);
    }

    [Fact] // CA-70
    public async Task Logs_NeverHoldNamesNumbersOrMedicines()
    {
        using var world = await NewWorldAsync();
        var consumer = new FakeEventConsumer();
        var service = world.NewService(consumer);

        await service.ProcessOnceAsync(Message(nameof(DoseMissed), Missed(world.PatientId, medicines: "Secretmedicine")), CancellationToken.None);
        await service.ProcessOnceAsync(Message(nameof(PatientUnwell), Unwell(world.PatientId)), CancellationToken.None);
        world.Sender.Failure = new InvalidOperationException("failed for 920000000001");
        await service.ProcessOnceAsync(Message(nameof(DoseMissed), Missed(world.PatientId, medicines: "Secretmedicine")), CancellationToken.None);
        await service.ProcessOnceAsync(Message(nameof(DoseMissed), "Secretmedicine not json"), CancellationToken.None);

        var logs = world.AllLogs;
        logs.Should().NotBeEmpty();
        logs.Should().NotContain("Secretmedicine").And.NotContain(PatientName).And.NotContain(CaregiverName)
            .And.NotContain(CaregiverNumber);
    }

    [Fact] // CA-71
    public async Task ProcessOnce_DatabaseFails_DoesNotCommitAndSucceedsOnTheNextTry()
    {
        // An empty database has no tables, so every query fails.
        using var world = new AlertWorld(await postgres.CreateEmptyDatabaseAsync());
        var consumer = new FakeEventConsumer();
        var service = world.NewService(consumer);
        var message = Message(nameof(PatientUnwell), Unwell(world.PatientId), offset: 7);

        (await service.ProcessOnceAsync(message, CancellationToken.None)).Should().BeFalse();
        consumer.Committed.Should().BeEmpty();

        // The database comes back (migrated) and the patient exists: the SAME message is now handled and committed.
        await using (var db = world.NewDb()) await db.Database.MigrateAsync();
        await world.SeedAsync();
        var second = await service.ProcessOnceAsync(Message(nameof(PatientUnwell), Unwell(world.PatientId), offset: 7), CancellationToken.None);

        second.Should().BeTrue();
        consumer.Committed.Should().ContainSingle().Which.Offset.Should().Be(7);
    }

    [Fact] // CA-72
    public async Task VeryLongMedicineList_IsCutToTheLimitNotDropped()
    {
        using var world = await NewWorldAsync();

        var result = await Handle(world, nameof(DoseMissed), Missed(world.PatientId, medicines: new string('m', 900)));

        result.Should().Be(HandleResult.Applied);
        await using var db = world.NewDb();
        (await db.CaregiverAlerts.SingleAsync()).Medicines!.Length.Should().Be(CaregiverAlert.MaxMedicinesLength);
    }

    [Fact] // CA-73
    public async Task TwoEventsForTheSameDoseTime_AreTwoAlerts_OneForEachEvent()
    {
        using var world = await NewWorldAsync();

        await Handle(world, nameof(DoseMissed), Missed(world.PatientId));
        await Handle(world, nameof(PatientUnwell), Unwell(world.PatientId));

        await using var db = world.NewDb();
        (await db.CaregiverAlerts.Select(a => a.Type).ToListAsync()).Should().BeEquivalentTo([AlertType.Missed, AlertType.Unwell]);
    }

    [Fact] // CA-74
    public async Task SourceEventIdIsUniqueInTheDatabase()
    {
        using var world = await NewWorldAsync();
        var eventId = Guid.NewGuid();
        await Handle(world, nameof(PatientUnwell), Unwell(world.PatientId, eventId));

        await using var db = world.NewDb();
        var act = () => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO caregiver_alerts (id, source_event_id, caregiver_id, patient_id, type, created_at)
            VALUES ({Guid.NewGuid()}, {eventId}, {world.CaregiverId}, {world.PatientId}, 'Unwell', {Now})
            """);

        await act.Should().ThrowAsync<PostgresException>().Where(e => e.SqlState == "23505" && e.ConstraintName == "ux_caregiver_alerts_source_event_id");
    }

    [Fact] // CA-75
    public async Task Service_RunsQueuedMessages_SubscribesToDosesAndCommitsEachOffset()
    {
        using var world = await NewWorldAsync();
        var consumer = new FakeEventConsumer();
        consumer.Enqueue(Message(nameof(DoseMissed), Missed(world.PatientId), offset: 1));
        consumer.Enqueue(Message(nameof(PatientUnwell), Unwell(world.PatientId), offset: 2));
        consumer.Enqueue(Message(nameof(DoseMissed), "garbage", offset: 3));
        var service = world.NewService(consumer);

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (consumer.Committed.Count < 3 && DateTime.UtcNow < deadline) await Task.Delay(50);
        await service.StopAsync(CancellationToken.None);

        consumer.SubscribedTopics.Should().Equal("doses");
        consumer.Committed.Select(m => m.Offset).Should().Equal(1, 2, 3);
        await using var db = world.NewDb();
        (await db.CaregiverAlerts.CountAsync()).Should().Be(2);
    }
}
