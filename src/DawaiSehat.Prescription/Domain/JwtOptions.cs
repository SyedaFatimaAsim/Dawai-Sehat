using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace DawaiSehat.Prescription.Domain;

/// <summary>
/// Settings to CHECK the login token. The names are the same as in Care (Jwt:SigningKey, Jwt:Issuer, Jwt:Audience)
/// and the values must be the same too: Care issues the token, Prescription only validates it.
/// SigningKey is a secret: user-secrets locally, Jwt__SigningKey in deployment.
/// </summary>
public class JwtOptions
{
    public const int MinSigningKeyLength = 32;

    public string SigningKey { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string Audience { get; set; } = "";

    /// <summary>The key that checks the signature. Same bytes as the key Care signs with.</summary>
    public static SymmetricSecurityKey SigningKeyFor(JwtOptions options) => new(Encoding.UTF8.GetBytes(options.SigningKey));

    /// <summary>Returns an error message, or null when the settings are usable.</summary>
    public static string? Validate(JwtOptions o)
    {
        if (string.IsNullOrWhiteSpace(o.SigningKey) || o.SigningKey.Length < MinSigningKeyLength)
            return $"Jwt:SigningKey must be set and at least {MinSigningKeyLength} characters long, the same value as in Care (use dotnet user-secrets).";
        if (string.IsNullOrWhiteSpace(o.Issuer) || string.IsNullOrWhiteSpace(o.Audience))
            return "Jwt:Issuer and Jwt:Audience must be set, the same values as in Care.";
        return null;
    }
}

/// <summary>Runs at start (ValidateOnStart). The error text names the setting, so the fix is obvious.</summary>
public class JwtOptionsValidator : IValidateOptions<JwtOptions>
{
    public ValidateOptionsResult Validate(string? name, JwtOptions options) =>
        JwtOptions.Validate(options) is { } error ? ValidateOptionsResult.Fail(error) : ValidateOptionsResult.Success;
}
