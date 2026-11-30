using Microsoft.Extensions.Options;

namespace DawaiSehat.Care.Features.Auth;

/// <summary>Settings for the login token. SigningKey is a secret: user-secrets locally, Jwt__SigningKey in deployment.</summary>
public class JwtOptions
{
    public const int MinSigningKeyLength = 32;

    public string SigningKey { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string Audience { get; set; } = "";
    public int ExpiresMinutes { get; set; } = 60;

    /// <summary>Returns an error message, or null when the settings are usable.</summary>
    public static string? Validate(JwtOptions o)
    {
        if (string.IsNullOrWhiteSpace(o.SigningKey) || o.SigningKey.Length < MinSigningKeyLength)
            return $"Jwt:SigningKey must be set and at least {MinSigningKeyLength} characters long (use dotnet user-secrets).";
        if (string.IsNullOrWhiteSpace(o.Issuer) || string.IsNullOrWhiteSpace(o.Audience))
            return "Jwt:Issuer and Jwt:Audience must be set.";
        if (o.ExpiresMinutes <= 0)
            return "Jwt:ExpiresMinutes must be greater than 0.";
        return null;
    }
}

/// <summary>Runs at start (ValidateOnStart). The error text names the setting, so the fix is obvious.</summary>
public class JwtOptionsValidator : IValidateOptions<JwtOptions>
{
    public ValidateOptionsResult Validate(string? name, JwtOptions options) =>
        JwtOptions.Validate(options) is { } error ? ValidateOptionsResult.Fail(error) : ValidateOptionsResult.Success;
}
