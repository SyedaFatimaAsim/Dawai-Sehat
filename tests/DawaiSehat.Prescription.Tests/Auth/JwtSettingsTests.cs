using DawaiSehat.Prescription.Domain;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DawaiSehat.Prescription.Tests.Auth;

// Fast tests: no database. The service must refuse to start with bad token settings.
public class JwtSettingsTests
{
    [Theory] // PX-20
    [InlineData("")]
    [InlineData("too-short")]
    public void Start_WithMissingOrShortSigningKey_FailsWithAClearMessage(string signingKey)
    {
        using var app = new TestApp(connectionString: null, signingKey: signingKey, settings: new Dictionary<string, string?> { ["Jwt:SigningKey"] = signingKey });

        var start = () => app.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*Jwt:SigningKey*32*");
    }

    [Fact] // PX-21
    public void Start_WithoutIssuer_FailsWithAClearMessage()
    {
        using var app = new TestApp(connectionString: null, issuer: "");

        var start = () => app.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*Jwt:Issuer*");
    }

    [Fact] // PX-23
    public void Start_InProductionWithoutIssuerAndAudience_FailsWithAClearMessage()
    {
        // Issuer and Audience live only in appsettings.Development.json, so Production must get them from configuration.
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("Jwt:SigningKey", TestApp.NewSigningKey());
        });

        var start = () => factory.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*Jwt:Issuer*Jwt:Audience*");
    }

    [Fact] // PX-24
    public async Task Start_InProductionWithAllJwtSettings_Works()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("Jwt:SigningKey", TestApp.NewSigningKey());
            b.UseSetting("Jwt:Issuer", "dummy-issuer");
            b.UseSetting("Jwt:Audience", "dummy-audience");
            b.UseSetting("ConnectionStrings:prescription-db", "Host=127.0.0.1;Port=1;Database=x;Username=dummy;Password=dummy;Timeout=1");
        });

        (await factory.CreateClient().GetAsync("/health/live")).IsSuccessStatusCode.Should().BeTrue();
    }

    [Fact] // PX-22
    public void Validate_GoodSettings_ReturnsNull()
    {
        var options = new JwtOptions { SigningKey = TestApp.NewSigningKey(), Issuer = "i", Audience = "a" };

        JwtOptions.Validate(options).Should().BeNull();
    }
}
