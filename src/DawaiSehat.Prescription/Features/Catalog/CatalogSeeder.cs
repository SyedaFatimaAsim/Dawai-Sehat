using DawaiSehat.Prescription.Data;
using DawaiSehat.Prescription.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Pgvector;

namespace DawaiSehat.Prescription.Features.Catalog;

public sealed record SeedResult(int Rows, int Embedded, bool EmbeddingsSkipped);

/// <summary>
/// Fills medicine_catalog from the CSV rows. Safe to run again: a row is found by its unique key (brand, generic, strength, form),
/// so a second run gives the same row count.
/// A row is embedded when it has no embedding yet, or when its embedding_model differs from the current generator
/// (vectors of different models cannot be compared). When a row's search text changes, embedding and model are cleared.
/// Run ONE seeder at a time: two at once would both embed the same rows (no lock, a one-shot deployment command).
/// </summary>
public sealed class CatalogSeeder(PrescriptionDbContext db, ILogger<CatalogSeeder> logger, IEmbeddingGenerator<string, Embedding<float>>? generator = null)
{
    private const int BatchSize = 50;
    private const int ExpectedDimensions = EmbeddingDefaults.Dimensions;

    public async Task<SeedResult> SeedAsync(IReadOnlyList<CatalogRow> rows, CancellationToken ct = default)
    {
        foreach (var row in rows) await UpsertAsync(row, ct);
        logger.LogInformation("Catalog rows saved: {Count}", rows.Count);

        if (generator is null)
        {
            logger.LogWarning("Catalog embeddings skipped (no Gemini key). Trigram search still works.");
            return new SeedResult(rows.Count, 0, EmbeddingsSkipped: true);
        }

        var embedded = await FillMissingEmbeddingsAsync(generator, ct);
        logger.LogInformation("Catalog embeddings written: {Count}", embedded);
        return new SeedResult(rows.Count, embedded, EmbeddingsSkipped: false);
    }

    // The old embedding is kept only when search_text is unchanged (in SET, the table name means the OLD row).
    private Task<int> UpsertAsync(CatalogRow row, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO medicine_catalog (id, brand_name, generic_name, strength, form, search_text)
            VALUES ({Guid.NewGuid()}, {row.BrandName}, {row.GenericName}, {row.Strength}, {row.Form}, {row.SearchText})
            ON CONFLICT (brand_name, generic_name, strength, form) DO UPDATE SET
                search_text = EXCLUDED.search_text,
                embedding = CASE WHEN medicine_catalog.search_text = EXCLUDED.search_text THEN medicine_catalog.embedding ELSE NULL END,
                embedding_model = CASE WHEN medicine_catalog.search_text = EXCLUDED.search_text THEN medicine_catalog.embedding_model ELSE NULL END
            """, ct);

    private async Task<int> FillMissingEmbeddingsAsync(IEmbeddingGenerator<string, Embedding<float>> embedder, CancellationToken ct)
    {
        var modelId = embedder.GetService<EmbeddingGeneratorMetadata>()?.DefaultModelId
            ?? throw new InvalidOperationException("The embedding generator does not tell its model id.");
        var options = new EmbeddingGenerationOptions
        {
            AdditionalProperties = new() { [EmbeddingDefaults.TaskTypeKey] = EmbeddingDefaults.TaskTypeDocument },
        };

        db.ChangeTracker.Clear(); // the raw SQL above changed rows behind EF's back: forget old copies
        var pending = await db.MedicineCatalog
            .Where(x => x.Embedding == null || x.EmbeddingModel == null || x.EmbeddingModel != modelId)
            .OrderBy(x => x.SearchText).ToListAsync(ct);

        var written = 0;
        foreach (var batch in pending.Chunk(BatchSize))
        {
            var embeddings = await embedder.GenerateAsync(batch.Select(x => x.SearchText).ToList(), options, ct);
            if (embeddings.Count != batch.Length) throw new InvalidOperationException("The embedding generator returned a wrong number of vectors.");

            for (var i = 0; i < batch.Length; i++)
            {
                var values = embeddings[i].Vector.ToArray();
                if (values.Length != ExpectedDimensions) throw new InvalidOperationException($"Expected {ExpectedDimensions} numbers per embedding.");
                batch[i].Embedding = new Vector(values);
                batch[i].EmbeddingModel = modelId;
            }
            await db.SaveChangesAsync(ct);
            written += batch.Length;
        }
        return written;
    }
}
