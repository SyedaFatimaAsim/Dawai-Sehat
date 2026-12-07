using DawaiSehat.Contracts;
using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Features.SyncSchedules;
using DawaiSehat.Reminder.Tests.Integration;
using DawaiSehat.Reminder.Tests.Messaging;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DawaiSehat.Reminder.Tests.SyncSchedules.Events;

namespace DawaiSehat.Reminder.Tests.SyncSchedules;

// Test plan: RM-12, RM-13, RM-19. Fake consumer (no Kafka), real PostgreSQL (Docker must be running).
[Collection("postgres")]
[Trait("Category", "Integration")]
public class ScheduleSyncServiceTests(PostgresFixture postgres)
{
    private static ServiceProvider BuildProvider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContext<ReminderDbContext>(o => o.UseNpgsql(connectionString));
        services.AddScoped<ScheduleEventHandler>();
        return services.BuildServiceProvider();
    }

    [Fact] // RM-12
    public async Task ProcessOnce_DatabaseFails_DoesNotCommitAndSucceedsOnTheNextTry()
    {
        var cs = await postgres.CreateEmptyDatabaseAsync(); // no tables yet: every save fails
        using var provider = BuildProvider(cs);
        var consumer = new FakeEventConsumer();
        var logger = new CapturingLogger<ScheduleSyncService>();
        var service = new ScheduleSyncService(provider.GetRequiredService<IServiceScopeFactory>(), consumer, logger);
        var message = Message(Topics.Medications, Serialize(Schedule(PatientA, T0, Medicine("Secretmedicine", "08:00"))), offset: 7);

        var first = await service.ProcessOnceAsync(message, CancellationToken.None);

        first.Should().BeFalse();
        consumer.Committed.Should().BeEmpty();
        logger.AllText.Should().NotContain("Secretmedicine");

        // The database comes back (migrated): the SAME message is applied and now committed.
        await using (var db = PostgresFixture.CreateContext(cs)) await db.Database.MigrateAsync();
        var second = await service.ProcessOnceAsync(message, CancellationToken.None);

        second.Should().BeTrue();
        consumer.Committed.Should().ContainSingle().Which.Offset.Should().Be(7);
        await using var check = PostgresFixture.CreateContext(cs);
        (await check.PatientSchedules.CountAsync()).Should().Be(1);
    }

    [Fact] // RM-19
    public async Task ProcessOnce_DatabaseRefusesTheData_IsSkippedAndCommittedWithoutLoggingTheData()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        // A constraint the message will break (SQLSTATE 23514, class 23): stands for any value the database refuses.
        await using (var db = PostgresFixture.CreateContext(cs))
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE patient_schedules ADD CONSTRAINT ck_test_no_bad CHECK (medication_name <> 'Secretbad')");
        using var provider = BuildProvider(cs);
        var consumer = new FakeEventConsumer();
        var logger = new CapturingLogger<ScheduleSyncService>();
        var service = new ScheduleSyncService(provider.GetRequiredService<IServiceScopeFactory>(), consumer, logger);
        var message = Message(Topics.Medications, Serialize(Schedule(PatientA, T0, Medicine("Secretbad", "08:00"))), offset: 9);

        var finished = await service.ProcessOnceAsync(message, CancellationToken.None);

        finished.Should().BeTrue();
        consumer.Committed.Should().ContainSingle().Which.Offset.Should().Be(9);
        logger.AllText.Should().Contain("9").And.NotContain("Secretbad");
        await using var check = PostgresFixture.CreateContext(cs);
        (await check.PatientSchedules.CountAsync()).Should().Be(0);
        (await check.ProcessedEvents.CountAsync()).Should().Be(0); // the transaction was rolled back
    }

    [Fact] // RM-13
    public async Task Run_QueuedMessages_AreAppliedInOrderAndEachOffsetIsCommitted()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        using var provider = BuildProvider(cs);
        var consumer = new FakeEventConsumer();
        var allCommitted = new TaskCompletionSource();
        consumer.OnCommit = _ => { if (consumer.Committed.Count == 3) allCommitted.TrySetResult(); };
        consumer.Enqueue(Message(Topics.Medications, Serialize(Schedule(PatientA, T0, Medicine("Panadol", "08:00"))), offset: 0));
        consumer.Enqueue(Message(Topics.Patients, "garbage", offset: 1));
        consumer.Enqueue(Message(Topics.Medications, Serialize(Schedule(PatientA, T0.AddMinutes(1), Medicine("Disprin", "09:00"))), offset: 2));
        var service = new ScheduleSyncService(
            provider.GetRequiredService<IServiceScopeFactory>(), consumer, new CapturingLogger<ScheduleSyncService>());

        await service.StartAsync(CancellationToken.None);
        var finishedInTime = await Task.WhenAny(allCommitted.Task, Task.Delay(TimeSpan.FromSeconds(30))) == allCommitted.Task;
        await service.StopAsync(CancellationToken.None);

        finishedInTime.Should().BeTrue();
        consumer.SubscribedTopics.Should().BeEquivalentTo([Topics.Patients, Topics.Medications]);
        consumer.Committed.Select(m => m.Offset).Should().Equal(0, 1, 2);
        await using var db = PostgresFixture.CreateContext(cs);
        var rows = await db.PatientSchedules.AsNoTracking().ToListAsync();
        rows.Should().ContainSingle().Which.MedicationName.Should().Be("Disprin");
    }
}
