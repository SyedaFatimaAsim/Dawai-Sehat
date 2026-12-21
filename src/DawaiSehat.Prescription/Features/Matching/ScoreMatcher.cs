using DawaiSehat.Prescription.Domain;

namespace DawaiSehat.Prescription.Features.Matching;

/// <summary>
/// Chooses by spelling only, without AI: the candidate whose brand or generic name looks most like the read name.
/// Confidence is that similarity. Equal scores are settled by: same strength, then same dosage form, then the closer brand name,
/// then alphabetical order, so the same input always gives the same answer.
/// </summary>
public sealed class ScoreMatcher : IMedicineMatcher
{
    public const string Model = "score-matcher";

    public string? ModelName => null;

    public Task<MatcherResult> ChooseAsync(IReadOnlyList<ItemToMatch> items, CancellationToken cancellationToken) =>
        Task.FromResult(new MatcherResult(items.Select(Choose).ToList(), Model, 0, 0));

    private static MatchChoice Choose(ItemToMatch item)
    {
        // Below the minimum the names have too little in common to suggest anything.
        var best = item.Candidates
            .Where(c => c.NameScore >= CandidateRetriever.MinimumSimilarity)
            .OrderByDescending(c => c.NameScore)
            .ThenBy(c => StrengthText.Differs(item.Strength, c.Strength))
            .ThenBy(c => DosageForm.Conflicts(item.WrittenForm, c.Form))
            .ThenByDescending(c => c.BrandScore)
            .ThenBy(c => c.BrandName, StringComparer.Ordinal)
            .ThenBy(c => c.Strength, StringComparer.Ordinal)
            .ThenBy(c => c.Form, StringComparer.Ordinal)
            .FirstOrDefault();
        return best is null ? MatchChoice.None : new MatchChoice(best.Id, best.NameScore);
    }
}
