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
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(Name) || IsInvisibleOnly(Name)) errors["name"] = ["Name is required."];
        else if (HasControlCharacter(Name)) errors["name"] = ["Name must not contain line breaks, tabs or other control characters."];
        else if (Name.Trim().Length > PatientLimits.MaxNameLength) errors["name"] = [$"Name must be at most {PatientLimits.MaxNameLength} characters."];
        if (!PhoneNumber.IsValid(WhatsappNumber))
            errors["whatsappNumber"] = ["WhatsApp number must be 92 followed by 10 digits, for example 92XXXXXXXXXX."];
        if (!PatientLanguage.IsValid(Language))
            errors["language"] = [$"Language must be \"{PatientLanguage.Urdu}\" or \"{PatientLanguage.English}\"."];
        if (!TimeZones.IsValidId(EffectiveTimeZone))
            errors["timeZone"] = ["Time zone must be an IANA id, for example Asia/Karachi."];
        return errors;
    }

    // Meta template parameters reject newlines and tabs, so control characters are refused up front.
    // Zero-width characters (U+200B, U+200D, U+FEFF) look like nothing, so a name of only those counts as empty.
    private static bool HasControlCharacter(string name) => name.Any(char.IsControl);

    private static bool IsInvisibleOnly(string name) =>
        name.All(c => char.IsWhiteSpace(c) || c is '​' or '‌' or '‍' or '⁠' or '﻿');
}

public record PatientResponse(Guid Id, string Name, string WhatsappNumber, string Language, string TimeZone, bool IsActive, DateTimeOffset CreatedAt)
{
    public static PatientResponse From(Patient p) =>
        new(p.Id, p.Name, p.WhatsappNumber, p.Language, p.TimeZone, p.IsActive, p.CreatedAt);
}
