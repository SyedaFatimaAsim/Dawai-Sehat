namespace DawaiSehat.Prescription.Data;

/// <summary>Start-up rule for the database setting. Separate from Program.cs so a unit test can call it (the test host cannot pass --migrate).</summary>
public static class DatabaseStartup
{
    public static void EnsureConnectionString(bool hasConnectionString, bool migrateOnly, bool isDevelopment)
    {
        if (!hasConnectionString && (migrateOnly || !isDevelopment))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:prescription-db must be set (always for --migrate and --seed-catalog, and outside Development).");
        }
    }
}
