using DawaiSehat.Care.Data;
using DawaiSehat.Care.Features.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DawaiSehat.Care.Tests.Auth;

// Test plan: CA-17, CA-25. No Docker needed: these check start-up rules only.
public class JwtOptionsValidationTests
{
    [Theory] // CA-17
    [InlineData(null)]
    [InlineData("")]
    [InlineData("too-short-key")]
    public void Start_MissingOrShortSigningKey_FailsAndNamesTheSetting(string? key)
    {
        using var app = new CareTestApp(connectionString: null, signingKey: key ?? "");

        var act = () => app.CreateClient();

        act.Should().Throw<Exception>().Where(e => e.ToString().Contains("Jwt:SigningKey"));
    }

    [Fact] // CA-17
    public void Start_MissingIssuer_FailsAndNamesTheSetting()
    {
        using var app = new CareTestApp(connectionString: null, issuer: "");

        var act = () => app.CreateClient();

        act.Should().Throw<Exception>().Where(e => e.ToString().Contains("Jwt:Issuer"));
    }

    [Fact] // CA-17
    public void Start_MissingAudience_FailsAndNamesTheSetting()
    {
        using var app = new CareTestApp(connectionString: null, audience: "");

        var act = () => app.CreateClient();

        act.Should().Throw<Exception>().Where(e => e.ToString().Contains("Jwt:Audience"));
    }

    [Theory] // CA-17
    [InlineData("0")]
    [InlineData("-5")]
    public void Start_ExpiresMinutesZeroOrNegative_FailsAndNamesTheSetting(string minutes)
    {
        using var app = new CareTestApp(connectionString: null, expiresMinutes: minutes);

        var act = () => app.CreateClient();

        act.Should().Throw<Exception>().Where(e => e.ToString().Contains("Jwt:ExpiresMinutes"));
    }

    [Theory] // CA-25: --migrate cannot be tested through the test host (it passes no arguments), so the rule is a plain method
    [InlineData(true, true)]   // --migrate in Development
    [InlineData(true, false)]  // --migrate in Production
    public void MigrateWithoutConnectionString_Fails(bool migrateOnly, bool isDevelopment)
    {
        var act = () => DatabaseStartup.EnsureConnectionString(hasConnectionString: false, migrateOnly, isDevelopment);

        act.Should().Throw<InvalidOperationException>().WithMessage("*ConnectionStrings:care-db*");
    }

    [Fact] // CA-25
    public void NoMigrateWithoutConnectionString_InDevelopment_IsAllowed()
    {
        var act = () => DatabaseStartup.EnsureConnectionString(hasConnectionString: false, migrateOnly: false, isDevelopment: true);

        act.Should().NotThrow();
    }

    [Fact] // CA-17
    public void Start_ValidSettingsWithoutDatabaseInDevelopment_Starts()
    {
        using var app = new CareTestApp(connectionString: null);

        var act = () => app.CreateClient();

        act.Should().NotThrow();
    }

    [Fact] // CA-17
    public void Validate_ThirtyTwoCharacterKey_IsAccepted()
    {
        var options = new JwtOptions { SigningKey = new string('k', 32), Issuer = "i", Audience = "a" };

        JwtOptions.Validate(options).Should().BeNull();
    }

    [Fact] // CA-17
    public void Validate_ThirtyOneCharacterKey_IsRejected()
    {
        var options = new JwtOptions { SigningKey = new string('k', 31), Issuer = "i", Audience = "a" };

        JwtOptions.Validate(options).Should().Contain("Jwt:SigningKey");
    }

    [Fact] // CA-17
    public void Start_ProductionWithoutConnectionString_FailsAndNamesTheSetting()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("Jwt:SigningKey", CareTestApp.NewSigningKey());
            b.UseSetting("Jwt:Issuer", CareTestApp.Issuer);
            b.UseSetting("Jwt:Audience", CareTestApp.Audience);
        });

        var act = () => factory.CreateClient();

        act.Should().Throw<Exception>().Where(e => e.ToString().Contains("ConnectionStrings:care-db"));
    }
}
