namespace DawaiSehat.Prescription.Features.Matching;

/// <summary>A catalog row that may be the read medicine. The two scores are pg_trgm similarities (0 to 1) of the read NAME.</summary>
public sealed record MatchCandidate(Guid Id, string BrandName, string GenericName, string Strength, string Form, double BrandScore, double GenericScore)
{
    public double NameScore => Math.Max(BrandScore, GenericScore);
}

/// <summary>Strength is the read one (or the one inside the name); WrittenForm is "tablet", "syrup", ... when a form word was written.</summary>
public sealed record ItemToMatch(string Name, string? Strength, IReadOnlyList<MatchCandidate> Candidates, string? WrittenForm = null);

/// <summary>CandidateId null = none of the candidates.</summary>
public sealed record MatchChoice(Guid? CandidateId, double Confidence)
{
    public static readonly MatchChoice None = new(null, 0);
}

/// <summary>One choice per item, in the same order. Model and token counts are only meaningful for an AI matcher.</summary>
public sealed record MatcherResult(IReadOnlyList<MatchChoice> Choices, string Model, int InputTokens, int OutputTokens);

/// <summary>Picks at most one candidate for every item. Implementations: ScoreMatcher (no AI) and GeminiMedicineMatcher.</summary>
public interface IMedicineMatcher
{
    /// <summary>The model name stored in extraction_runs.model, or null when no AI model is called (then no run row is written).</summary>
    string? ModelName { get; }

    Task<MatcherResult> ChooseAsync(IReadOnlyList<ItemToMatch> items, CancellationToken cancellationToken);
}

/// <summary>The matcher failed. ErrorType is a fixed word; the message has no key and no prescription content.</summary>
public sealed class MedicineMatcherException(string errorType, string message, int? statusCode = null) : Exception(message)
{
    public string ErrorType { get; } = errorType;
    public int? StatusCode { get; } = statusCode;
}
