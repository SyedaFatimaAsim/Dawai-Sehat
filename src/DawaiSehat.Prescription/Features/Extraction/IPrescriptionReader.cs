using DawaiSehat.Prescription.Domain;

namespace DawaiSehat.Prescription.Features.Extraction;

/// <summary>Reads a prescription photo and returns the medicine lines. Implementations: Fake (tests, local) and Gemini.</summary>
public interface IPrescriptionReader
{
    /// <summary>The model name stored in extraction_runs.model.</summary>
    string ModelName { get; }

    Task<ReaderResult> ReadAsync(byte[] image, string contentType, CancellationToken cancellationToken);
}

/// <summary>
/// The reader failed. ErrorType is a short fixed word (for example "ReaderTimeout") that is safe to store and log.
/// The message never has the API key and never has any prescription content.
/// </summary>
public sealed class PrescriptionReaderException(string errorType, string message, int? statusCode = null, Exception? inner = null)
    : Exception(message, inner)
{
    public string ErrorType { get; } = errorType;
    public int? StatusCode { get; } = statusCode;
}

/// <summary>
/// The fixed set of error types that may be stored in prescriptions.failure_reason and extraction_runs.error_type.
/// A reader (or a bug) cannot put free text there: anything unknown becomes "ReaderError".
/// </summary>
public static class ReaderErrorTypes
{
    public const string Fallback = "ReaderError";

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "ReaderTimeout", "ReaderRateLimited", "ReaderHttpError", "ReaderUnavailable", "ReaderNetworkError",
        "ReaderInvalidOutput", "ReaderIncomplete", Fallback, "Cancelled",
    };

    public static string Normalize(string? errorType) => errorType is not null && Known.Contains(errorType) ? errorType : Fallback;
}
