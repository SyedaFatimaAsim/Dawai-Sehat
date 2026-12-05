namespace DawaiSehat.Care.Domain;

/// <summary>Text rules shared by patient names, medicine names and strengths. One place, so they cannot drift apart.</summary>
public static class TextRules
{
    // Meta template parameters reject newlines and tabs, so control characters are refused up front.
    public static bool HasControlCharacter(string text) => text.Any(char.IsControl);

    // Zero-width characters (U+200B, U+200C, U+200D, U+2060, U+FEFF) look like nothing,
    // so a text made only of those (and white space) counts as empty.
    public static bool IsInvisibleOnly(string text) =>
        text.All(c => char.IsWhiteSpace(c) || c is '​' or '‌' or '‍' or '⁠' or '﻿');
}
