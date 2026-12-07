namespace DawaiSehat.Reminder.Data;

/// <summary>
/// Column size limits in ONE place. <see cref="ReminderDbContext"/> uses them for HasMaxLength, and the event
/// reader uses them to reject text that would not fit (such a message can never be saved, so it is skipped).
/// </summary>
public static class FieldLimits
{
    public const int PatientName = 200;
    public const int WhatsappNumber = 32;
    public const int Language = 8;
    public const int TimeZone = 64;
    public const int MedicationName = 200;
    public const int Strength = 100;
    public const int Instructions = 64;

    /// <summary>True when the text is within the limit and has no NUL character (PostgreSQL cannot store NUL in text).</summary>
    public static bool Fits(string? text, int maxLength) =>
        text is null || (text.Length <= maxLength && !text.Contains('\0'));
}
