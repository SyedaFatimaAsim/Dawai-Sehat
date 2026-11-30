using System.Security.Claims;
using System.Text;
using DawaiSehat.Care.Domain;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DawaiSehat.Care.Features.Auth;

public record AccessToken(string Value, DateTimeOffset ExpiresAt);

/// <summary>
/// Creates the signed login token (JWT). The token carries only the caregiver id (sub) and email: nothing secret,
/// because anyone holding the token can read it (it is signed, not encrypted).
/// </summary>
public class JwtTokenFactory(IOptions<JwtOptions> options, TimeProvider clock)
{
    private readonly JwtOptions _options = options.Value;

    public AccessToken Create(Caregiver caregiver)
    {
        var now = clock.GetUtcNow();
        var expiresAt = now.AddMinutes(_options.ExpiresMinutes);

        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, caregiver.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, caregiver.Email ?? ""),
            ]),
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            NotBefore = now.UtcDateTime,
            IssuedAt = now.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            SigningCredentials = new SigningCredentials(SigningKey(_options), SecurityAlgorithms.HmacSha256),
        };

        return new AccessToken(new JsonWebTokenHandler().CreateToken(descriptor), expiresAt);
    }

    /// <summary>Same key is used to sign here and to check the signature in Program.cs.</summary>
    public static SymmetricSecurityKey SigningKey(JwtOptions options) => new(Encoding.UTF8.GetBytes(options.SigningKey));
}
