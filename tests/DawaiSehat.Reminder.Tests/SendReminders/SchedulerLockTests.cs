using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Features.SendReminders;
using DawaiSehat.Reminder.Messaging;
using DawaiSehat.Reminder.Messaging.Interfaces;
using DawaiSehat.Reminder.Tests.Integration;
using DawaiSehat.Reminder.Tests.Messaging;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static DawaiSehat.Reminder.Tests.SyncSchedules.Events;

namespace DawaiSehat.Reminder.Tests.SendReminders;

// Test plan: RM-102 to RM-107. The scheduler is tested with a fake lock, so Redis is not needed here (the Redis lock itself is in RedisSchedulerLockTests).
// The first tests need no database; the "Postgres" ones use a real database (Docker must be running).
public class SchedulerLockUnitTests
{
    private static ReminderScheduler CreateScheduler(ISchedulerLock schedulerLock, CapturingLogger<ReminderScheduler> logger, ReminderSchedulerOptions? options = null)
    {
        // An empty service provider: any attempt to open the database throws, so these tests prove when the tick body is (not) reached.
        var provider = new ServiceCollection().BuildServiceProvider();
        return new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            Options.Create(options ?? new ReminderSchedulerOptions()), schedulerLock, logger);
    }

    [Fact] // RM-102
    public async Task LockNotAcquired_SkipsTheWholeTick_QuietlyAndWithoutTouchingTheDatabase()
    {
        var fakeLock = new FakeLock { Acquire = false };
        var logger = new CapturingLogger<ReminderScheduler>();

        var result = await CreateScheduler(fakeLock, logger).RunOnceAsync(CancellationToken.None);

        result.Should().Be(new TickResult(0, 0));
        fakeLock.Acquired.Should().Be(1);
        fakeLock.Released.Should().Be(0);
        logger.AllText.Should().NotContain("failed"); // the tick body was never reached (it would throw: no database here)
    }

    [Fact] // RM-103
    public async Task LockAcquired_IsReleasedAfterTheTick_EvenWhenTheTickThrows()
    {
        var fakeLock = new FakeLock();
        var scheduler = CreateScheduler(fakeLock, new CapturingLogger<ReminderScheduler>());

        var act = () => scheduler.RunOnceAsync(CancellationToken.None); // no database: the tick body throws

        await act.Should().ThrowAsync<InvalidOperationException>();
        fakeLock.Acquired.Should().Be(1);
        fakeLock.Released.Should().Be(1);
    }

    [Fact] // RM-104
    public async Task TheLockTimeToLive_ComesFromLockSeconds()
    {
        var fakeLock = new FakeLock { Acquire = false };

        await CreateScheduler(fakeLock, new CapturingLogger<ReminderScheduler>(), new ReminderSchedulerOptions { LockSeconds = 45 })
            .RunOnceAsync(CancellationToken.None);

        fakeLock.LastTimeToLive.Should().Be(TimeSpan.FromSeconds(45));
    }

    private static ServiceProvider Provider(params (string Key, string Value)[] settings)
    {
        var values = settings.ToDictionary(x => x.Key, x => (string?)x.Value);
        values["ConnectionStrings:reminder-db"] = "Host=x";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReminderScheduler(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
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
    public void WithoutRedisSetting_NoLockIsUsed_AndWithItTheRedisLockIsRegistered_WithoutConnecting()
    {
        Provider().GetRequiredService<ISchedulerLock>().Should().BeOfType<NoSchedulerLock>();

        // 127.0.0.1:1 is closed. The connection is only made on first use, so registering and resolving never fails.
        Provider(("ConnectionStrings:redis", "127.0.0.1:1")).GetRequiredService<ISchedulerLock>().Should().BeOfType<RedisSchedulerLock>();
    }

    internal sealed class FakeLock : ISchedulerLock
    {
        public bool Acquire { get; set; } = true;
        public Exception? Throw { get; set; }
        public int Acquired { get; private set; }
        public int Released { get; private set; }
        public TimeSpan LastTimeToLive { get; private set; }

        public Task<IAsyncDisposable?> TryAcquireAsync(TimeSpan timeToLive, CancellationToken cancellationToken)
        {
            Acquired++;
            LastTimeToLive = timeToLive;
            if (Throw is not null) throw Throw;
            return Task.FromResult<IAsyncDisposable?>(Acquire ? new Handle(this) : null);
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

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CountingSender(TimeSpan delay) : IWhatsappSender
    {
        private int _sent;
        public int Sent => _sent;

        public Task SendMessageAsync(string phoneNumber, string message) => throw new NotSupportedException();

        public async Task SendTemplateAsync(string phoneNumber, TemplateMessage template)
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay); // keeps the first tick busy, so a second tick really overlaps it
            Interlocked.Increment(ref _sent);
        }
    }

    private async Task<string> DatabaseWithOneDueDose(int patients = 1)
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
        CapturingLogger<ReminderScheduler> logger, out ServiceProvider provider)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FixedClock(At0803));
        services.AddSingleton(sender);
        services.AddSingleton(new WhatsappTemplates(Options.Create(new WhatsappOptions())));
        services.AddDbContext<ReminderDbContext>(o => o.UseNpgsql(cs));
        services.AddScoped<DoseEventStore>();
        provider = services.BuildServiceProvider();
        return new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(), new FixedClock(At0803),
            Options.Create(new ReminderSchedulerOptions()), schedulerLock, logger);
    }

    private static async Task<int> DoseRows(string cs)
    {
        await using var db = PostgresFixture.CreateContext(cs);
        return await db.DoseEvents.CountAsync();
    }

    [Fact] // RM-105
    public async Task LockAcquired_TheTickRunsNormally_AndTheLockIsReleased()
    {
        var cs = await DatabaseWithOneDueDose();
        var sender = new CountingSender(TimeSpan.Zero);
        var fakeLock = new SchedulerLockUnitTests.FakeLock();
        var scheduler = CreateScheduler(cs, sender, fakeLock, new CapturingLogger<ReminderScheduler>(), out var provider);
        using var _ = provider;

        var result = await scheduler.RunOnceAsync(CancellationToken.None);

        result.Should().Be(new TickResult(1, 0));
        sender.Sent.Should().Be(1);
        fakeLock.Released.Should().Be(1);
    }

    [Fact] // RM-106
    public async Task LockThrows_FailsOpen_TheTickStillRuns_WithOneWarningAndNothingPrivateLogged()
    {
        var cs = await DatabaseWithOneDueDose();
        var sender = new CountingSender(TimeSpan.Zero);
        var fakeLock = new SchedulerLockUnitTests.FakeLock { Throw = new TimeoutException("redis password=SECRET host=10.0.0.5") };
        var logger = new CapturingLogger<ReminderScheduler>();
        var scheduler = CreateScheduler(cs, sender, fakeLock, logger, out var provider);
        using var _ = provider;

        var result = await scheduler.RunOnceAsync(CancellationToken.None);

        result.Should().Be(new TickResult(1, 0));
        sender.Sent.Should().Be(1);
        logger.Lines.Should().ContainSingle(l => l.Contains("lock unavailable") && l.Contains("TimeoutException"));
        logger.AllText.Should().NotContain("SECRET").And.NotContain("10.0.0.5").And.NotContain("Ammi").And.NotContain("92000000");
    }

    [Fact] // RM-107
    public async Task TwoSchedulersAtTheSameTime_EachDueDoseIsRemindedExactlyOnce()
    {
        var cs = await DatabaseWithOneDueDose(patients: 3);
        var sender = new CountingSender(TimeSpan.FromMilliseconds(300));
        var sharedLock = new InProcessLock(); // stands in for Redis: one holder at a time
        var first = CreateScheduler(cs, sender, sharedLock, new CapturingLogger<ReminderScheduler>(), out var p1);
        var second = CreateScheduler(cs, sender, sharedLock, new CapturingLogger<ReminderScheduler>(), out var p2);
        using var _1 = p1;
        using var _2 = p2;

        var results = await Task.WhenAll(first.RunOnceAsync(CancellationToken.None), second.RunOnceAsync(CancellationToken.None));

        sender.Sent.Should().Be(3);                // 3 patients, one reminder each, not 6
        results.Sum(r => r.Sent).Should().Be(3);
        (await DoseRows(cs)).Should().Be(3);
    }

    /// <summary>Only one holder at a time, never waits: the same contract as the Redis lock.</summary>
    private sealed class InProcessLock : ISchedulerLock
    {
        private int _held;

        public Task<IAsyncDisposable?> TryAcquireAsync(TimeSpan timeToLive, CancellationToken cancellationToken) =>
            Task.FromResult<IAsyncDisposable?>(Interlocked.CompareExchange(ref _held, 1, 0) == 0 ? new Handle(this) : null);

        private sealed class Handle(InProcessLock owner) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                Interlocked.Exchange(ref owner._held, 0);
                return ValueTask.CompletedTask;
            }
        }
    }
}
