using Pgvector;

namespace DawaiSehat.Prescription.Domain;

/// <summary>One known medicine (brand, generic name, strength, form). The RAG step searches this table.</summary>
public class MedicineCatalogItem
{
    public Guid Id { get; set; }
    public string BrandName { get; set; } = "";
    public string GenericName { get; set; } = "";
    public string Strength { get; set; } = "";
    public string Form { get; set; } = "";
    /// <summary>Brand + generic + strength in one lower-case text; the trigram index searches this.</summary>
    public string SearchText { get; set; } = "";
    /// <summary>Gemini embedding (768 numbers). Null until the embedding job has filled it.</summary>
    public Vector? Embedding { get; set; }
    /// <summary>Which model made the embedding (for example gemini-embedding-001). Vectors of different models cannot be compared, so the seed re-embeds a row when this differs from the current generator.</summary>
    public string? EmbeddingModel { get; set; }
}
