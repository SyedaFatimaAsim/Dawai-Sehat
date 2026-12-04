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
    // [0-9], not \d: in .NET \d also matches other scripts' digits (Urdu-script, Arabic-Indic). Those would bypass
    // the unique number rule (different text, same look) and never match the digits Meta sends in the webhook.
    [GeneratedRegex(@"^92[0-9]{10}\z")]
    private static partial Regex ValidPattern();
}
