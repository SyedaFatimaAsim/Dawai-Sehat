using System.Text;

namespace DawaiSehat.Prescription.Domain;

/// <summary>One valid row of the medicine catalog CSV, with its search text already built.</summary>
public sealed record CatalogRow(string BrandName, string GenericName, string Strength, string Form, string SearchText);

/// <summary>The CSV is wrong. The message names the line number so the owner can fix the file.</summary>
public sealed class CatalogCsvException(string message) : Exception(message);

/// <summary>
/// Reads the medicine catalog CSV (header: brand_name,generic_name,strength,form). No database, no HTTP: text in, rows out.
/// Small hand-written parser on purpose: it handles "quoted, fields" and "" inside quotes, nothing more.
/// Blank lines are skipped, LF and CRLF may be mixed, the last line needs no line break.
/// </summary>
public static class CatalogCsv
{
    public const int MaxNameLength = 200;
    public const int MaxStrengthLength = 50;
    public const int MaxFormLength = 50;
    /// <summary>The column medicine_catalog.search_text is this long.</summary>
    public const int MaxSearchTextLength = 500;
    private static readonly string[] Header = ["brand_name", "generic_name", "strength", "form"];

    public static IReadOnlyList<CatalogRow> Parse(string csv)
    {
        var records = ReadRecords(csv).ToList();
        if (records.Count == 0 || !records[0].Fields.SequenceEqual(Header, StringComparer.OrdinalIgnoreCase))
        {
            throw new CatalogCsvException($"Line 1: the header must be {string.Join(",", Header)}.");
        }

        var rows = new List<CatalogRow>();
        var firstLineOfKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records.Skip(1))
        {
            var row = ToRow(record);
            var key = $"{row.BrandName}|{row.GenericName}|{row.Strength}|{row.Form}";
            if (firstLineOfKey.TryGetValue(key, out var firstLine))
            {
                throw new CatalogCsvException($"Line {record.Line}: duplicate of line {firstLine} ({row.BrandName}, {row.Strength}, {row.Form}).");
            }
            firstLineOfKey[key] = record.Line;
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>Lower-case, trimmed, one space between words: "Brand  GENERIC 5 mg" becomes "brand generic 5 mg".</summary>
    public static string BuildSearchText(string brand, string generic, string strength, string form) =>
        Normalize($"{brand} {generic} {strength} {form}");

    public static string Normalize(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private static CatalogRow ToRow(Record record)
    {
        if (record.Fields.Count != Header.Length)
        {
            throw new CatalogCsvException($"Line {record.Line}: expected {Header.Length} columns but found {record.Fields.Count}.");
        }

        var brand = Field(record, 0, MaxNameLength);
        var generic = Field(record, 1, MaxNameLength);
        var strength = Field(record, 2, MaxStrengthLength);
        var form = Field(record, 3, MaxFormLength);
        var searchText = BuildSearchText(brand, generic, strength, form);
        if (searchText.Length > MaxSearchTextLength)
        {
            throw new CatalogCsvException($"Line {record.Line}: the search text is {searchText.Length} characters, the limit is {MaxSearchTextLength}.");
        }
        return new CatalogRow(brand, generic, strength, form, searchText);
    }

    private static string Field(Record record, int index, int maxLength)
    {
        var value = record.Fields[index].Trim();
        if (value.Length == 0)
        {
            throw new CatalogCsvException($"Line {record.Line}: {Header[index]} is empty.");
        }
        if (value.Length > maxLength)
        {
            throw new CatalogCsvException($"Line {record.Line}: {Header[index]} is longer than {maxLength} characters.");
        }
        return value;
    }

    private sealed record Record(int Line, List<string> Fields);

    // Walks the text once. A comma inside quotes does not split, a doubled quote is one quote.
    // A quote may only open a field and, once closed, only a comma or a line break may follow.
    private static IEnumerable<Record> ReadRecords(string csv)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var justClosedQuote = false;
        var line = 1;
        var recordLine = 1;
        var recordHasContent = false;

        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < csv.Length && csv[i + 1] == '"') { current.Append('"'); i++; }
                else if (c == '"') { inQuotes = false; justClosedQuote = true; }
                else { current.Append(c); if (c == '\n') line++; }
                continue;
            }

            if (justClosedQuote && c is not (',' or '\r' or '\n'))
            {
                throw new CatalogCsvException($"Line {line}: unexpected text after a closing quote.");
            }

            if (c == '"')
            {
                if (current.Length > 0) throw new CatalogCsvException($"Line {line}: a quote inside an unquoted field.");
                inQuotes = true;
                recordHasContent = true;
            }
            else if (c == ',') { fields.Add(current.ToString()); current.Clear(); justClosedQuote = false; recordHasContent = true; }
            else if (c == '\r') { /* part of CRLF: ignored */ }
            else if (c == '\n')
            {
                if (recordHasContent || current.Length > 0) fields.Add(current.ToString());
                if (!IsBlankLine(fields)) yield return new Record(recordLine, fields);
                fields = [];
                current.Clear();
                justClosedQuote = false;
                recordHasContent = false;
                line++;
                recordLine = line;
            }
            else { current.Append(c); recordHasContent = true; }
        }

        if (inQuotes) throw new CatalogCsvException($"Line {recordLine}: a quote is never closed.");
        if (recordHasContent || current.Length > 0) fields.Add(current.ToString());
        if (!IsBlankLine(fields)) yield return new Record(recordLine, fields);
    }

    private static bool IsBlankLine(List<string> fields) =>
        fields.Count == 0 || (fields.Count == 1 && string.IsNullOrWhiteSpace(fields[0]));
}
