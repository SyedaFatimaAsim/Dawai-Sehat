namespace DawaiSehat.Reminder.Features.SendReminders;

/// <summary>
/// A lock that lets only ONE Reminder instance run a scheduler tick at a time.
/// </summary>
public interface ISchedulerLock
{
    /// <summary>
    /// Tries to take the lock for at most <paramref name="timeToLive"/> (it expires by itself if the instance dies).
    /// Returns null when another instance holds it. Otherwise returns a handle: dispose it to release the lock.
    /// Throws when the lock service cannot be reached; the scheduler then runs the tick anyway (fail-open, ADR 003).
    /// </summary>
    Task<IAsyncDisposable?> TryAcquireAsync(TimeSpan timeToLive, CancellationToken cancellationToken);
}

/// <summary>
/// Used when no Redis is configured (single-instance mode): the lock is always "taken" and does nothing.
/// </summary>
public sealed class NoSchedulerLock : ISchedulerLock
{
    public Task<IAsyncDisposable?> TryAcquireAsync(TimeSpan timeToLive, CancellationToken cancellationToken) =>
        Task.FromResult<IAsyncDisposable?>(NoHandle.Instance);

    private sealed class NoHandle : IAsyncDisposable
    {
        public static readonly NoHandle Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
