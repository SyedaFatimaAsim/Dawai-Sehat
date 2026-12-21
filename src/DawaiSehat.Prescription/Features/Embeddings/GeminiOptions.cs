namespace DawaiSehat.Prescription.Features.Embeddings;

/// <summary>Settings section "Gemini". ApiKey is a secret (user-secrets locally, environment variable Gemini__ApiKey in production).</summary>
public sealed class GeminiOptions
{
    public string ApiKey { get; set; } = "";
    public string EmbeddingModel { get; set; } = "gemini-embedding-001";
    /// <summary>The model that reads prescription photos (Gemini:VisionModel).</summary>
    public string VisionModel { get; set; } = "gemini-2.5-flash";
    /// <summary>The model that picks the catalog match (Gemini:MatchModel). Empty = VisionModel.</summary>
    public string MatchModel { get; set; } = "";
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/";
}
