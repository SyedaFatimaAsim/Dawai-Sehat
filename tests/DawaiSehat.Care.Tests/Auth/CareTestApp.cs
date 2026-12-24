using System.Net.Http.Json;
using System.Security.Cryptography;
using DawaiSehat.Care.Features.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DawaiSehat.Care.Tests.Auth;

/// <summary>
/// Starts the Care service in memory against a throwaway database. The signing key is random for every run:
/// no key is ever written in the repository.
/// </summary>
public sealed class CareTestApp : IDisposable
{
    public const string Issuer = "dawai-sehat-test";
    public const string Audience = "dawai-sehat-test-clients";
    public const string Password = "Passw0rd-test";
    public const string PhoneNumber = "920000000001";

    public static string NewSigningKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    private readonly WebApplicationFactory<Program> _factory;

    // Pass "" for issuer or audience to simulate a missing setting (an empty value overrides appsettings.Development.json).
    public CareTestApp(string? connectionString, string? signingKey = null, Action<IServiceCollection>? configureServices = null,
        string issuer = Issuer, string audience = Audience, string expiresMinutes = "60", TimeProvider? clock = null,
        IReadOnlyDictionary<string, string?>? settings = null)
    {
        SigningKey = signingKey ?? NewSigningKey();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development"); // Development applies migrations at start
            if (connectionString is not null) b.UseSetting("ConnectionStrings:care-db", connectionString);
            b.UseSetting("Jwt:SigningKey", SigningKey);
            b.UseSetting("Jwt:Issuer", issuer);
            b.UseSetting("Jwt:Audience", audience);
            b.UseSetting("Jwt:ExpiresMinutes", expiresMinutes);
            // The existing tests call login, signup and the other endpoints many times from one address: the limits are
            // off here, in one place. A test of the limiter itself passes its own numbers in `settings` (they win).
            foreach (var limit in new[] { "Login:PerMinute", "Signup:PerHour", "Writes:PerMinute", "Reads:PerMinute" })
                b.UseSetting("RateLimiting:" + limit, "0");
            foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) b.UseSetting(key, value);
            // Replaces the real clock. The login token is also issued by this clock, so a clock in the past needs a
            // long expiresMinutes, or the (real-time) token check would find the token already expired.
            if (clock is not null) b.ConfigureServices(services => services.AddSingleton(clock));
            if (configureServices is not null) b.ConfigureServices(configureServices);
        });
    }

    public string SigningKey { get; }

    public IServiceProvider Services => _factory.Services;

    public HttpClient CreateClient() => _factory.CreateClient();

    public static string UniqueEmail() => $"{Guid.NewGuid():N}@example.test";

    public static object SignupBody(string? email = null, string password = Password, string name = "Test Caregiver",
        string whatsappNumber = PhoneNumber) =>
        new { name, email = email ?? UniqueEmail(), password, whatsappNumber };

    public static async Task<string> SignupAndLoginAsync(HttpClient client, string? email = null)
    {
        email ??= UniqueEmail();
        (await client.PostAsJsonAsync("/auth/signup", SignupBody(email))).EnsureSuccessStatusCode();
        var login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        return (await login.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
    }

    public void Dispose() => _factory.Dispose();
}
