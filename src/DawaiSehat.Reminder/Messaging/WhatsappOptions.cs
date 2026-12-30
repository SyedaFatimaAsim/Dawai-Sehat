namespace DawaiSehat.Reminder.Messaging;

public class WhatsappOptions
{
    public bool UseFake { get; set; } = true;
    public string Token { get; set; } = "";
    public string PhoneNumberId { get; set; } = "";
    public string ApiVersion { get; set; } = "v25.0";
    public string VerifyToken { get; set; } = "";
    /// <summary>Meta App Secret, used to check the webhook signature. Set with dotnet user-secrets, never in a file.</summary>
    public string AppSecret { get; set; } = "";
    /// <summary>Must equal the language code of the templates in WhatsApp Manager.</summary>
    public string TemplateLanguage { get; set; } = "en";

    /// <summary>Returns an error message for the first missing real-Meta setting, or null when the settings are usable.</summary>
    public static string? Validate(WhatsappOptions options)
    {
        if (options.UseFake) return null;
        if (string.IsNullOrWhiteSpace(options.Token))
            return "WhatsApp:Token must be set when WhatsApp:UseFake is false (use dotnet user-secrets).";
        if (string.IsNullOrWhiteSpace(options.PhoneNumberId))
            return "WhatsApp:PhoneNumberId must be set when WhatsApp:UseFake is false (use dotnet user-secrets).";
        if (string.IsNullOrWhiteSpace(options.VerifyToken))
            return "WhatsApp:VerifyToken must be set when WhatsApp:UseFake is false (use dotnet user-secrets).";
        if (string.IsNullOrWhiteSpace(options.AppSecret))
            return "WhatsApp:AppSecret must be set when WhatsApp:UseFake is false (use dotnet user-secrets).";
        return null;
    }
}
