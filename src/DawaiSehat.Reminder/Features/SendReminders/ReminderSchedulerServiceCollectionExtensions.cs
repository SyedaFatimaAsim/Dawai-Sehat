using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DawaiSehat.Reminder.Features.SendReminders;

public static class ReminderSchedulerServiceCollectionExtensions
{
    /// <summary>
    /// Adds the scheduler only when a database is configured (it has nothing to do without one, and it would only log errors).
    /// Returns true when it was added. If no scheduler lock was registered (see <see cref="AddSchedulerLock"/>), "no lock" is used.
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
        services.TryAddSingleton<ISchedulerLock, NoSchedulerLock>();
        services.AddScoped<DoseEventStore>();
        services.AddHostedService<ReminderScheduler>();
        return true;
    }

    /// <summary>
    /// Registers the Redis scheduler lock when "ConnectionStrings:redis" is set and returns true. Without it nothing is registered
    /// and false is returned (single-instance mode: the caller logs a warning). The connection string is parsed HERE, so a malformed
    /// one stops the app at start. The connection itself is made on first use, and the app starts even when Redis is down.
    /// The key contains the host environment name.
    /// </summary>
    public static bool AddSchedulerLock(this IServiceCollection services, IConfiguration configuration)
    {
        var redis = configuration.GetConnectionString("redis");
        if (string.IsNullOrWhiteSpace(redis)) return false;

        var options = RedisSchedulerLock.CreateOptions(redis);
        services.AddSingleton(_ => new RedisConnection(options)); // a factory, so the container disposes it
        services.AddSingleton<ISchedulerLock>(sp => new RedisSchedulerLock(
            sp.GetRequiredService<RedisConnection>(),
            RedisSchedulerLock.KeyFor(sp.GetService<IHostEnvironment>()?.EnvironmentName ?? "unknown"),
            sp.GetRequiredService<ILogger<RedisSchedulerLock>>()));
        return true;
    }
}
