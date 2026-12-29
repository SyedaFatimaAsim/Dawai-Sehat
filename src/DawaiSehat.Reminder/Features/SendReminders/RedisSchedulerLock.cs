using StackExchange.Redis;

namespace DawaiSehat.Reminder.Features.SendReminders;

/// <summary>
/// Scheduler lock in Redis (ADR 003).
/// Acquire: <c>SET key token NX PX ttl</c> (only sets the key when it does not exist, and it expires by itself).
/// Release: a small Lua script deletes the key only if it still holds OUR token. Without the check, an instance whose
/// lock had already expired could delete the lock of the instance that took over.
/// The key is a fixed text with the environment name and holds no patient data. Errors are never swallowed when acquiring: the
/// scheduler decides (fail-open). A failing release is only logged at Debug (the scheduler already warns about Redis problems once).
/// </summary>
public sealed class RedisSchedulerLock(RedisConnection connection, string key, ILogger<RedisSchedulerLock> logger) : ISchedulerLock
{
    /// <summary>The key for an environment, for example "dawaisehat:production:reminder:scheduler-lock". Different environments sharing one Redis never block each other.</summary>
    public static string KeyFor(string environmentName) => $"dawaisehat:{environmentName.ToLowerInvariant()}:reminder:scheduler-lock";

    private const string ReleaseScript =
        "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end";

    public async Task<IAsyncDisposable?> TryAcquireAsync(TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = await connection.GetDatabaseAsync();
        var token = Guid.NewGuid().ToString("N"); // random per tick, so only this tick can release its own lock

        var acquired = await database.StringSetAsync(key, token, timeToLive, When.NotExists);
        return acquired ? new Handle(database, key, token, logger) : null;
    }

    private sealed class Handle(IDatabase database, string key, string token, ILogger logger) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await database.ScriptEvaluateAsync(ReleaseScript, [(RedisKey)key], [(RedisValue)token]);
            }
            catch (Exception ex)
            {
                // Not fatal: the lock expires after its time to live.
                logger.LogDebug("Releasing the scheduler lock failed: {ErrorType}", ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Builds the connection options. A malformed connection string throws here, at start (registration), not at every tick.
    /// Short timeouts (2 s by default) so a slow Redis cannot hold a tick for long; AbortOnConnectFail = false so the app
    /// still starts when Redis is down (the scheduler then fails open).
    /// </summary>
    public static ConfigurationOptions CreateOptions(string connectionString, int timeoutMilliseconds = 2000)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = timeoutMilliseconds;
        options.SyncTimeout = timeoutMilliseconds;
        options.AsyncTimeout = timeoutMilliseconds;
        options.ConnectRetry = 1;
        return options;
    }
}

/// <summary>
/// One shared Redis connection, made on first use (never at start, never on a thread that holds anything) and kept. A failed
/// connect is NOT remembered: the next tick tries again. The container disposes it when the host stops.
/// </summary>
public sealed class RedisConnection(ConfigurationOptions options) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnectionMultiplexer? _multiplexer;

    public async Task<IDatabase> GetDatabaseAsync()
    {
        if (_multiplexer is null)
        {
            await _gate.WaitAsync();
            try
            {
                _multiplexer ??= await ConnectionMultiplexer.ConnectAsync(options);
            }
            finally
            {
                _gate.Release();
            }
        }
        return _multiplexer.GetDatabase();
    }

    public async ValueTask DisposeAsync()
    {
        if (_multiplexer is not null) await _multiplexer.DisposeAsync();
        _gate.Dispose();
    }
}
