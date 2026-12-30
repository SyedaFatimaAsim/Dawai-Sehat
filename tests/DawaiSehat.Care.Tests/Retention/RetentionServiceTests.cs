using DawaiSehat.Care.Data;
using DawaiSehat.Care.Data.Outbox;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Retention;
using DawaiSehat.Care.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Care.Tests.Retention;

// Test plan: CA-172 to CA-178 (the settings checks are in RetentionOptionsTests, CA-179 to CA-182). Real PostgreSQL via Testcontainers
// (Docker must be running), a fixed clock, a fake logger that remembers the messages.
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class RetentionServiceTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2030, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "Secret Patient Name 0300";

    private static readonly Guid CaregiverId = Guid.NewGuid();
    private static readonly Guid PatientId = Guid.NewGuid();

    private string _connectionString = null!;
    private ServiceProvider _services = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await postgres.CreateMigratedDatabaseAsync();
        _services = BuildServices(_connectionString);

        await using var db = PostgresFixture.CreateContext(_connectionString);
        var email = $"{CaregiverId:N}@example.test";
        db.Users.Add(new Caregiver
        {
            Id = CaregiverId, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email,
            NormalizedEmail = email.ToUpperInvariant(), Name = "Caregiver", WhatsappNumber = "92XXXXXXXXXX",
            SecurityStamp = Guid.NewGuid().ToString(),
        });
        db.Patients.Add(new Patient
        {
            Id = PatientId, CaregiverId = CaregiverId, Name = Secret, WhatsappNumber = "92XXXXXXXXXX",
            Language = "ur", TimeZone = "Asia/Karachi", IsActive = true, CreatedAt = Now.AddDays(-400),
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    private static ServiceProvider BuildServices(string connectionString) =>
        new ServiceCollection().AddDbContext<CareDbContext>(o => o.UseNpgsql(connectionString)).BuildServiceProvider();

    private RetentionService Create(RetentionOptions? options = null, ListLogger<RetentionService>? logger = null, ServiceProvider? services = null) =>
        new((services ?? _services).GetRequiredService<IServiceScopeFactory>(), new FixedClock(Now),
            Options.Create(options ?? new RetentionOptions()), logger ?? new ListLogger<RetentionService>());

    private async Task<long> Count(string table)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        return await db.Database.SqlQueryRaw<long>($"SELECT count(*) AS \"Value\" FROM {table}").SingleAsync();
    }

    // One row older than the period (1 day too old) and one newer (1 day younger) in every cleaned table, plus rows that must never go.
    private async Task SeedOldAndNewAsync()
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        db.OutboxMessages.AddRange(
            Outbox(sentAt: Now.AddDays(-8)), Outbox(sentAt: Now.AddDays(-6)),
            Outbox(sentAt: null, createdAt: Now.AddDays(-100))); // never sent: must stay however old
        db.ProcessedEvents.AddRange(
            new ProcessedEvent { EventId = Guid.NewGuid(), ProcessedAt = Now.AddDays(-31) },
            new ProcessedEvent { EventId = Guid.NewGuid(), ProcessedAt = Now.AddDays(-29) });
        db.DoseStatuses.AddRange(
            DoseStatus(Now.AddDays(-91)), DoseStatus(Now.AddDays(-89)));
        db.CaregiverAlerts.AddRange(Alert(Now.AddDays(-181)), Alert(Now.AddDays(-179)));
        await db.SaveChangesAsync();
    }

    private static OutboxMessage Outbox(DateTimeOffset? sentAt, DateTimeOffset? createdAt = null) => new()
    {
        Id = Guid.NewGuid(), Topic = "care.patients", Key = "k", Type = "PatientRegistered", Payload = $"{{\"name\":\"{Secret}\"}}",
        CreatedAt = createdAt ?? sentAt ?? Now, SentAt = sentAt,
    };

    // The status row is old by the time the dose was due; UpdatedAt is deliberately fresh to prove it is not used.
    private static DoseStatusEntry DoseStatus(DateTimeOffset scheduledAt) => new()
    {
        PatientId = PatientId, ScheduledAt = scheduledAt, DoseId = Guid.NewGuid(), Status = DoseOutcome.Taken, UpdatedAt = Now,
    };

    private static CaregiverAlert Alert(DateTimeOffset createdAt) => new()
    {
        Id = Guid.NewGuid(), SourceEventId = Guid.NewGuid(), CaregiverId = CaregiverId, PatientId = PatientId,
        Type = AlertType.Missed, Medicines = Secret, CreatedAt = createdAt,
    };

    [Fact] // CA-172
    public async Task Run_DeletesOldRows_KeepsNewerOnes_InEveryTable()
    {
        await SeedOldAndNewAsync();

        var deleted = await Create().RunOnceAsync(CancellationToken.None);

        deleted.Should().Be(4);
        (await Count("outbox_messages")).Should().Be(2); // the 6-day-old sent row and the unsent one
        (await Count("processed_events")).Should().Be(1);
        (await Count("dose_status")).Should().Be(1);
        (await Count("caregiver_alerts")).Should().Be(1);
    }

    [Fact] // CA-172
    public async Task Run_NeverDeletesUnsentOutboxRows_PatientsOrCaregivers_HoweverOld()
    {
        await SeedOldAndNewAsync();

        await Create().RunOnceAsync(CancellationToken.None);

        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.OutboxMessages.CountAsync(m => m.SentAt == null)).Should().Be(1);
        (await Count("patients")).Should().Be(1); // created 400 days ago
        (await Count("caregivers")).Should().Be(1);
    }
    [Fact] // CA-172
    public async Task Run_DeletesAlertsOlderThan180Days_WhetherSeenOrNot_SentOrNot()
    {
        // The rule is by age only. An unsent alert is dead after 24 hours of retries anyway; an unseen one is simply old history.
        await using (var db = PostgresFixture.CreateContext(_connectionString))
        {
            var seen = Alert(Now.AddDays(-181)); seen.SeenAt = Now.AddDays(-180);
            var sent = Alert(Now.AddDays(-181)); sent.WhatsappSentAt = Now.AddDays(-181);
            var unsentAndUnseen = Alert(Now.AddDays(-181)); // WhatsappSentAt and SeenAt stay empty
            db.CaregiverAlerts.AddRange(seen, sent, unsentAndUnseen, Alert(Now.AddDays(-179)));
            await db.SaveChangesAsync();
        }

        (await Create().RunOnceAsync(CancellationToken.None)).Should().Be(3);

        (await Count("caregiver_alerts")).Should().Be(1); // only the 179-day-old alert
    }


    [Fact] // CA-173
    public async Task Run_DeletesInSeveralBatches_UntilNothingOldIsLeft()
    {
        await AddOldProcessedEvents(25);

        var deleted = await Create(new RetentionOptions { BatchSize = 10 }).RunOnceAsync(CancellationToken.None); // 10 + 10 + 5

        deleted.Should().Be(25);
        (await Count("processed_events")).Should().Be(0);
    }

    [Fact] // CA-174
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

    [Fact] // CA-175
    public async Task Run_WithDaysZero_LeavesThatTableAlone_AndStillCleansTheOthers()
    {
        await SeedOldAndNewAsync();

        await Create(new RetentionOptions { ProcessedEventsDays = 0, AlertsDays = 0 }).RunOnceAsync(CancellationToken.None);

        (await Count("processed_events")).Should().Be(2);
        (await Count("caregiver_alerts")).Should().Be(2);
        (await Count("outbox_messages")).Should().Be(2); // cleaned
        (await Count("dose_status")).Should().Be(1); // cleaned
    }

    [Fact] // CA-176
    public async Task Run_AfterADatabaseError_LogsOnlyTheErrorType_AndTheNextRunWorks()
    {
        await SeedOldAndNewAsync();
        var logger = new ListLogger<RetentionService>();
        var service = Create(logger: logger);
        await ExecuteAsync("ALTER TABLE processed_events RENAME TO processed_events_gone");

        var failedRun = await service.RunOnceAsync(CancellationToken.None); // must not throw

        failedRun.Should().Be(3); // the other three tables were still cleaned
        logger.Messages.Should().Contain(m => m.Contains("processed_events") && m.Contains("PostgresException"));
        logger.Messages.Should().NotContain(m => m.Contains(Secret));

        await ExecuteAsync("ALTER TABLE processed_events_gone RENAME TO processed_events");
        (await service.RunOnceAsync(CancellationToken.None)).Should().Be(1);
        (await Count("processed_events")).Should().Be(1);
    }

    [Fact] // CA-176
    public async Task BackgroundJob_WhenTheDatabaseIsUnreachable_KeepsRunning_AndLogsTheTypeOnly()
    {
        var logger = new ListLogger<RetentionService>();
        await using var broken = BuildServices("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=1;Pooling=false");
        var service = Create(logger: logger, services: broken);

        await service.StartAsync(CancellationToken.None); // would throw if the job crashed
        await WaitForAsync(() => logger.Messages.Count >= 4);
        await service.StopAsync(CancellationToken.None);

        logger.Messages.Should().Contain(m => m.Contains("failed") && m.Contains("Exception"));
        logger.Messages.Should().NotContain(m => m.Contains("Password") || m.Contains("127.0.0.1"));
    }

    [Fact] // CA-177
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

    [Fact] // CA-178
    public async Task Logs_ContainCountsOnly_NoRowData()
    {
        await SeedOldAndNewAsync();
        var logger = new ListLogger<RetentionService>();

        await Create(logger: logger).RunOnceAsync(CancellationToken.None);

        logger.Messages.Should().Contain(m => m.Contains("deleted 1 row(s) from caregiver_alerts"));
        logger.Messages.Should().NotContain(m => m.Contains(Secret) || m.Contains("92XXXXXXXXXX"));
    }

    private async Task AddOldProcessedEvents(int count)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        for (var i = 0; i < count; i++)
            db.ProcessedEvents.Add(new ProcessedEvent { EventId = Guid.NewGuid(), ProcessedAt = Now.AddDays(-40).AddMinutes(i) });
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
