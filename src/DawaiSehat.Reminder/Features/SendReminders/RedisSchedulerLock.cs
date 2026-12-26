using StackExchange.Redis;

namespace DawaiSehat.Reminder.Features.SendReminders;

/// <summary>
/// Scheduler lock in Redis (ADR 003).
/// Acquire: <c>SET key token NX PX ttl</c> (only sets the key when it does not exist, and it expires by itself).
/// Release: a small Lua script deletes the key only if it still holds OUR token. Without the check, an instance whose
/// lock had already expired could delete the lock of the instance that took over.
/// The key is a fixed text and holds no patient data. Errors are never swallowed here when acquiring: the scheduler
/// decides (fail-open). A failing release is only logged, because the lock expires by itself.
/// </summary>
public sealed class RedisSchedulerLock(Func<IDatabase> getDatabase, ILogger<RedisSchedulerLock> logger) : ISchedulerLock
{
    public const string Key = "dawaisehat:reminder:scheduler-lock";

    private const string ReleaseScript =
        "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end";

    public async Task<IAsyncDisposable?> TryAcquireAsync(TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = getDatabase();
        var token = Guid.NewGuid().ToString("N"); // random per tick, so only this tick can release its own lock

        var acquired = await database.StringSetAsync(Key, token, timeToLive, When.NotExists);
        return acquired ? new Handle(database, token, logger) : null;
    }

    private sealed class Handle(IDatabase database, string token, ILogger logger) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await database.ScriptEvaluateAsync(ReleaseScript, [(RedisKey)Key], [(RedisValue)token]);
            }
            catch (Exception ex)
            {
                // Not fatal: the lock expires after its time to live.
                logger.LogWarning("Releasing the scheduler lock failed: {ErrorType}", ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Builds the connection options: a short command timeout (2 s) so a slow Redis cannot hold a tick for long,
    /// and AbortOnConnectFail = false so the app still starts when Redis is down (the scheduler then fails open).
    /// </summary>
    public static ConfigurationOptions CreateOptions(string connectionString)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 2000;
        options.SyncTimeout = 2000;
        options.AsyncTimeout = 2000;
        options.ConnectRetry = 1;
        return options;
    }
}
