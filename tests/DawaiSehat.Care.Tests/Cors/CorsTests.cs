using System.Net;
using System.Net.Http.Headers;
using DawaiSehat.Care.Tests.Auth;
using FluentAssertions;

namespace DawaiSehat.Care.Tests.Cors;

// Test plan: CA-100 to CA-104. Fast tests: no database is needed, a preflight never reaches an endpoint.
public class CorsTests
{
    private const string Dashboard = "http://localhost:5173";
    private const string Stranger = "http://evil.example.test";

    private static CareTestApp Create(params string[] origins) =>
        new(connectionString: null, settings: Origins(origins));

    // "" overrides the Development file's entry, so an empty list really means empty.
    private static Dictionary<string, string?> Origins(string[] origins) =>
        origins.Length == 0
            ? new() { ["Cors:AllowedOrigins:0"] = "" }
            : origins.Select((origin, i) => ("Cors:AllowedOrigins:" + i, (string?)origin)).ToDictionary();

    private static HttpRequestMessage Preflight(string origin, string method = "POST", string headers = "authorization,content-type")
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "/patients");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", headers);
        return request;
    }

    [Fact] // CA-100
    public async Task Preflight_FromAllowedOrigin_GetsTheCorsHeaders()
    {
        using var app = Create(Dashboard);

        var response = await app.CreateClient().SendAsync(Preflight(Dashboard));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        response.Headers.GetValues("Access-Control-Allow-Origin").Should().ContainSingle().Which.Should().Be(Dashboard);
        string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers")).ToLowerInvariant()
            .Should().Contain("authorization").And.Contain("content-type");
        string.Join(",", response.Headers.GetValues("Access-Control-Allow-Methods")).Should().Contain("DELETE").And.Contain("PUT");
        response.Headers.Contains("Access-Control-Allow-Credentials").Should().BeFalse();
    }

    [Fact] // CA-101
    public async Task Preflight_FromOtherOrigin_GetsNoCorsHeaders()
    {
        using var app = Create(Dashboard);

        var response = await app.CreateClient().SendAsync(Preflight(Stranger));

        response.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
    }

    [Fact] // CA-102
    public async Task EmptyConfig_AddsNoCorsHeaders()
    {
        using var app = Create();

        var response = await app.CreateClient().SendAsync(Preflight(Dashboard));

        response.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
        response.Headers.Contains("Access-Control-Allow-Methods").Should().BeFalse();
    }

    [Fact] // CA-103
    public async Task Preflight_ForAMethodOrHeaderNotAllowed_IsNotListedInAllowHeaders()
    {
        using var app = Create(Dashboard);

        var put = await app.CreateClient().SendAsync(Preflight(Dashboard, method: "PATCH"));
        var header = await app.CreateClient().SendAsync(Preflight(Dashboard, headers: "x-secret"));

        // The browser enforces Allow-Methods and Allow-Headers, so the lists must not contain what we did not allow.
        put.Headers.TryGetValues("Access-Control-Allow-Methods", out var allowedMethods).Should().BeTrue("the preflight answer must list the allowed methods");
        string.Join(",", allowedMethods!).Should().NotContain("PATCH");
        header.Headers.TryGetValues("Access-Control-Allow-Headers", out var allowedHeaders).Should().BeTrue("the preflight answer must list the allowed headers");
        string.Join(",", allowedHeaders!).ToLowerInvariant().Should().NotContain("x-secret");
    }

    [Fact] // CA-104
    public void Start_WithWildcardOrigin_IsRefusedWithAClearMessage()
    {
        using var app = Create("*");

        var start = () => app.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*Cors:AllowedOrigins*");
    }
}
