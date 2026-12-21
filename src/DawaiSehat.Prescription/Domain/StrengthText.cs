using System.Globalization;
using System.Text.RegularExpressions;

namespace DawaiSehat.Prescription.Domain;

/// <summary>
/// Compares a strength as written on a prescription with a catalog strength. "500mg", "500 mg" and "0.5 g" are the same;
/// "50/500mg" is the same as "50 mg/500 mg". "0,125 mg" is a decimal comma, "1,000 mg" a thousands comma.
/// A read strength without a unit ("20") is compared with the catalog number AFTER the catalog value was converted to its
/// base unit (mg), so "20" equals "20 mg" but "50" does not equal "50 mcg" and "1" does not equal "1 g".
/// Anything that cannot be understood counts as DIFFERENT: a doubt must be shown to the caregiver, not hidden.
/// </summary>
public static partial class StrengthText
{
    private readonly record struct Part(decimal Value, string? Unit);

    public static bool Differs(string? read, string catalog)
    {
        if (string.IsNullOrWhiteSpace(read)) return false; // nothing was read, so there is nothing to contradict
        var readParts = Parse(read);
        var catalogParts = Parse(catalog);
        if (readParts is null || catalogParts is null) return Squash(read) != Squash(catalog);
        return readParts.Count != catalogParts.Count
            || readParts.Zip(catalogParts).Any(p => p.First.Value != p.Second.Value || (p.First.Unit is not null && p.First.Unit != p.Second.Unit));
    }

    /// <summary>
    /// The strength written inside a medicine name ("Glucophage 850", "Loprin 75mg"), or null. The first word is never
    /// taken, and neither is a number that belongs to the brand name itself ("Mixtard 30"). The stored name is not changed.
    /// </summary>
    public static string? FindInName(string name, string brandName)
    {
        var brandWords = CatalogCsv.Normalize(brandName).Split(' ');
        var words = CatalogCsv.Normalize(name).Split(' ');
        for (var i = 1; i < words.Length; i++)
        {
            if (!StrengthWord().IsMatch(words[i]) || brandWords.Contains(words[i])) continue;
            var unit = i + 1 < words.Length && UnitWord().IsMatch(words[i + 1]) ? words[i + 1] : "";
            return words[i] + unit;
        }
        return null;
    }

    private static string Squash(string text) => Spaces().Replace(text, "").ToLowerInvariant();

    private static List<Part>? Parse(string text)
    {
        var parts = new List<Part>();
        var normalised = ThousandsGroups().Replace(Squash(text), m => m.Value.Replace(",", "")).Replace(',', '.');
        foreach (var piece in normalised.Split('/', '+'))
        {
            var match = NumberAndUnit().Match(piece);
            if (!match.Success || piece.Length == 0) return null;
            var number = match.Groups["number"].Value;
            decimal value = 1; // "100 IU/ml": the "ml" part means "per 1 ml"
            if (number.Length > 0 && !decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)) return null;
            var unit = match.Groups["unit"].Value;
            parts.Add(new Part(value, unit.Length == 0 ? null : unit));
        }

        // "50/500mg": the first number has no unit of its own and takes the next one.
        for (var i = parts.Count - 2; i >= 0; i--)
        {
            if (parts[i].Unit is null) parts[i] = parts[i] with { Unit = parts[i + 1].Unit };
        }
        return parts.Select(ToBaseUnit).ToList();
    }

    private static Part ToBaseUnit(Part part) => part.Unit switch
    {
        "g" or "gm" => new Part(part.Value * 1000, "mg"),
        "mcg" or "ug" or "µg" or "μg" => new Part(part.Value / 1000, "mg"),
        "u" or "unit" or "units" => part with { Unit = "iu" },
        _ => part,
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // Only after a non-zero leading digit: "0,125" is a decimal number.
    [GeneratedRegex(@"(?<![\d.,])[1-9]\d{0,2}(,\d{3})+(?![\d,.])")]
    private static partial Regex ThousandsGroups();

    [GeneratedRegex(@"^\d{1,6}([.,]\d{1,4})?(mg|mcg|ug|gm|g|ml|iu|%)?(/\d{0,6}([.,]\d{1,4})?(mg|mcg|ug|gm|g|ml|iu))*$")]
    private static partial Regex StrengthWord();

    [GeneratedRegex(@"^(mg|mcg|ug|gm|g|iu)$")]
    private static partial Regex UnitWord();

    [GeneratedRegex(@"^(?<number>\d{0,9}(\.\d{0,6})?)(?<unit>mg|mcg|ug|µg|μg|gm|g|ml|iu|units|unit|u|%)?$", RegexOptions.ExplicitCapture)]
    private static partial Regex NumberAndUnit();
}
