namespace DawaiSehat.Prescription.Domain;

/// <summary>
/// The kind of dosage form, so that "Syp" written on a prescription can be compared with a catalog form such as "Syrup".
/// Null means "unknown": nothing is then claimed or contradicted.
/// </summary>
public static class DosageForm
{
    private static readonly Dictionary<string, string> WrittenWords = new(StringComparer.Ordinal)
    {
        ["tab"] = "tablet", ["tabs"] = "tablet", ["tablet"] = "tablet", ["tablets"] = "tablet",
        ["cap"] = "capsule", ["caps"] = "capsule", ["capsule"] = "capsule", ["capsules"] = "capsule",
        ["syp"] = "syrup", ["syrup"] = "syrup", ["susp"] = "syrup", ["suspension"] = "syrup",
        ["inj"] = "injection", ["injection"] = "injection",
        ["drop"] = "drops", ["drops"] = "drops",
        ["cream"] = "cream", ["oint"] = "ointment", ["ointment"] = "ointment",
        ["gel"] = "gel", ["inhaler"] = "inhaler", ["sachet"] = "sachet",
    };

    public static string? OfWord(string word) => WrittenWords.GetValueOrDefault(word.ToLowerInvariant().TrimEnd('.'));

    /// <summary>"Extended-release tablet" is a tablet, "Eye drops" are drops.</summary>
    public static string? OfCatalogForm(string form) =>
        form.ToLowerInvariant().Split(' ', '-').Select(OfWord).LastOrDefault(kind => kind is not null);

    public static bool Conflicts(string? written, string catalogForm) =>
        written is not null && OfCatalogForm(catalogForm) is { } kind && kind != written;
}
