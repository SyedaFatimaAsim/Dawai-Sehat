namespace DawaiSehat.Prescription.Domain;

/// <summary>What was read, as far as the safety rules need it.</summary>
public readonly record struct ReadMedicine(string Name, string? Strength, string? WrittenForm);

/// <summary>
/// The chosen catalog entry. NameScore is how much the read name looks like it (0 to 1). StrengthsInCatalog is every
/// strength this medicine exists in; it only matters when no strength was read.
/// </summary>
public sealed record ChosenMedicine(string BrandName, string Strength, string Form, double NameScore, IReadOnlyList<string> StrengthsInCatalog);

/// <summary>What is stored for a suggested match.</summary>
public readonly record struct SafeMatch(double Confidence, bool StrengthMismatch, bool StrengthUnverified = false, bool FormMismatch = false);

/// <summary>
/// Safety rules for a suggested catalog match, the same for every matcher. The match is only a suggestion: nothing here
/// (or anywhere else) changes the name or strength that was read from the photo.
/// </summary>
public static class MatchSafety
{
    /// <summary>A doubtful match (flagged, or a name that looks little alike) is never more certain than this.</summary>
    public const double MaxDoubtfulConfidence = 0.5;
    public const double MinimumNameScoreForConfidence = 0.3;
    public const double DefaultLowConfidenceThreshold = 0.7;

    public static SafeMatch Apply(ReadMedicine read, ChosenMedicine chosen, double confidence)
    {
        // "Glucophage 850" without a separate strength: the number in the name is what was written.
        var strength = StrengthOf(read, chosen.BrandName);
        var mismatch = StrengthText.Differs(strength, chosen.Strength);
        var unverified = strength is null && chosen.StrengthsInCatalog.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
        var formMismatch = DosageForm.Conflicts(read.WrittenForm, chosen.Form);

        var doubtful = mismatch || unverified || formMismatch || chosen.NameScore < MinimumNameScoreForConfidence;
        var clamped = Clamp(confidence);
        return new SafeMatch(doubtful ? Math.Min(clamped, MaxDoubtfulConfidence) : clamped, mismatch, unverified, formMismatch);
    }

    public static string? StrengthOf(ReadMedicine read, string brandName) =>
        string.IsNullOrWhiteSpace(read.Strength) ? StrengthText.FindInName(read.Name, brandName) : read.Strength;

    /// <summary>A flagged match is always shown as uncertain, whatever threshold is configured.</summary>
    public static bool IsLowConfidence(SafeMatch match, double threshold) =>
        match.Confidence < threshold || match.StrengthMismatch || match.StrengthUnverified || match.FormMismatch;

    /// <summary>0 to 1; anything that is not a number is 0.</summary>
    public static double Clamp(double confidence) => double.IsNaN(confidence) ? 0 : Math.Clamp(confidence, 0, 1);
}
