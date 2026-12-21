namespace DawaiSehat.Prescription.Domain;

/// <summary>
/// One medicine line as the reader saw it on the photo. Every field except Name may be null: a field that
/// cannot be read stays null (the reader must never guess). Food is "before food", "after food" or null.
/// </summary>
public sealed record ExtractedMedicine(
    string Name,
    string? Strength = null,
    string? Dose = null,
    int? TimesPerDay = null,
    string? Duration = null,
    string? Food = null);

/// <summary>What one reader call returned. Token counts are 0 when the reader does not use tokens (the fake).</summary>
public sealed record ReaderResult(IReadOnlyList<ExtractedMedicine> Items, string Model, int InputTokens, int OutputTokens);
