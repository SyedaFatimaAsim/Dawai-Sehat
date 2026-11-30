using System.Text.RegularExpressions;

namespace DawaiSehat.Care.Domain;

/// <summary>
/// WhatsApp numbers are stored as 92 followed by 10 digits, no plus or spaces (same rule as Reminder).
/// Services share no code except Contracts, so the rule is a small copy here.
/// </summary>
public static partial class PhoneNumber
{
    public static bool IsValid(string? value) => value is not null && ValidPattern().IsMatch(value);

    // \z, not $: "$" would also accept a trailing newline.
    [GeneratedRegex(@"^92\d{10}\z")]
    private static partial Regex ValidPattern();
}
