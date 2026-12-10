namespace DawaiSehat.Care.Features.Alerts;

public static class AlertServiceCollectionExtensions
{
    /// <summary>
    /// Adds the alert handler and sender always. Two background jobs are optional:
    /// - the Kafka reader starts only when "ConnectionStrings:kafka" is set (without it the app still runs, like
    ///   WhatsApp:UseFake, it just does not receive missed-dose and unwell events);
    /// - the WhatsApp retry job starts only when "ConnectionStrings:care-db" is set (it has nothing to do without a database).
    /// Returns true when the Kafka reader was added.
    /// </summary>
    public static bool AddAlerts(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<AlertWhatsappSender>();
        services.AddScoped<AlertEventHandler>();

        if (!string.IsNullOrWhiteSpace(configuration.GetConnectionString("care-db")))
        {
            services.AddOptions<AlertOptions>()
                .Bind(configuration.GetSection("Alerts"))
                .Validate(o => o.RetrySeconds is >= 1 and <= 3600, "Alerts:RetrySeconds must be between 1 and 3600.")
                .ValidateOnStart();
            services.AddHostedService<AlertRetryService>();
        }

        var bootstrapServers = configuration.GetConnectionString("kafka");
        if (string.IsNullOrWhiteSpace(bootstrapServers)) return false;

        services.AddSingleton<IEventConsumer>(provider =>
            new KafkaEventConsumer(bootstrapServers, provider.GetRequiredService<ILogger<KafkaEventConsumer>>()));
        services.AddHostedService<AlertConsumerService>();
        return true;
    }
}
