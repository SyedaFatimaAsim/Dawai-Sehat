using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using DawaiSehat.Prescription.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DawaiSehat.Prescription.Tests;

/// <summary>
/// Starts the Prescription service in memory. The signing key is random for every run (never a real key) and
/// <see cref="CreateToken"/> signs tokens with the same settings, the way Care would.
/// </summary>
public sealed class TestApp : IDisposable
{
    public const string Issuer = "dawai-sehat-test";
    public const string Audience = "dawai-sehat-test-clients";

    public static string NewSigningKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    // A developer machine may hold a REAL Gemini key in user-secrets (the test host runs as Development and would read it).
    // Environment variables rank above user-secrets, so an empty one hides the real key: tests never call the real Gemini.
    static TestApp() => Environment.SetEnvironmentVariable("Gemini__ApiKey", "");

    private readonly WebApplicationFactory<Program> _factory;

    // Pass "" for a setting to simulate it missing (an empty value overrides appsettings.Development.json).
    public TestApp(string? connectionString, string? signingKey = null, string issuer = Issuer, string audience = Audience,
        IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? configureServices = null)
    {
        SigningKey = signingKey ?? NewSigningKey();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development"); // Development applies migrations at start
            if (connectionString is not null) b.UseSetting("ConnectionStrings:prescription-db", connectionString);
            b.UseSetting("Jwt:SigningKey", SigningKey);
            b.UseSetting("Jwt:Issuer", issuer);
            b.UseSetting("Jwt:Audience", audience);
            foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) b.UseSetting(key, value);
            if (configureServices is not null) b.ConfigureTestServices(configureServices); // runs after the app's own registrations
        });
    }

    public string SigningKey { get; }

    public HttpClient CreateClient() => _factory.CreateClient();

    public HttpClient CreateClientFor(Guid caregiverId)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(caregiverId));
        return client;
    }

    public string CreateToken(Guid caregiverId, string? signingKey = null, string issuer = Issuer, string audience = Audience) =>
        CreateTokenWithSub(caregiverId.ToString(), signingKey, issuer, audience);

    /// <summary>A token with any "sub" value (null = no sub claim at all), algorithm and lifetime, for the negative tests.</summary>
    public string CreateTokenWithSub(string? sub, string? signingKey = null, string issuer = Issuer, string audience = Audience,
        string algorithm = SecurityAlgorithms.HmacSha256, bool expired = false)
    {
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(sub is null ? [] : [new Claim(JwtRegisteredClaimNames.Sub, sub)]),
            Issuer = issuer,
            Audience = audience,
            NotBefore = expired ? now.AddMinutes(-20) : now,
            Expires = expired ? now.AddMinutes(-10) : now.AddMinutes(10), // far beyond the 30 s clock skew
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey ?? SigningKey)), algorithm),
        });
    }

    public PrescriptionDbContext CreateDbContext() =>
        _factory.Services.CreateScope().ServiceProvider.GetRequiredService<PrescriptionDbContext>();

    public void Dispose() => _factory.Dispose();
}
