using DawaiSehat.Reminder.Features.SendReminders;
using DawaiSehat.Reminder.Tests.Integration;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace DawaiSehat.Reminder.Tests.SendReminders;

// Test plan: RM-108 to RM-111. A real Redis in Docker (Docker must be running). Every test uses its own key space by
// deleting the lock key first, because the key is a fixed text.
[Collection("redis")]
[Trait("Category", "Integration")]
public class RedisSchedulerLockTests(RedisFixture redis) : IAsyncLifetime
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    public async Task InitializeAsync() => await redis.Connection.GetDatabase().KeyDeleteAsync(RedisSchedulerLock.Key);

    public Task DisposeAsync() => Task.CompletedTask;

    private RedisSchedulerLock NewLock() => new(() => redis.Connection.GetDatabase(), NullLogger<RedisSchedulerLock>.Instance);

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
        var staleHandle = await NewLock().TryAcquireAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None);
        await WaitUntilFreeAsync();
        var currentHandle = await NewLock().TryAcquireAsync(Long, CancellationToken.None);
        currentHandle.Should().NotBeNull();

        await staleHandle!.DisposeAsync();

        (await redis.Connection.GetDatabase().KeyExistsAsync(RedisSchedulerLock.Key)).Should().BeTrue("the new owner still holds the lock");
        (await NewLock().TryAcquireAsync(Long, CancellationToken.None)).Should().BeNull();
        await currentHandle!.DisposeAsync();
        (await redis.Connection.GetDatabase().KeyExistsAsync(RedisSchedulerLock.Key)).Should().BeFalse();
    }

    [Fact] // RM-110
    public async Task TheLock_ExpiresAfterItsTimeToLive_WhenTheOwnerNeverReleases()
    {
        var held = await NewLock().TryAcquireAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None);
        held.Should().NotBeNull();

        await WaitUntilFreeAsync();

        var afterExpiry = await NewLock().TryAcquireAsync(Long, CancellationToken.None);
        afterExpiry.Should().NotBeNull();
        await afterExpiry!.DisposeAsync();
    }

    [Fact] // RM-111
    public async Task TheKey_IsAFixedTextWithoutPatientData_AndTheOptionsHaveShortTimeouts()
    {
        RedisSchedulerLock.Key.Should().Be("dawaisehat:reminder:scheduler-lock");

        var options = RedisSchedulerLock.CreateOptions("localhost:6379,password=x");

        options.AbortOnConnectFail.Should().BeFalse();
        options.AsyncTimeout.Should().Be(2000);
        options.SyncTimeout.Should().Be(2000);
        options.ConnectTimeout.Should().Be(2000);
        await Task.CompletedTask;
    }

    private async Task WaitUntilFreeAsync()
    {
        var db = redis.Connection.GetDatabase();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (await db.KeyExistsAsync(RedisSchedulerLock.Key) && DateTime.UtcNow < deadline) await Task.Delay(50);
    }
}
