using DawaiSehat.Care.Domain;

namespace DawaiSehat.Care.Features.Patients;

public static class PatientLimits
{
    public const int MaxNameLength = 100;
}

// There is deliberately no CaregiverId or IsActive here: the owner comes from the token, and a new patient is active.
// Extra JSON fields a client sends are simply ignored.
public record CreatePatientRequest(string? Name, string? WhatsappNumber, string? Language, string? TimeZone)
{
    /// <summary>The time zone to save: what the client sent, or Asia/Karachi when it sent nothing.</summary>
    public string EffectiveTimeZone => string.IsNullOrWhiteSpace(TimeZone) ? Patient.DefaultTimeZone : TimeZone.Trim();

    public Dictionary<string, string[]> Validate()
    {
        var errors = PatientRules.ValidateProfile(Name, Language, EffectiveTimeZone);
        if (!PhoneNumber.IsValid(WhatsappNumber))
            errors["whatsappNumber"] = ["WhatsApp number must be 92 followed by 10 digits, for example 92XXXXXXXXXX."];
        return errors;
    }
}

// Edit: the same fields as create, but NO whatsappNumber: the number cannot be changed (a number in the body is ignored).
// A missing timeZone means the default zone, exactly like create.
public record UpdatePatientRequest(string? Name, string? Language, string? TimeZone)
{
    public string EffectiveTimeZone => string.IsNullOrWhiteSpace(TimeZone) ? Patient.DefaultTimeZone : TimeZone.Trim();

    public Dictionary<string, string[]> Validate() => PatientRules.ValidateProfile(Name, Language, EffectiveTimeZone);
}

/// <summary>The checks for name, language and time zone, shared by create and edit.</summary>
public static class PatientRules
{
    public static Dictionary<string, string[]> ValidateProfile(string? name, string? language, string effectiveTimeZone)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(name) || TextRules.IsInvisibleOnly(name)) errors["name"] = ["Name is required."];
        else if (TextRules.HasControlCharacter(name)) errors["name"] = ["Name must not contain line breaks, tabs or other control characters."];
        else if (name.Trim().Length > PatientLimits.MaxNameLength) errors["name"] = [$"Name must be at most {PatientLimits.MaxNameLength} characters."];
        if (!PatientLanguage.IsValid(language))
            errors["language"] = [$"Language must be \"{PatientLanguage.Urdu}\" or \"{PatientLanguage.English}\"."];
        if (!TimeZones.IsValidId(effectiveTimeZone))
            errors["timeZone"] = ["Time zone must be an IANA id, for example Asia/Karachi."];
        return errors;
    }
}

public record PatientResponse(Guid Id, string Name, string WhatsappNumber, string Language, string TimeZone, bool IsActive, DateTimeOffset CreatedAt)
{
    public static PatientResponse From(Patient p) =>
        new(p.Id, p.Name, p.WhatsappNumber, p.Language, p.TimeZone, p.IsActive, p.CreatedAt);
}
