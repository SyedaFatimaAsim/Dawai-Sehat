namespace DawaiSehat.Care.Domain;

/// <summary>
/// An elderly person who receives reminders. Every patient belongs to exactly one caregiver (CaregiverId).
/// The WhatsApp number is unique across ALL patients: the Reminder service finds the patient from the sender's number.
/// </summary>
public class Patient
{
    public Guid Id { get; set; }

    /// <summary>The owner. Always taken from the login token, never from a request body.</summary>
    public Guid CaregiverId { get; set; }

    public string Name { get; set; } = "";

    /// <summary>92 followed by 10 digits, no plus or spaces.</summary>
    public string WhatsappNumber { get; set; } = "";

    /// <summary>"ur" or "en" (see <see cref="PatientLanguage"/>).</summary>
    public string Language { get; set; } = PatientLanguage.Urdu;

    /// <summary>IANA time zone id, for example Asia/Karachi. Reminder times are shown in it.</summary>
    public string TimeZone { get; set; } = Patient.DefaultTimeZone;

    public bool IsActive { get; set; } = true;

    /// <summary>UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    public const string DefaultTimeZone = "Asia/Karachi";
}
