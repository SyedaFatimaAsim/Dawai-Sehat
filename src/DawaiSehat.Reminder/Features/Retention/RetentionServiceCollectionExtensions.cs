using Microsoft.Extensions.Options;

namespace DawaiSehat.Reminder.Features.Retention;

public static class RetentionServiceCollectionExtensions
{
    /// <summary>
    /// Checks the Retention settings at start (always, so a mistake is found everywhere). The cleanup job itself starts only when
    /// "ConnectionStrings:reminder-db" is set (it has nothing to do without a database) and "Retention:Enabled" is not false.
    /// Returns true when the job was added.
    /// </summary>
    public static bool AddRetention(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RetentionOptions>().Bind(configuration.GetSection("Retention")).ValidateOnStart();
        services.AddSingleton<IValidateOptions<RetentionOptions>, RetentionOptionsValidator>();

        var enabled = configuration.GetValue("Retention:Enabled", true);
        if (!enabled || string.IsNullOrWhiteSpace(configuration.GetConnectionString("reminder-db"))) return false;

        services.AddHostedService<RetentionService>();
        return true;
    }
}
