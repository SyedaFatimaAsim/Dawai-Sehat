namespace DawaiSehat.Care.Domain;

/// <summary>The kinds of caregiver alert. Stored as text; a database CHECK constraint allows only these two.</summary>
public static class AlertType
{
    public const string Missed = "Missed";
    public const string Unwell = "Unwell";
}
