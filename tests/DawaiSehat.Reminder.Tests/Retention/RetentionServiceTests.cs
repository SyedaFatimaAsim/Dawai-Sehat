using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Data.Outbox;
using DawaiSehat.Reminder.Features.Retention;
using DawaiSehat.Reminder.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Reminder.Tests.Retention;

// Test plan: RM-123 to RM-129 (the settings checks are in RetentionOptionsTests, RM-130 to RM-133). Real PostgreSQL via Testcontainers
// (Docker must be running), a fixed clock, a fake logger that remembers the messages.
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class RetentionServiceTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2030, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "Secret patient text 0300";

    private static readonly Guid PatientId = Guid.NewGuid();

    private string _connectionString = null!;
    private ServiceProvider _services = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await postgres.CreateMigratedDatabaseAsync();
        _services = BuildServices(_connectionString);

        // Rows that must never be deleted, however old: the patient, a schedule, a schedule version and a dose.
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var old = Now.AddDays(-400);
        db.Patients.Add(new PatientRow
        {
            Id = PatientId, Name = Secret, WhatsappNumber = "92XXXXXXXXXX", Language = "ur", TimeZone = "Asia/Karachi",
            IsActive = true, AppliedAt = old,
        });
        db.PatientSchedules.Add(new PatientScheduleRow
        {
            Id = Guid.NewGuid(), PatientId = PatientId, MedicationId = Guid.NewGuid(), MedicationName = "Panadol",
            DoseQuantity = 1, Instructions = "AnyTime", StartDate = DateOnly.FromDateTime(old.DateTime), TimeOfDay = new TimeOnly(8, 0),
            DaysOfWeek = [1, 2, 3, 4, 5, 6, 7],
        });
        db.ScheduleVersions.Add(new ScheduleVersionRow { PatientId = PatientId, AppliedAt = old });
        db.DoseEvents.Add(new DoseEventRow
        {
            Id = Guid.NewGuid(), PatientId = PatientId, ScheduledAt = old, Medicines = "Panadol", Status = DoseStatus.Taken,
            RemindersSent = 1, CreatedAt = old,
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    private static ServiceProvider BuildServices(string connectionString) =>
        new ServiceCollection().AddDbContext<ReminderDbContext>(o => o.UseNpgsql(connectionString)).BuildServiceProvider();

    private RetentionService Create(RetentionOptions? options = null, ListLogger<RetentionService>? logger = null, ServiceProvider? services = null) =>
        new((services ?? _services).GetRequiredService<IServiceScopeFactory>(), new FixedClock(Now),
            Options.Create(options ?? new RetentionOptions()), logger ?? new ListLogger<RetentionService>());

    private async Task<long> Count(string table)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        return await db.Database.SqlQueryRaw<long>($"SELECT count(*) AS \"Value\" FROM {table}").SingleAsync();
    }

    // One row older than the period (1 day too old) and one newer (1 day younger) in every cleaned table.
    private async Task SeedOldAndNewAsync()
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        db.OutboxMessages.AddRange(
            Outbox(sentAt: Now.AddDays(-8)), Outbox(sentAt: Now.AddDays(-6)),
            Outbox(sentAt: null, createdAt: Now.AddDays(-100))); // never sent: must stay however old
        db.ProcessedEvents.AddRange(
            new ProcessedEventRow { EventId = Guid.NewGuid(), ProcessedAt = Now.AddDays(-31) },
            new ProcessedEventRow { EventId = Guid.NewGuid(), ProcessedAt = Now.AddDays(-29) });
        db.InboundMessages.AddRange(Inbound(Now.AddDays(-31)), Inbound(Now.AddDays(-29)));
        await db.SaveChangesAsync();
    }

    private static OutboxMessage Outbox(DateTimeOffset? sentAt, DateTimeOffset? createdAt = null) => new()
    {
        Id = Guid.NewGuid(), Topic = "doses", Key = "k", Type = "DoseMissed", Payload = $"{{\"name\":\"{Secret}\"}}",
        CreatedAt = createdAt ?? sentAt ?? Now, SentAt = sentAt,
    };

    private static InboundMessageRow Inbound(DateTimeOffset receivedAt) => new()
    {
        Id = Guid.NewGuid(), WhatsappMessageId = "wamid." + Guid.NewGuid().ToString("N"), FromNumber = "92XXXXXXXXXX", Type = "text",
        Body = Secret, ReceivedAt = receivedAt,
    };

    [Fact] // RM-123
    public async Task Run_DeletesOldRows_KeepsNewerOnes_InEveryTable()
    {
        await SeedOldAndNewAsync();

        var deleted = await Create().RunOnceAsync(CancellationToken.None);

        deleted.Should().Be(3);
        (await Count("outbox_messages")).Should().Be(2); // the 6-day-old sent row and the unsent one
        (await Count("processed_events")).Should().Be(1);
        (await Count("inbound_messages")).Should().Be(1);
    }

    [Fact] // RM-123
    public async Task Run_NeverDeletesUnsentOutboxRows_DoseEvents_PatientsOrSchedules_HoweverOld()
    {
        await SeedOldAndNewAsync();

        await Create(new RetentionOptions { ProcessedEventsDays = 8, InboundMessagesDays = 8 }).RunOnceAsync(CancellationToken.None);

        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.OutboxMessages.CountAsync(m => m.SentAt == null)).Should().Be(1);
        (await Count("dose_events")).Should().Be(1); // 400 days old: the adherence history
        (await Count("patients")).Should().Be(1);
        (await Count("patient_schedules")).Should().Be(1);
        (await Count("schedule_versions")).Should().Be(1);
    }

    [Fact] // RM-164: the reply retry columns do not change the cleanup: old unhandled messages go by age like the others
    public async Task Run_DeletesOldInboundMessages_AlsoWhenTheyWereNeverHandled()
    {
        await using (var db = PostgresFixture.CreateContext(_connectionString))
        {
            var unhandled = Inbound(Now.AddDays(-31));
            unhandled.HandleAttempts = 5;
            unhandled.LastAttemptAt = Now.AddDays(-31);
            var handled = Inbound(Now.AddDays(-31));
            handled.HandledAt = Now.AddDays(-31);
            db.InboundMessages.AddRange(unhandled, handled, Inbound(Now.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        await Create().RunOnceAsync(CancellationToken.None);

        (await Count("inbound_messages")).Should().Be(1); // only the young unhandled message stays
    }

    [Fact] // RM-124
    public async Task Run_DeletesInSeveralBatches_UntilNothingOldIsLeft()
    {
        await AddOldProcessedEvents(25);

        var deleted = await Create(new RetentionOptions { BatchSize = 10 }).RunOnceAsync(CancellationToken.None); // 10 + 10 + 5

        deleted.Should().Be(25);
        (await Count("processed_events")).Should().Be(0);
    }

    [Fact] // RM-125
    public async Task Run_StopsAtTheBatchCap_AndTheNextRunContinues()
    {
        await AddOldProcessedEvents(RetentionService.MaxBatchesPerRun + 5);
        var logger = new ListLogger<RetentionService>();
        var service = Create(new RetentionOptions { BatchSize = 1 }, logger);

        (await service.RunOnceAsync(CancellationToken.None)).Should().Be(RetentionService.MaxBatchesPerRun);
        (await Count("processed_events")).Should().Be(5);
        logger.Messages.Should().ContainSingle(m => m.Contains("reached the limit of 20 batches") && m.Contains("processed_events"));

        (await service.RunOnceAsync(CancellationToken.None)).Should().Be(5);
        (await Count("processed_events")).Should().Be(0);
    }

    [Fact] // RM-126
    public async Task Run_WithDaysZero_LeavesThatTableAlone_AndStillCleansTheOthers()
    {
        await SeedOldAndNewAsync();

        await Create(new RetentionOptions { InboundMessagesDays = 0, OutboxSentDays = 0 }).RunOnceAsync(CancellationToken.None);

        (await Count("inbound_messages")).Should().Be(2);
        (await Count("outbox_messages")).Should().Be(3);
        (await Count("processed_events")).Should().Be(1); // cleaned
    }

    [Fact] // RM-127
    public async Task Run_AfterADatabaseError_LogsOnlyTheErrorType_AndTheNextRunWorks()
    {
        await SeedOldAndNewAsync();
        var logger = new ListLogger<RetentionService>();
        var service = Create(logger: logger);
        await ExecuteAsync("ALTER TABLE inbound_messages RENAME TO inbound_messages_gone");

        var failedRun = await service.RunOnceAsync(CancellationToken.None); // must not throw

        failedRun.Should().Be(2); // the other two tables were still cleaned
        logger.Messages.Should().Contain(m => m.Contains("inbound_messages") && m.Contains("PostgresException"));
        logger.Messages.Should().NotContain(m => m.Contains(Secret));

        await ExecuteAsync("ALTER TABLE inbound_messages_gone RENAME TO inbound_messages");
        (await service.RunOnceAsync(CancellationToken.None)).Should().Be(1);
        (await Count("inbound_messages")).Should().Be(1);
    }

    [Fact] // RM-127
    public async Task BackgroundJob_WhenTheDatabaseIsUnreachable_KeepsRunning_AndLogsTheTypeOnly()
    {
        var logger = new ListLogger<RetentionService>();
        await using var broken = BuildServices("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=1;Pooling=false");
        var service = Create(logger: logger, services: broken);

        await service.StartAsync(CancellationToken.None); // would throw if the job crashed
        await WaitForAsync(() => logger.Messages.Count >= 3);
        await service.StopAsync(CancellationToken.None);

        logger.Messages.Should().Contain(m => m.Contains("failed") && m.Contains("Exception"));
        logger.Messages.Should().NotContain(m => m.Contains("Password") || m.Contains("127.0.0.1"));
    }

    [Fact] // RM-128
    public async Task TwoServicesAtTheSameTime_DeleteEveryRowOnce_WithoutErrors()
    {
        await AddOldProcessedEvents(1500);
        var loggerA = new ListLogger<RetentionService>();
        var loggerB = new ListLogger<RetentionService>();
        var options = new RetentionOptions { BatchSize = 100 };

        var results = await Task.WhenAll(
            Create(options, loggerA).RunOnceAsync(CancellationToken.None),
            Create(options, loggerB).RunOnceAsync(CancellationToken.None));

        results.Sum().Should().Be(1500); // every row counted by exactly one of the two
        (await Count("processed_events")).Should().Be(0);
        loggerA.Messages.Concat(loggerB.Messages).Should().NotContain(m => m.Contains("failed"));
    }

    [Fact] // RM-129
    public async Task Logs_ContainCountsOnly_NoRowData()
    {
        await SeedOldAndNewAsync();
        var logger = new ListLogger<RetentionService>();

        await Create(logger: logger).RunOnceAsync(CancellationToken.None);

        logger.Messages.Should().Contain(m => m.Contains("deleted 1 row(s) from inbound_messages"));
        logger.Messages.Should().NotContain(m => m.Contains(Secret) || m.Contains("92XXXXXXXXXX"));
    }

    private async Task AddOldProcessedEvents(int count)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        for (var i = 0; i < count; i++)
            db.ProcessedEvents.Add(new ProcessedEventRow { EventId = Guid.NewGuid(), ProcessedAt = Now.AddDays(-40).AddMinutes(i) });
        await db.SaveChangesAsync();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!condition() && DateTime.UtcNow < until) await Task.Delay(50);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly List<string> _messages = [];

        public List<string> Messages { get { lock (_messages) return [.. _messages]; } }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_messages) _messages.Add(formatter(state, exception) + exception?.Message);
        }
    }
}
