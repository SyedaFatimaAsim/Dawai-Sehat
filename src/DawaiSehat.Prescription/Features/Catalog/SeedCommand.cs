using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Embeddings;
using Npgsql;

namespace DawaiSehat.Prescription.Features.Catalog;

/// <summary>The `--seed-catalog` command. Returns the exit code: 0 = done, 1 = failed with a short message (no stack trace, no key).</summary>
public static class SeedCommand
{
    public const string BothFlagsMessage = "Use either --migrate or --seed-catalog, not both. Run --migrate first, then --seed-catalog.";

    public static async Task<int> RunAsync(CatalogSeeder seeder, TextWriter error, ILogger logger, CancellationToken ct = default)
    {
        try
        {
            var result = await seeder.SeedAsync(CatalogLoader.LoadEmbedded(), ct);
            logger.LogInformation("Seed finished: {Rows} rows, {Embedded} embeddings written", result.Rows, result.Embedded);
            return 0;
        }
        catch (Exception ex)
        {
            logger.LogError("Catalog seed failed: {ErrorType}", ex.GetType().Name);
            error.WriteLine("Seeding the catalog failed: " + FriendlyReason(ex));
            return 1;
        }
    }

    // Only messages that are safe to print: our own exceptions (line numbers, HTTP status) and a hint for a missing table.
    private static string FriendlyReason(Exception ex) => ex switch
    {
        CatalogCsvException or GeminiEmbeddingException => ex.Message,
        PostgresException { SqlState: "42P01" } => "the table medicine_catalog does not exist. Run --migrate first.",
        _ => $"{ex.GetType().Name}. See the log; check the connection string and that --migrate has run.",
    };
}
