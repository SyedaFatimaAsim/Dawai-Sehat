namespace DawaiSehat.Prescription.Domain;

/// <summary>
/// The search text for one read medicine: name and strength, lower case, without form words such as "Tab" or "Syp".
/// The form word is kept apart in WrittenForm as a hint for choosing.
/// </summary>
public sealed record MatchQuery(string Name, string Text, string? WrittenForm = null)
{
    public static MatchQuery From(string name, string? strength)
    {
        string? form = null;
        var kept = new List<string>();
        foreach (var word in CatalogCsv.Normalize(name).Split(' '))
        {
            var (kind, rest) = SplitFormWord(word);
            form ??= kind;
            if (rest.Length > 0) kept.Add(rest);
        }

        var joined = string.Join(' ', kept).TrimEnd('.');
        var cleanName = joined.Length > 0 ? joined : CatalogCsv.Normalize(name);
        return new MatchQuery(cleanName, CatalogCsv.Normalize($"{cleanName} {strength}"), form);
    }

    // "Tab", "Tab." and "Tab.Glucophage" all carry the form word.
    private static (string? Form, string Word) SplitFormWord(string word)
    {
        if (DosageForm.OfWord(word) is { } whole) return (whole, "");
        var dot = word.IndexOf('.');
        return dot > 0 && DosageForm.OfWord(word[..dot]) is { } prefix ? (prefix, word[(dot + 1)..]) : (null, word);
    }
}
