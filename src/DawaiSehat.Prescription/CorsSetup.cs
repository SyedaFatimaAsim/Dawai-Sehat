using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Prescription;

/// <summary>
/// CORS lets the dashboard (another origin, for example http://localhost:5173) call this API from the browser.
/// Setting: Cors:AllowedOrigins (a list). Empty or missing = no origin is allowed and no CORS middleware runs.
/// </summary>
public static class CorsSetup
{
    public const string PolicyName = "dashboard";
    private const string SettingName = "Cors:AllowedOrigins";

    /// <summary>The configured origins, without empty entries. Throws for "*": the dashboard must be named, never "anyone".</summary>
    public static string[] AllowedOrigins(IConfiguration configuration)
    {
        var origins = (configuration.GetSection(SettingName).Get<string[]>() ?? [])
            .Where(origin => !string.IsNullOrWhiteSpace(origin))
            .Select(origin => origin.Trim())
            .ToArray();
        if (origins.Contains("*"))
            throw new InvalidOperationException($"{SettingName} must list the dashboard address, not \"*\".");
        return origins;
    }

    /// <summary>Registers the named policy. The origins are read when the policy is first used, so tests can set them late.</summary>
    public static void AddDashboardCors(this IServiceCollection services)
    {
        services.AddCors();
        services.AddOptions<CorsOptions>().Configure<IConfiguration>((options, configuration) =>
            options.AddPolicy(PolicyName, policy => policy
                .WithOrigins(AllowedOrigins(configuration))
                .WithHeaders("Authorization", "Content-Type")
                .WithMethods("GET", "POST", "PUT", "DELETE")
                .DisallowCredentials()));
    }
}
