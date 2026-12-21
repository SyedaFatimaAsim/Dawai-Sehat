using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DawaiSehat.Prescription.Domain;

/// <summary>
/// The one place that decides which reader output is accepted. Text from an AI model is untrusted: it can be too long,
/// contain control characters or a wrong value. Every reader result goes through here before it is stored.
/// Rules: at most 30 items; text cleaned (control characters become spaces, format characters removed, spaces collapsed, trimmed); a name of 1 to 100 characters
/// (an item without a usable name is dropped); other text at most 100 characters (longer = null, never cut in half);
/// TimesPerDay 1 to 12 else null; Food only "before food" or "after food" else null.
/// </summary>
public static partial class ExtractedMedicineCleaner
{
    public const int MaxItems = 30;
    public const int MaxTextLength = 100;
    public const int MaxTimesPerDay = 12;
    public const string BeforeFood = "before food";
    public const string AfterFood = "after food";

    public static List<ExtractedMedicine> Clean(IEnumerable<ExtractedMedicine?> items)
    {
        var result = new List<ExtractedMedicine>();
        foreach (var item in items)
        {
            if (item is null || CleanText(item.Name) is not { } name) continue;
            result.Add(new ExtractedMedicine(
                name,
                CleanText(item.Strength),
                CleanText(item.Dose),
                item.TimesPerDay is >= 1 and <= MaxTimesPerDay ? item.TimesPerDay : null,
                CleanText(item.Duration),
                CleanFood(item.Food)));
            if (result.Count == MaxItems) break;
        }
        return result;
    }

    /// <summary>
    /// Control characters become a space (so "a\nb" does not turn into "ab"), Unicode format characters (right-to-left
    /// override U+202E, zero-width characters) are removed, runs of white space become one space, then the text is trimmed.
    /// Result: null when empty or longer than 100 characters.
    /// </summary>
    public static string? CleanText(string? text)
    {
        if (text is null) return null;
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.Format) continue;
            builder.Append(char.IsControl(c) ? ' ' : c);
        }
        var cleaned = WhiteSpaceRuns().Replace(builder.ToString(), " ").Trim();
        return cleaned.Length is >= 1 and <= MaxTextLength ? cleaned : null;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpaceRuns();

    private static string? CleanFood(string? food) => CleanText(food)?.ToLowerInvariant() switch
    {
        BeforeFood => BeforeFood,
        AfterFood => AfterFood,
        _ => null,
    };
}
