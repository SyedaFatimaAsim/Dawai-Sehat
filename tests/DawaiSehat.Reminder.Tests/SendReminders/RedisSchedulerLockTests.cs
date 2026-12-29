using DawaiSehat.Reminder.Features.SendReminders;
using DawaiSehat.Reminder.Tests.Integration;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace DawaiSehat.Reminder.Tests.SendReminders;

// Test plan: RM-108 to RM-111. A real Redis in Docker (Docker must be running). Time to live values are generous (1 s and more) and the
// tests wait by polling the key (up to 10 s), never by a fixed sleep, so a slow machine does not make them fail.
[Collection("redis")]
[Trait("Category", "Integration")]
public class RedisSchedulerLockTests(RedisFixture redis) : IAsyncLifetime
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    private static readonly string Key = RedisSchedulerLock.KeyFor("test");
    private RedisConnection _connection = null!;

    public async Task InitializeAsync()
    {
        _connection = new RedisConnection(RedisSchedulerLock.CreateOptions(redis.ConnectionString));
        await redis.Connection.GetDatabase().KeyDeleteAsync(Key);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private RedisSchedulerLock NewLock() => new(_connection, Key, NullLogger<RedisSchedulerLock>.Instance);

    private Task<bool> KeyExists() => redis.Connection.GetDatabase().KeyExistsAsync(Key);

    [Fact] // RM-108
    public async Task SecondAcquire_FailsWhileHeld_AndWorksAfterRelease()
    {
        var first = await NewLock().TryAcquireAsync(Long, CancellationToken.None);
        first.Should().NotBeNull();

        var whileHeld = await NewLock().TryAcquireAsync(Long, CancellationToken.None);
        whileHeld.Should().BeNull();

        await first!.DisposeAsync();
        var afterRelease = await NewLock().TryAcquireAsync(Long, CancellationToken.None);
        afterRelease.Should().NotBeNull();
        await afterRelease!.DisposeAsync();
    }

    [Fact] // RM-109
    public async Task ReleaseByANonOwner_DeletesNothing()
    {
        // The first holder's lock expires, a second holder takes over, then the first one "releases" late.
        var staleHandle = await NewLock().TryAcquireAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        await WaitUntilFreeAsync();
        var currentHandle = await NewLock().TryAcquireAsync(Long, CancellationToken.None);
        currentHandle.Should().NotBeNull();

        await staleHandle!.DisposeAsync();

        (await KeyExists()).Should().BeTrue("the new owner still holds the lock");
        (await NewLock().TryAcquireAsync(Long, CancellationToken.None)).Should().BeNull();
        await currentHandle!.DisposeAsync();
        (await KeyExists()).Should().BeFalse();
    }

    [Fact] // RM-110
    public async Task TheLock_ExpiresAfterItsTimeToLive_WhenTheOwnerNeverReleases()
    {
        var held = await NewLock().TryAcquireAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        held.Should().NotBeNull();
        (await KeyExists()).Should().BeTrue();

        await WaitUntilFreeAsync();

        var afterExpiry = await NewLock().TryAcquireAsync(Long, CancellationToken.None);
        afterExpiry.Should().NotBeNull();
        await afterExpiry!.DisposeAsync();
    }

    [Fact] // RM-111
    public void TheKey_HasTheEnvironmentName_NoPatientData_AndTheOptionsHaveShortTimeouts()
    {
        RedisSchedulerLock.KeyFor("Production").Should().Be("dawaisehat:production:reminder:scheduler-lock");
        RedisSchedulerLock.KeyFor("Development").Should().NotBe(RedisSchedulerLock.KeyFor("Production"));

        var options = RedisSchedulerLock.CreateOptions("localhost:6379,password=x");

        options.AbortOnConnectFail.Should().BeFalse();
        options.AsyncTimeout.Should().Be(2000);
        options.SyncTimeout.Should().Be(2000);
        options.ConnectTimeout.Should().Be(2000);
    }

    [Fact] // RM-111
    public void AMalformedConnectionString_IsRefusedWhenTheOptionsAreBuilt()
    {
        var act = () => RedisSchedulerLock.CreateOptions("localhost:6379,notAnOption=1");

        act.Should().Throw<ArgumentException>();
    }

    private async Task WaitUntilFreeAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await KeyExists() && DateTime.UtcNow < deadline) await Task.Delay(50);
    }
}
