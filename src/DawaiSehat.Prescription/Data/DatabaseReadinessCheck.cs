using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DawaiSehat.Prescription.Data;

/// <summary>Readiness check: can Prescription open a connection to prescription_db? The result never carries error text.</summary>
public sealed class DatabaseReadinessCheck(IServiceProvider services) : IHealthCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            // Resolved here, not in the constructor: with no connection string the context cannot be built, and that must read as Unhealthy (503), not crash (500).
            var db = services.GetRequiredService<PrescriptionDbContext>();
            return await db.Database.CanConnectAsync(timeout.Token)
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("Database not reachable.");
        }
        catch (Exception)
        {
            return HealthCheckResult.Unhealthy("Database not reachable.");
        }
    }
}
