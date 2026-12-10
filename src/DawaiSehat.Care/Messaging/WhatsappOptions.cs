namespace DawaiSehat.Care.Messaging;

// COPIED FROM THE REMINDER SERVICE ON PURPOSE (and cut down to what Care needs). Each service owns its code and its
// database, so Care does not reference Reminder. Care only SENDS caregiver alerts: no webhook, so no VerifyToken or
// AppSecret. The setting names are the same "WhatsApp:*" ones, so one set of values serves both services.
public class WhatsappOptions
{
    public bool UseFake { get; set; } = true;
    public string Token { get; set; } = "";
    public string PhoneNumberId { get; set; } = "";
    public string ApiVersion { get; set; } = "v25.0";

    /// <summary>Must equal the language code of the templates in WhatsApp Manager.</summary>
    public string TemplateLanguage { get; set; } = "en";

    /// <summary>Null when the settings are usable. With UseFake=false the Meta settings must all be set.</summary>
    public static string? Validate(WhatsappOptions options) =>
        options.UseFake || (!string.IsNullOrWhiteSpace(options.Token) && !string.IsNullOrWhiteSpace(options.PhoneNumberId))
            ? null
            : "When WhatsApp:UseFake is false, WhatsApp:Token and WhatsApp:PhoneNumberId must both be set (use dotnet user-secrets).";
}
