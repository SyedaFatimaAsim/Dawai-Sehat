using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Features.SendReminders;
using DawaiSehat.Reminder.Messaging;
using DawaiSehat.Reminder.Messaging.Interfaces;
using DawaiSehat.Reminder.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static DawaiSehat.Reminder.Tests.SyncSchedules.Events;

namespace DawaiSehat.Reminder.Tests.SendReminders;

// Test plan: RM-102 to RM-104 and RM-114 to RM-120. The scheduler is tested with fake locks, so Redis is not needed here (the Redis lock
// itself is in RedisSchedulerLockTests). The first class needs no database; the second uses a real PostgreSQL (Docker must be running).
// No test sleeps: the tests that need two ticks to overlap hold the first tick inside the fake sender with a TaskCompletionSource.

/// <summary>Keeps the level of every log line (the CapturingLogger of the other tests keeps only the text).</summary>
public sealed class LevelLogger<T> : ILogger<T>
{
    private readonly object _lock = new();
    private readonly List<(LogLevel Level, string Text)> _entries = [];

    public IReadOnlyList<(LogLevel Level, string Text)> Entries
    {
        get { lock (_lock) return _entries.ToList(); }
    }

    public IEnumerable<string> At(LogLevel level) => Entries.Where(e => e.Level == level).Select(e => e.Text);
    public string AllText => string.Join("\n", Entries.Select(e => e.Text));

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_lock) _entries.Add((logLevel, formatter(state, exception)));
    }
}

public class SchedulerLockUnitTests
{
    private static ReminderScheduler CreateScheduler(ISchedulerLock schedulerLock, ILogger<ReminderScheduler> logger, ReminderSchedulerOptions? options = null)
    {
        // An empty service provider: any attempt to open the database throws, so these tests prove when the tick body is (not) reached.
        var provider = new ServiceCollection().BuildServiceProvider();
        return new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            Options.Create(options ?? new ReminderSchedulerOptions()), schedulerLock, logger);
    }

    private static async Task RunIgnoringTheTickError(ReminderScheduler scheduler)
    {
        try { await scheduler.RunOnceAsync(CancellationToken.None); }
        catch (InvalidOperationException) { /* the tick body has no database here: only the lock handling is under test */ }
    }

    [Fact] // RM-102
    public async Task LockNotAcquired_SkipsTheWholeTick_QuietlyAndWithoutTouchingTheDatabase()
    {
        var fakeLock = new FakeLock { Acquire = false };
        var logger = new LevelLogger<ReminderScheduler>();

        var result = await CreateScheduler(fakeLock, logger).RunOnceAsync(CancellationToken.None);

        result.Should().Be(new TickResult(0, 0));
        fakeLock.Acquired.Should().Be(1);
        fakeLock.Released.Should().Be(0);
        logger.Entries.Should().OnlyContain(e => e.Level == LogLevel.Debug); // no warning, and the tick body (it would throw) was not reached
    }

    [Fact] // RM-103
    public async Task LockAcquired_IsReleasedAfterTheTick_EvenWhenTheTickThrows()
    {
        var fakeLock = new FakeLock();
        var scheduler = CreateScheduler(fakeLock, NullLogger<ReminderScheduler>.Instance);

        var act = () => scheduler.RunOnceAsync(CancellationToken.None); // no database: the tick body throws

        await act.Should().ThrowAsync<InvalidOperationException>();
        fakeLock.Acquired.Should().Be(1);
        fakeLock.Released.Should().Be(1);
    }

    [Fact] // RM-104
    public async Task TheLockTimeToLive_ComesFromLockSeconds()
    {
        var fakeLock = new FakeLock { Acquire = false };

        await CreateScheduler(fakeLock, NullLogger<ReminderScheduler>.Instance, new ReminderSchedulerOptions { LockSeconds = 45 })
            .RunOnceAsync(CancellationToken.None);

        fakeLock.LastTimeToLive.Should().Be(TimeSpan.FromSeconds(45));
    }

    [Fact] // RM-114
    public async Task LockHeldByAnotherInstanceForThreeTicks_LogsOneWarning_NotOnEveryTick()
    {
        var logger = new LevelLogger<ReminderScheduler>();
        var scheduler = CreateScheduler(new FakeLock { Acquire = false }, logger);

        for (var tick = 0; tick < 6; tick++) await scheduler.RunOnceAsync(CancellationToken.None);

        logger.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("3 ticks in a row");
    }

    [Fact] // RM-115
    public async Task LockServiceDown_FirstFailureIsAWarning_RepeatsAreDebug_AndRecoveryIsOneInformation()
    {
        var fakeLock = new FakeLock { Throw = new TimeoutException("password=SECRET") };
        var logger = new LevelLogger<ReminderScheduler>();
        var scheduler = CreateScheduler(fakeLock, logger);

        await RunIgnoringTheTickError(scheduler);
        await RunIgnoringTheTickError(scheduler);
        await RunIgnoringTheTickError(scheduler);
        fakeLock.Throw = null;
        fakeLock.Acquire = false;
        await RunIgnoringTheTickError(scheduler);
        await RunIgnoringTheTickError(scheduler);

        logger.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("TimeoutException");
        logger.At(LogLevel.Information).Should().ContainSingle().Which.Should().Contain("available again");
        logger.AllText.Should().NotContain("SECRET");
    }

    private static ServiceProvider Provider(params (string Key, string Value)[] settings)
    {
        var values = settings.ToDictionary(x => x.Key, x => (string?)x.Value);
        values["ConnectionStrings:reminder-db"] = "Host=x";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchedulerLock(configuration);
        services.AddReminderScheduler(configuration);
        return services.BuildServiceProvider();
    }

    [Fact] // RM-104
    public void LockSeconds_DefaultsToSixty_AndBelowTenIsRejected()
    {
        Provider().GetRequiredService<IOptions<ReminderSchedulerOptions>>().Value.LockSeconds.Should().Be(60);

        var act = () => Provider(("Reminder:LockSeconds", "9")).GetRequiredService<IOptions<ReminderSchedulerOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*LockSeconds*at least 10*");
    }

    [Fact] // RM-104
    public async Task WithoutRedisSetting_NoLockIsUsed_AndWithItTheRedisLockIsRegistered_WithoutConnecting()
    {
        new ServiceCollection().AddSchedulerLock(new ConfigurationBuilder().Build()).Should().BeFalse();
        Provider().GetRequiredService<ISchedulerLock>().Should().BeOfType<NoSchedulerLock>();

        // 127.0.0.1:1 is closed. The connection is only made on first use, so registering and resolving never fails.
        await using var provider = Provider(("ConnectionStrings:redis", "127.0.0.1:1"));
        provider.GetRequiredService<ISchedulerLock>().Should().BeOfType<RedisSchedulerLock>();
    }

    [Fact] // RM-104
    public void AMalformedRedisConnectionString_StopsTheApp_AtRegistration_NotAtEveryTick()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:redis"] = "localhost:6379,notAnOption=1" }).Build();

        var act = () => new ServiceCollection().AddSchedulerLock(configuration);

        act.Should().Throw<ArgumentException>();
    }

    internal sealed class FakeLock : ISchedulerLock
    {
        public bool Acquire { get; set; } = true;
        public Exception? Throw { get; set; }
        public Action? OnAcquire { get; set; }
        public int Acquired { get; private set; }
        public int Released { get; private set; }
        public TimeSpan LastTimeToLive { get; private set; }

        public Task<IAsyncDisposable?> TryAcquireAsync(TimeSpan timeToLive, CancellationToken cancellationToken)
        {
            Acquired++;
            LastTimeToLive = timeToLive;
            if (Throw is not null) throw Throw;
            if (!Acquire) return Task.FromResult<IAsyncDisposable?>(null);
            OnAcquire?.Invoke();
            return Task.FromResult<IAsyncDisposable?>(new Handle(this));
        }

        private sealed class Handle(FakeLock owner) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                owner.Released++;
                return ValueTask.CompletedTask;
            }
        }
    }
}

[Collection("postgres")]
[Trait("Category", "Integration")]
public class SchedulerLockDatabaseTests(PostgresFixture postgres)
{
    // 08:03 in Karachi on Monday 7 Dec 2026: three minutes after the 08:00 dose.
    private static readonly DateTimeOffset At0803 = new(2026, 12, 7, 3, 3, 0, TimeSpan.Zero);

    /// <summary>A clock that stands still and whose timers fire only when the test says so (<see cref="FireTimers"/>).</summary>
    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            lock (_timers) _timers.Add(timer);
            return timer;
        }

        public void FireTimers()
        {
            ManualTimer[] timers;
            lock (_timers) timers = _timers.ToArray();
            foreach (var timer in timers) timer.Fire();
        }

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;
            public void Fire() { if (!_disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync() { _disposed = true; return ValueTask.CompletedTask; }
        }
    }

    /// <summary>Counts the sends. The first send can be held back until the test lets it go.</summary>
    private sealed class GatedSender(bool holdFirstSend) : IWhatsappSender
    {
        private readonly List<string> _sent = [];
        private int _calls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<string> Sent { get { lock (_sent) return _sent.ToList(); } }

        public Task SendMessageAsync(string phoneNumber, string message) => throw new NotSupportedException();

        public async Task SendTemplateAsync(string phoneNumber, TemplateMessage template)
        {
            if (holdFirstSend && Interlocked.Increment(ref _calls) == 1)
            {
                Entered.SetResult();
                await Gate.Task; // the first tick stays inside this send until the test releases it
            }
            lock (_sent) _sent.Add(phoneNumber);
        }
    }

    private async Task<string> DatabaseWithDueDoses(int patients = 1)
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(cs);
        for (var i = 0; i < patients; i++)
        {
            var id = Guid.NewGuid();
            db.Patients.Add(new PatientRow
            {
                Id = id, Name = "Ammi Jaan", WhatsappNumber = "92000000" + (1000 + i), Language = "ur", TimeZone = "Asia/Karachi",
                IsActive = true, AppliedAt = T0, WelcomedAt = T0,
            });
            db.PatientSchedules.Add(new PatientScheduleRow
            {
                Id = Guid.NewGuid(), PatientId = id, MedicationId = Guid.NewGuid(), MedicationName = "Panadol", Strength = "500mg",
                DoseQuantity = 1, Instructions = "AfterFood", StartDate = new DateOnly(2026, 12, 1),
                TimeOfDay = new TimeOnly(8, 0), DaysOfWeek = [1, 2, 3, 4, 5, 6, 7],
            });
        }
        await db.SaveChangesAsync();
        return cs;
    }

    private static ReminderScheduler CreateScheduler(string cs, IWhatsappSender sender, ISchedulerLock schedulerLock,
        ILogger<ReminderScheduler> logger, out ServiceProvider provider, TimeProvider? clock = null, int lockSeconds = 60)
    {
        clock ??= new ManualTimeProvider(At0803);
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddSingleton(sender);
        services.AddSingleton(new WhatsappTemplates(Options.Create(new WhatsappOptions())));
        services.AddDbContext<ReminderDbContext>(o => o.UseNpgsql(cs));
        services.AddScoped<DoseEventStore>();
        provider = services.BuildServiceProvider();
        return new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(), clock,
            Options.Create(new ReminderSchedulerOptions { LockSeconds = lockSeconds }), schedulerLock, logger);
    }

    private static async Task<int> DoseRows(string cs)
    {
        await using var db = PostgresFixture.CreateContext(cs);
        return await db.DoseEvents.CountAsync();
    }

    [Fact] // RM-105
    public async Task LockAcquired_TheTickRunsNormally_AndTheLockIsReleased()
    {
        var cs = await DatabaseWithDueDoses();
        var sender = new GatedSender(holdFirstSend: false);
        var fakeLock = new SchedulerLockUnitTests.FakeLock();
        var scheduler = CreateScheduler(cs, sender, fakeLock, NullLogger<ReminderScheduler>.Instance, out var provider);
        using var _ = provider;

        var result = await scheduler.RunOnceAsync(CancellationToken.None);

        result.Should().Be(new TickResult(1, 0));
        sender.Sent.Should().HaveCount(1);
        fakeLock.Released.Should().Be(1);
    }

    [Fact] // RM-106
    public async Task LockThrows_FailsOpen_TheTickStillRuns_WithOneWarningAndNothingPrivateLogged()
    {
        var cs = await DatabaseWithDueDoses();
        var sender = new GatedSender(holdFirstSend: false);
        var fakeLock = new SchedulerLockUnitTests.FakeLock { Throw = new TimeoutException("redis password=SECRET host=10.0.0.5") };
        var logger = new LevelLogger<ReminderScheduler>();
        var scheduler = CreateScheduler(cs, sender, fakeLock, logger, out var provider);
        using var _ = provider;

        var result = await scheduler.RunOnceAsync(CancellationToken.None);

        result.Should().Be(new TickResult(1, 0));
        sender.Sent.Should().HaveCount(1);
        logger.At(LogLevel.Warning).Should().ContainSingle(l => l.Contains("lock unavailable") && l.Contains("TimeoutException"));
        logger.AllText.Should().NotContain("SECRET").And.NotContain("10.0.0.5").And.NotContain("Ammi").And.NotContain("92000000");
    }

    [Fact] // RM-107
    public async Task TwoSchedulersOverlapping_TheSecondIsTurnedAway_AndEveryDoseIsRemindedExactlyOnce()
    {
        var cs = await DatabaseWithDueDoses(patients: 3);
        var sender = new GatedSender(holdFirstSend: true);
        var sharedLock = new InProcessLock(); // stands in for Redis: one holder at a time
        var first = CreateScheduler(cs, sender, sharedLock, NullLogger<ReminderScheduler>.Instance, out var p1);
        var second = CreateScheduler(cs, sender, sharedLock, NullLogger<ReminderScheduler>.Instance, out var p2);
        using var _1 = p1;
        using var _2 = p2;

        var firstRun = first.RunOnceAsync(CancellationToken.None);
        await sender.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the first tick holds the lock and is inside the first send
        var secondResult = await second.RunOnceAsync(CancellationToken.None); // runs to the end while the first is still busy
        sender.Gate.SetResult();
        var firstResult = await firstRun;

        secondResult.Should().Be(new TickResult(0, 0));
        firstResult.Sent.Should().Be(3);
        sender.Sent.Should().HaveCount(3).And.OnlyHaveUniqueItems();
        (await DoseRows(cs)).Should().Be(3);
    }

    [Fact] // RM-119
    public async Task SameTest_WithoutALock_SendsAReminderTwice_SoTheTestCanFail()
    {
        var cs = await DatabaseWithDueDoses(patients: 3);
        var sender = new GatedSender(holdFirstSend: true);
        var first = CreateScheduler(cs, sender, new NoSchedulerLock(), NullLogger<ReminderScheduler>.Instance, out var p1);
        var second = CreateScheduler(cs, sender, new NoSchedulerLock(), NullLogger<ReminderScheduler>.Instance, out var p2);
        using var _1 = p1;
        using var _2 = p2;

        var firstRun = first.RunOnceAsync(CancellationToken.None);
        await sender.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await second.RunOnceAsync(CancellationToken.None);
        sender.Gate.SetResult();
        await firstRun;

        sender.Sent.Should().HaveCountGreaterThan(3, "without the lock the first dose is reminded by both ticks");
        (await DoseRows(cs)).Should().Be(3, "the unique index keeps one dose ROW, but it does not stop the second message");
    }

    [Fact] // RM-117
    public async Task TheTickBudgetEnds_WhileTheTickRuns_TheTickIsCut_OneWarning_AndTheNextTickTakesOverWithoutOverlap()
    {
        var cs = await DatabaseWithDueDoses(patients: 2);
        var clock = new ManualTimeProvider(At0803);
        var sender = new GatedSender(holdFirstSend: true);
        var sharedLock = new InProcessLock();
        var logger = new LevelLogger<ReminderScheduler>();
        var first = CreateScheduler(cs, sender, sharedLock, logger, out var p1, clock);
        var second = CreateScheduler(cs, sender, sharedLock, NullLogger<ReminderScheduler>.Instance, out var p2, clock);
        using var _1 = p1;
        using var _2 = p2;

        var firstRun = first.RunOnceAsync(CancellationToken.None);
        await sender.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        (await second.RunOnceAsync(CancellationToken.None)).Should().Be(new TickResult(0, 0)); // lock held: no overlap
        clock.FireTimers();                                                                      // 80% of the lock time has passed
        sender.Gate.SetResult();
        var firstResult = await firstRun;

        firstResult.Should().Be(new TickResult(0, 1));
        logger.At(LogLevel.Warning).Should().ContainSingle(l => l.Contains("cut after 48 s"));
        sender.Sent.Should().HaveCount(1, "the send that had started finished and was recorded, the next dose was not started");

        var secondResult = await second.RunOnceAsync(CancellationToken.None); // the lock was released: this tick finishes the work
        secondResult.Should().Be(new TickResult(1, 0));
        sender.Sent.Should().HaveCount(2).And.OnlyHaveUniqueItems("each patient was reminded exactly once");
    }

    [Fact] // RM-118
    public async Task TheLockIsLostMidTick_TheOldTickFinishesCleanly_AndADuplicateMessageIsTheKnownLimit()
    {
        var cs = await DatabaseWithDueDoses(patients: 3);
        var sender = new GatedSender(holdFirstSend: true);
        var sharedLock = new InProcessLock();
        var first = CreateScheduler(cs, sender, sharedLock, NullLogger<ReminderScheduler>.Instance, out var p1);
        var second = CreateScheduler(cs, sender, sharedLock, NullLogger<ReminderScheduler>.Instance, out var p2);
        using var _1 = p1;
        using var _2 = p2;

        var firstRun = first.RunOnceAsync(CancellationToken.None);
        await sender.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        sharedLock.Expire();                                                  // Redis dropped the key while the first tick is still busy
        var secondResult = await second.RunOnceAsync(CancellationToken.None); // another instance takes over and finishes
        sender.Gate.SetResult();
        var act = () => firstRun;                                             // releasing a lock it no longer owns must not fail or free the new owner's lock

        await act.Should().NotThrowAsync();
        secondResult.Sent.Should().Be(3);
        sender.Sent.Should().HaveCountGreaterThan(3, "documented limit: the dose the first tick was sending is also sent by the second");
        (await DoseRows(cs)).Should().Be(3);
    }

    [Fact] // RM-116
    public async Task ACancelledRunOnce_ReleasesTheLock_AndIsNotReportedAsABudgetCut()
    {
        var cs = await DatabaseWithDueDoses();
        using var cancellation = new CancellationTokenSource();
        var fakeLock = new SchedulerLockUnitTests.FakeLock { OnAcquire = cancellation.Cancel };
        var logger = new LevelLogger<ReminderScheduler>();
        var scheduler = CreateScheduler(cs, new GatedSender(false), fakeLock, logger, out var provider);
        using var _ = provider;

        var act = () => scheduler.RunOnceAsync(cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        fakeLock.Released.Should().Be(1);
        logger.At(LogLevel.Warning).Should().BeEmpty();
    }

    [Fact] // RM-120
    public async Task RealRedisLock_AgainstAnUnreachableRedis_FailsOpen_WithOneWarning_AndTheReminderIsSent()
    {
        var cs = await DatabaseWithDueDoses(patients: 2);
        var sender = new GatedSender(holdFirstSend: false);
        await using var connection = new RedisConnection(RedisSchedulerLock.CreateOptions("127.0.0.1:1", timeoutMilliseconds: 300));
        var redisLock = new RedisSchedulerLock(connection, RedisSchedulerLock.KeyFor("test"), NullLogger<RedisSchedulerLock>.Instance);
        var logger = new LevelLogger<ReminderScheduler>();
        var scheduler = CreateScheduler(cs, sender, redisLock, logger, out var provider);
        using var _ = provider;

        var first = await scheduler.RunOnceAsync(CancellationToken.None);
        var second = await scheduler.RunOnceAsync(CancellationToken.None);

        first.Sent.Should().Be(2);
        second.Sent.Should().Be(0, "the doses are already reminded");
        sender.Sent.Should().HaveCount(2);
        logger.At(LogLevel.Warning).Should().ContainSingle(l => l.Contains("lock unavailable"));
    }

    /// <summary>One holder at a time, never waits: the same contract as the Redis lock. Only the owner's handle releases.</summary>
    private sealed class InProcessLock : ISchedulerLock
    {
        private readonly object _gate = new();
        private object? _owner;

        public Task<IAsyncDisposable?> TryAcquireAsync(TimeSpan timeToLive, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_owner is not null) return Task.FromResult<IAsyncDisposable?>(null);
                _owner = new object();
                return Task.FromResult<IAsyncDisposable?>(new Handle(this, _owner));
            }
        }

        /// <summary>The key expires while its owner is still working.</summary>
        public void Expire()
        {
            lock (_gate) _owner = null;
        }

        private sealed class Handle(InProcessLock owner, object token) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                lock (owner._gate)
                {
                    if (ReferenceEquals(owner._owner, token)) owner._owner = null;
                }
                return ValueTask.CompletedTask;
            }
        }
    }
}
