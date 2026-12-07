namespace DawaiSehat.Reminder.Features.SyncSchedules;

public static class ScheduleSyncServiceCollectionExtensions
{
    /// <summary>
    /// Adds the handler always, and starts the Kafka reader only when "ConnectionStrings:kafka" is set. Without it
    /// the app still runs (like WhatsApp:UseFake), it just does not receive schedule changes.
    /// Returns true when the reader was added.
    /// </summary>
    public static bool AddScheduleSync(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<ScheduleEventHandler>();

        var bootstrapServers = configuration.GetConnectionString("kafka");
        if (string.IsNullOrWhiteSpace(bootstrapServers)) return false;

        services.AddSingleton<IEventConsumer>(provider =>
            new KafkaEventConsumer(bootstrapServers, provider.GetRequiredService<ILogger<KafkaEventConsumer>>()));
        services.AddHostedService<ScheduleSyncService>();
        return true;
    }
}
