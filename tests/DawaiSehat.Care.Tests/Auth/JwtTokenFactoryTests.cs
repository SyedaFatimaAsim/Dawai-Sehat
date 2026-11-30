using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Auth;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DawaiSehat.Care.Tests.Auth;

// Test plan: CA-14, CA-15. Pure unit tests, no database.
public class JwtTokenFactoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 8, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static JwtOptions NewOptions() => new()
    {
        SigningKey = CareTestApp.NewSigningKey(),
        Issuer = CareTestApp.Issuer,
        Audience = CareTestApp.Audience,
        ExpiresMinutes = 60,
    };

    private static Caregiver NewCaregiver() => new() { Id = Guid.NewGuid(), Email = "caregiver@example.test", Name = "Test" };

    [Fact] // CA-14
    public void Create_Caregiver_TokenHasSubEmailIssuerAudienceAndExpiry()
    {
        var caregiver = NewCaregiver();
        var factory = new JwtTokenFactory(Options.Create(NewOptions()), new FixedClock(Now));

        var token = factory.Create(caregiver);
        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(token.Value);

        jwt.GetClaim("sub").Value.Should().Be(caregiver.Id.ToString());
        jwt.GetClaim("email").Value.Should().Be("caregiver@example.test");
        jwt.Issuer.Should().Be(CareTestApp.Issuer);
        jwt.Audiences.Should().ContainSingle().Which.Should().Be(CareTestApp.Audience);
        jwt.ValidTo.Should().Be(Now.AddMinutes(60).UtcDateTime);
        token.ExpiresAt.Should().Be(Now.AddMinutes(60));
    }

    [Fact] // CA-14
    public void Create_Caregiver_TokenHoldsNoPasswordHashOrPhoneNumber()
    {
        var caregiver = NewCaregiver();
        caregiver.PasswordHash = "hash-value";
        caregiver.WhatsappNumber = CareTestApp.PhoneNumber;
        var factory = new JwtTokenFactory(Options.Create(NewOptions()), new FixedClock(Now));

        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(factory.Create(caregiver).Value);

        jwt.Claims.Select(c => c.Type).Should().BeEquivalentTo("sub", "email", "iss", "aud", "exp", "nbf", "iat");
    }

    [Fact] // CA-15
    public async Task Create_Token_IsRejectedWhenSignedWithAnotherKeyOrExpired()
    {
        var options = NewOptions();
        var token = new JwtTokenFactory(Options.Create(options), new FixedClock(Now.AddHours(-3))).Create(NewCaregiver());
        var handler = new JsonWebTokenHandler();
        TokenValidationParameters Parameters(string key) => new()
        {
            ValidIssuer = options.Issuer,
            ValidAudience = options.Audience,
            IssuerSigningKey = JwtTokenFactory.SigningKey(new JwtOptions { SigningKey = key }),
        };

        // Expired: issued 3 hours ago with 60 minutes of life.
        (await handler.ValidateTokenAsync(token.Value, Parameters(options.SigningKey))).IsValid.Should().BeFalse();

        // Fresh token, but checked with a different key.
        var fresh = new JwtTokenFactory(Options.Create(options), TimeProvider.System).Create(NewCaregiver());
        (await handler.ValidateTokenAsync(fresh.Value, Parameters(options.SigningKey))).IsValid.Should().BeTrue();
        (await handler.ValidateTokenAsync(fresh.Value, Parameters(CareTestApp.NewSigningKey()))).IsValid.Should().BeFalse();
    }
}
