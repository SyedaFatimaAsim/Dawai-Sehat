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
            .ValidateOnStart();
        services.AddScoped<DoseEventStore>();
        services.AddHostedService<ReminderScheduler>();
        return true;
    }
}
