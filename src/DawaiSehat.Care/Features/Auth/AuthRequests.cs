using DawaiSehat.Care.Domain;

namespace DawaiSehat.Care.Features.Auth;

/// <summary>Size caps, checked before Identity runs. Hashing a huge password is slow, so an attacker could use it to burn CPU.</summary>
public static class AuthLimits
{
    public const int MaxPasswordLength = 128;
    public const int MaxEmailLength = 254; // the practical maximum for an email address
    public const int MaxNameLength = 100;
}

public record SignupRequest(string? Name, string? Email, string? Password, string? WhatsappNumber)
{
    /// <summary>Checks the fields we own. Password strength and email format are checked by Identity.</summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(Name)) errors["name"] = ["Name is required."];
        else if (Name.Trim().Length > AuthLimits.MaxNameLength) errors["name"] = [$"Name must be at most {AuthLimits.MaxNameLength} characters."];
        if (string.IsNullOrWhiteSpace(Email)) errors["email"] = ["Email is required."];
        else if (Email.Trim().Length > AuthLimits.MaxEmailLength) errors["email"] = [$"Email must be at most {AuthLimits.MaxEmailLength} characters."];
        if (string.IsNullOrEmpty(Password)) errors["password"] = ["Password is required."];
        else if (Password.Length > AuthLimits.MaxPasswordLength) errors["password"] = [$"Password must be at most {AuthLimits.MaxPasswordLength} characters."];
        if (!PhoneNumber.IsValid(WhatsappNumber))
            errors["whatsappNumber"] = ["WhatsApp number must be 92 followed by 10 digits, for example 92XXXXXXXXXX."];
        return errors;
    }
}

public record LoginRequest(string? Email, string? Password);

public record LoginResponse(string AccessToken, DateTimeOffset ExpiresAt);
