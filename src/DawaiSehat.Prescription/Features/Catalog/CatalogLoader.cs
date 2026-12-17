using System.Reflection;
using DawaiSehat.Prescription.Domain;

namespace DawaiSehat.Prescription.Features.Catalog;

/// <summary>Reads the catalog CSV that is built into the DLL (Data/Catalog/medicines.csv), so it is also inside the Docker image.</summary>
public static class CatalogLoader
{
    private const string ResourceName = "medicines.csv";

    public static IReadOnlyList<CatalogRow> LoadEmbedded()
    {
        using var stream = typeof(CatalogLoader).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} not found.");
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        return CatalogCsv.Parse(reader.ReadToEnd());
    }
}
