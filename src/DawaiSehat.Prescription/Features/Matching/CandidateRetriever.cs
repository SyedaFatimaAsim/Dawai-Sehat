using DawaiSehat.Prescription.Data;
using DawaiSehat.Prescription.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Pgvector;

namespace DawaiSehat.Prescription.Features.Matching;

/// <summary>
/// The "retrieval" half of RAG: for every read medicine, the union of the closest catalog rows by embedding (vector cosine)
/// and by spelling (pg_trgm). Without a generator, or when embedding fails, spelling search alone is used.
/// All SQL values are parameters. Nothing of the prescription is logged.
/// </summary>
public sealed class CandidateRetriever(
    PrescriptionDbContext db, ILogger<CandidateRetriever> logger, IEmbeddingGenerator<string, Embedding<float>>? generator = null)
{
    public const int PerSearch = 5;
    public const double MinimumSimilarity = 0.2;

    private sealed class Row
    {
        public Guid Id { get; set; }
        public string BrandName { get; set; } = "";
        public string GenericName { get; set; } = "";
        public string Strength { get; set; } = "";
        public string Form { get; set; } = "";
        public double BrandScore { get; set; }
        public double GenericScore { get; set; }

        public MatchCandidate ToCandidate() => new(Id, BrandName, GenericName, Strength, Form, BrandScore, GenericScore);
    }

    /// <summary>
    /// One candidate list per query, in the same order. All queries are embedded in ONE call. When embeddingToken is
    /// cancelled (matching ran out of time) the search continues by spelling only.
    /// </summary>
    public async Task<List<List<MatchCandidate>>> RetrieveAsync(
        IReadOnlyList<MatchQuery> queries, CancellationToken ct, CancellationToken embeddingToken = default)
    {
        var embedded = await EmbedAsync(queries, embeddingToken);
        var result = new List<List<MatchCandidate>>(queries.Count);
        for (var i = 0; i < queries.Count; i++)
        {
            var rows = await SearchBySpellingAsync(queries[i], ct);
            if (embedded is { } e) rows.AddRange(await SearchByVectorAsync(queries[i], e.Vectors[i], e.ModelId, ct));
            result.Add(rows.DistinctBy(r => r.Id).Select(r => r.ToCandidate()).ToList());
        }
        return result;
    }

    private async Task<(Vector[] Vectors, string ModelId)?> EmbedAsync(IReadOnlyList<MatchQuery> queries, CancellationToken ct)
    {
        if (generator is null || queries.Count == 0) return null;
        try
        {
            var modelId = generator.GetService<EmbeddingGeneratorMetadata>()?.DefaultModelId;
            if (modelId is null) return null;
            var options = new EmbeddingGenerationOptions
            {
                AdditionalProperties = new() { [EmbeddingDefaults.TaskTypeKey] = EmbeddingDefaults.TaskTypeQuery },
            };
            var embeddings = await generator.GenerateAsync(queries.Select(q => q.Text).ToList(), options, ct).WaitAsync(ct);
            if (embeddings.Count != queries.Count || embeddings.Any(e => e.Vector.Length != EmbeddingDefaults.Dimensions))
            {
                logger.LogWarning("Query embeddings have an unexpected shape: searching by spelling only");
                return null;
            }
            return (embeddings.Select(e => new Vector(e.Vector.ToArray())).ToArray(), modelId);
        }
        catch (Exception ex)
        {
            // Type only: the message could hold the texts that were sent.
            logger.LogWarning("Query embedding failed ({ErrorType}): searching by spelling only", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Every strength the catalog lists for this medicine: the same brand and generic, or, when the read name is the
    /// generic name (byGeneric), every brand of that generic. Asked from the table, not from the top candidates, which
    /// may not show all of them.
    /// </summary>
    public Task<List<string>> StrengthsOfAsync(MatchCandidate medicine, bool byGeneric, CancellationToken ct) =>
        db.Database.SqlQuery<string>($"""
            SELECT DISTINCT lower(replace(strength, ' ', '')) AS "Value"
            FROM medicine_catalog
            WHERE generic_name = {medicine.GenericName} AND (brand_name = {medicine.BrandName} OR {byGeneric})
            """).ToListAsync(ct);

    private Task<List<Row>> SearchBySpellingAsync(MatchQuery query, CancellationToken ct) =>
        db.Database.SqlQuery<Row>($"""
            SELECT id AS "Id", brand_name AS "BrandName", generic_name AS "GenericName", strength AS "Strength", form AS "Form",
                   similarity(lower(brand_name), {query.Name})::float8 AS "BrandScore",
                   similarity(lower(generic_name), {query.Name})::float8 AS "GenericScore"
            FROM medicine_catalog
            WHERE greatest(similarity(search_text, {query.Text}), similarity(lower(brand_name), {query.Name}), similarity(lower(generic_name), {query.Name})) >= {MinimumSimilarity}
            ORDER BY greatest(similarity(search_text, {query.Text}), similarity(lower(brand_name), {query.Name}), similarity(lower(generic_name), {query.Name})) DESC,
                     similarity(search_text, {query.Text}) DESC, search_text
            LIMIT {PerSearch}
            """).ToListAsync(ct);

    // Only rows embedded by the SAME model: distances between vectors of different models mean nothing.
    private Task<List<Row>> SearchByVectorAsync(MatchQuery query, Vector vector, string modelId, CancellationToken ct) =>
        db.Database.SqlQuery<Row>($"""
            SELECT id AS "Id", brand_name AS "BrandName", generic_name AS "GenericName", strength AS "Strength", form AS "Form",
                   similarity(lower(brand_name), {query.Name})::float8 AS "BrandScore",
                   similarity(lower(generic_name), {query.Name})::float8 AS "GenericScore"
            FROM medicine_catalog
            WHERE embedding IS NOT NULL AND embedding_model = {modelId}
            ORDER BY embedding <=> {vector}, search_text
            LIMIT {PerSearch}
            """).ToListAsync(ct);
}
