namespace DawaiSehat.Prescription.Domain;

/// <summary>Numbers that must be the same everywhere: the database column, the generators and the seeder.</summary>
public static class EmbeddingDefaults
{
    /// <summary>Numbers per embedding. Changing it needs a new migration and a re-embed of the whole catalog.</summary>
    public const int Dimensions = 768;

    /// <summary>Gemini task types (a hint that makes the vectors better for the job).</summary>
    public const string TaskTypeKey = "taskType";
    public const string TaskTypeDocument = "RETRIEVAL_DOCUMENT"; // catalog rows
    public const string TaskTypeQuery = "RETRIEVAL_QUERY";       // search questions (used by the RAG task later)
}
