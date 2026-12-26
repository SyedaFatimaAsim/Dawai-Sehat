using StackExchange.Redis;

namespace DawaiSehat.Reminder.Features.SendReminders;

public static class ReminderSchedulerServiceCollectionExtensions
{
    /// <summary>
    /// Adds the scheduler only when a database is configured (it has nothing to do without one, and it would only log errors).
    /// Returns true when it was added.
    /// </summary>
    public static bool AddReminderScheduler(this IServiceCollection services, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("reminder-db"))) return false;

        services.AddOptions<ReminderSchedulerOptions>()
            .Bind(configuration.GetSection("Reminder"))
            .Validate(o => o.TickSeconds is >= 1 and <= 3600, "Reminder:TickSeconds must be between 1 and 3600.")
            .Validate(o => o.SecondReminderAfterMinutes >= 1, "Reminder:SecondReminderAfterMinutes must be at least 1.")
            .Validate(o => o.MissedAfterSecondMinutes >= 1, "Reminder:MissedAfterSecondMinutes must be at least 1.")
            .Validate(o => o.LockSeconds >= 10, "Reminder:LockSeconds must be at least 10.")
            .ValidateOnStart();
        AddSchedulerLock(services, configuration);
        services.AddScoped<DoseEventStore>();
        services.AddHostedService<ReminderScheduler>();
        return true;
    }

    /// <summary>
    /// Registers the scheduler lock: Redis when "ConnectionStrings:redis" is set, otherwise no lock (single-instance mode).
    /// The connection is made on first use and the app starts even when Redis is down. Returns true when Redis is used.
    /// </summary>
    public static bool AddSchedulerLock(IServiceCollection services, IConfiguration configuration)
    {
        var redis = configuration.GetConnectionString("redis");
        if (string.IsNullOrWhiteSpace(redis))
        {
            services.AddSingleton<ISchedulerLock, NoSchedulerLock>();
            return false;
        }

        var multiplexer = new Lazy<IConnectionMultiplexer>(() => ConnectionMultiplexer.Connect(RedisSchedulerLock.CreateOptions(redis)));
        services.AddSingleton<ISchedulerLock>(sp =>
            new RedisSchedulerLock(() => multiplexer.Value.GetDatabase(), sp.GetRequiredService<ILogger<RedisSchedulerLock>>()));
        return true;
    }
}
