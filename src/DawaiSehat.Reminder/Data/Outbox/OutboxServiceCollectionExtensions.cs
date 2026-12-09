namespace DawaiSehat.Reminder.Data.Outbox;

public static class OutboxServiceCollectionExtensions
{
    /// <summary>
    /// Starts the outbox publisher only when "ConnectionStrings:kafka" is set. Without it the app still runs
    /// (events pile up in the outbox table and are sent once Kafka is configured), like WhatsApp:UseFake.
    /// Returns true when the publisher was added.
    /// </summary>
    public static bool AddOutboxPublisher(this IServiceCollection services, IConfiguration configuration)
    {
        var bootstrapServers = configuration.GetConnectionString("kafka");
        if (string.IsNullOrWhiteSpace(bootstrapServers)) return false;

        services.AddSingleton<IEventProducer>(_ => new KafkaEventProducer(bootstrapServers));
        services.AddHostedService<OutboxPublisher>();
        return true;
    }
}
