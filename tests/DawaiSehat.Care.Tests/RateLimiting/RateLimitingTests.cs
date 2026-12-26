using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Auth;
using DawaiSehat.Care.Tests.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DawaiSehat.Care.Tests.RateLimiting;

// Test plan: CA-148 to CA-160. Fast tests, no database: the limiter answers before an endpoint runs, and the requests
// that are counted are ones that fail early (an empty body on login, an unknown path for authenticated calls).
//
// About time: the built-in limiter cannot take a TimeProvider (it uses its own timer). So the one test that needs a window
// to pass replaces RateLimitWindowOverride with a 3 second window and waits 3.5 seconds. It first warms up the host with an
// unlimited request, so the slow first start cannot eat the window between its first two calls. The other tests never wait.
public class RateLimitingTests
{
    // The test server has no real client address. This header lets a test pick the connection address of a request.
    private const string FakeRemoteHeader = "X-Test-Remote";

    private sealed class FakeRemoteAddress : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue(FakeRemoteHeader, out var value))
                    context.Connection.RemoteIpAddress = IPAddress.Parse(value.ToString());
                return nextMiddleware();
            });
            next(app);
        };
    }

    private static CareTestApp Create(Dictionary<string, string?>? settings = null, TimeSpan? window = null)
    {
        settings ??= [];
        return new CareTestApp(connectionString: null, settings: settings, configureServices: services =>
        {
            services.AddSingleton<IStartupFilter, FakeRemoteAddress>();
            if (window is not null) services.AddSingleton(new RateLimitWindowOverride(window));
        });
    }

    private static Dictionary<string, string?> Limit(string name, int value, params (string, string?)[] more)
    {
        var settings = new Dictionary<string, string?> { ["RateLimiting:" + name] = value.ToString() };
        foreach (var (key, v) in more) settings[key] = v;
        return settings;
    }

    private static Task<HttpResponseMessage> Login(HttpClient client, string? fromIp = null, string? email = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
        {
            // Not a valid login body: the endpoint refuses it early (no database), but the limiter has counted it.
            Content = email is null ? new StringContent("") : JsonContent.Create(new { email }),
        };
        if (fromIp is not null) request.Headers.Add(FakeRemoteHeader, fromIp);
        return client.SendAsync(request);
    }

    private static HttpClient WithToken(CareTestApp app, Guid caregiverId)
    {
        var token = app.Services.GetRequiredService<JwtTokenFactory>()
            .Create(new Caregiver { Id = caregiverId, Email = "caregiver@example.test", Name = "Test" });
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        return client;
    }

    [Theory] // CA-161
    [InlineData("/auth/login/")]
    [InlineData("/AUTH/LOGIN")]
    [InlineData("/Auth/Login/")]
    public async Task Login_OtherSpellingsOfThePath_ShareTheSameLimit(string path)
    {
        using var app = Create(Limit("Login:PerMinute", 1));
        var client = app.CreateClient();

        await Login(client); // uses up the one call on the plain path
        var response = await client.PostAsync(path, new StringContent(""));

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "a trailing slash or other letter case must not escape the limit");
    }

    [Theory] // CA-162
    [InlineData("/auth/signup/")]
    [InlineData("/AUTH/SIGNUP")]
    public async Task Signup_OtherSpellingsOfThePath_ShareTheSameLimit(string path)
    {
        using var app = Create(Limit("Signup:PerHour", 1));
        var client = app.CreateClient();

        await client.PostAsync("/auth/signup", new StringContent(""));
        var response = await client.PostAsync(path, new StringContent(""));

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory] // CA-166
    [InlineData("203.0.113.9", "203.0.113.9")]
    [InlineData("::ffff:203.0.113.9", "203.0.113.9")]
    public void ClientKey_IPv4AndItsMappedFormAreTheSameClient(string address, string plain) =>
        RateLimitingSetup.ClientKey(IPAddress.Parse(address)).Should().Be(RateLimitingSetup.ClientKey(IPAddress.Parse(plain)))
            .And.Be("203.0.113.9");

    [Fact] // CA-167
    public void ClientKey_IPv6InTheSame64Network_IsOneClient_AndAnotherNetworkIsAnother()
    {
        var first = RateLimitingSetup.ClientKey(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:dddd"));
        var sameNetwork = RateLimitingSetup.ClientKey(IPAddress.Parse("2001:db8:1:2:1:2:3:4"));
        var otherNetwork = RateLimitingSetup.ClientKey(IPAddress.Parse("2001:db8:1:3:aaaa:bbbb:cccc:dddd"));

        sameNetwork.Should().Be(first);
        otherNetwork.Should().NotBe(first);
    }

    [Fact] // CA-168
    public void ClientKey_WithoutAnAddress_IsOneSharedBucket() =>
        RateLimitingSetup.ClientKey(null).Should().Be("unknown");

    [Fact] // CA-148
    public async Task Login_OverTheLimit_Gets429WithRetryAfter()
    {
        using var app = Create(Limit("Login:PerMinute", 2));
        var client = app.CreateClient();

        (await Login(client)).StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        (await Login(client)).StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        var third = await Login(client);

        third.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        third.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().BeGreaterThan(0);
        (await third.Content.ReadFromJsonAsync<Dictionary<string, string>>())!.Should().ContainKey("error");
    }

    [Fact] // CA-149
    public async Task Login_AfterTheWindowPasses_WorksAgain()
    {
        using var app = Create(Limit("Login:PerMinute", 1), window: TimeSpan.FromSeconds(3));
        var client = app.CreateClient();
        (await client.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK); // warm-up, not limited

        await Login(client); // the window of this caller starts here
        (await Login(client)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        await Task.Delay(TimeSpan.FromSeconds(3.5));

        (await Login(client)).StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact] // CA-150
    public async Task Login_AnotherIp_HasItsOwnBucket()
    {
        using var app = Create(Limit("Login:PerMinute", 1));
        var client = app.CreateClient();

        await Login(client, "203.0.113.10");
        (await Login(client, "203.0.113.10")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        (await Login(client, "203.0.113.11")).StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact] // CA-151
    public async Task Signup_HasItsOwnLimit()
    {
        using var app = Create(Limit("Signup:PerHour", 1));
        var client = app.CreateClient();

        await client.PostAsync("/auth/signup", new StringContent(""));
        var second = await client.PostAsync("/auth/signup", new StringContent(""));
        var login = await Login(client); // the login limit is off (0) in the test host

        second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        login.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact] // CA-152
    public async Task Writes_AnotherCaregiver_HasItsOwnBucket_AndReadsAreSeparate()
    {
        using var app = Create(Limit("Writes:PerMinute", 1, ("RateLimiting:Reads:PerMinute", "1")));
        var first = WithToken(app, Guid.NewGuid());
        var other = WithToken(app, Guid.NewGuid());

        await first.PostAsync("/nothing", new StringContent(""));
        var firstAgain = await first.PostAsync("/nothing", new StringContent(""));
        var otherWrite = await other.PostAsync("/nothing", new StringContent(""));
        var firstRead = await first.GetAsync("/nothing"); // reads have their own bucket

        firstAgain.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        otherWrite.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        firstRead.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        (await first.GetAsync("/nothing")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory] // CA-153
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Writes_PutAndDeleteAreCountedToo(string method)
    {
        using var app = Create(Limit("Writes:PerMinute", 1));
        var client = WithToken(app, Guid.NewGuid());

        await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/nothing"));
        var second = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/nothing"));

        second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact] // CA-154
    public async Task SpoofedForwardedFor_FromAnUntrustedSource_ChangesNothing()
    {
        using var app = Create(Limit("Login:PerMinute", 1)); // no ForwardedHeaders setting = trust nobody
        var client = app.CreateClient();

        Task<HttpResponseMessage> Send(string spoofed)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login") { Content = new StringContent("") };
            request.Headers.Add(FakeRemoteHeader, "203.0.113.50");
            request.Headers.Add("X-Forwarded-For", spoofed);
            return client.SendAsync(request);
        }

        await Send("198.51.100.1");
        var second = await Send("198.51.100.2"); // a "new" client address changes nothing

        second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact] // CA-155
    public async Task ForwardedFor_FromATrustedProxy_SeparatesTheClients()
    {
        using var app = Create(Limit("Login:PerMinute", 1, ("ForwardedHeaders:KnownProxies:0", "203.0.113.50")));
        var client = app.CreateClient();

        Task<HttpResponseMessage> Send(string proxy, string client1)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login") { Content = new StringContent("") };
            request.Headers.Add(FakeRemoteHeader, proxy);
            request.Headers.Add("X-Forwarded-For", client1);
            return client.SendAsync(request);
        }

        await Send("203.0.113.50", "198.51.100.1");
        var sameClient = await Send("203.0.113.50", "198.51.100.1");
        var otherClient = await Send("203.0.113.50", "198.51.100.2");
        var strangerHeader = await Send("203.0.113.99", "198.51.100.2"); // not the proxy: header ignored, own bucket by its address

        sameClient.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        otherClient.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        strangerHeader.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact] // CA-156
    public async Task LimitZero_SwitchesThatLimitOff()
    {
        using var app = Create(Limit("Login:PerMinute", 0));
        var client = app.CreateClient();

        for (var i = 0; i < 20; i++)
            (await Login(client)).StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Theory] // CA-157
    [InlineData("RateLimiting:Login:PerMinute")]
    [InlineData("RateLimiting:Signup:PerHour")]
    [InlineData("RateLimiting:Writes:PerMinute")]
    [InlineData("RateLimiting:Reads:PerMinute")]
    public void NegativeLimit_StopsTheStartWithAClearMessage(string setting)
    {
        using var app = Create(new Dictionary<string, string?> { [setting] = "-1" });

        var start = () => app.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage($"*{setting}*");
    }

    [Fact] // CA-158
    public void UnreadableProxyAddress_StopsTheStart()
    {
        using var app = Create(new Dictionary<string, string?> { ["ForwardedHeaders:KnownProxies:0"] = "not-an-address" });

        var start = () => app.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*ForwardedHeaders:KnownProxies*");
    }

    [Fact] // CA-159
    public async Task HealthAndUnauthenticatedCalls_AreNeverLimited()
    {
        using var app = Create(new Dictionary<string, string?>
        {
            ["RateLimiting:Writes:PerMinute"] = "1",
            ["RateLimiting:Reads:PerMinute"] = "1",
        });
        var client = app.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            (await client.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PostAsync("/patients", new StringContent(""))).StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }
        // An authenticated caller of /health is not limited either.
        var withToken = WithToken(app, Guid.NewGuid());
        for (var i = 0; i < 3; i++)
            (await withToken.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact] // CA-163
    public async Task LimitedAnswer_ForAnAllowedOrigin_StillCarriesTheCorsHeader()
    {
        const string dashboard = "http://localhost:5173";
        using var app = Create(Limit("Login:PerMinute", 1, ("Cors:AllowedOrigins:0", dashboard)));
        var client = app.CreateClient();

        Task<HttpResponseMessage> Send()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login") { Content = new StringContent("") };
            request.Headers.Add("Origin", dashboard);
            return client.SendAsync(request);
        }

        await Send();
        var limited = await Send();

        // Without it the browser hides the 429 and the dashboard could not show its message.
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.GetValues("Access-Control-Allow-Origin").Should().ContainSingle().Which.Should().Be(dashboard);
    }

    [Fact] // CA-164
    public async Task Preflight_IsNeverLimited()
    {
        const string dashboard = "http://localhost:5173";
        using var app = Create(Limit("Login:PerMinute", 1, ("Cors:AllowedOrigins:0", dashboard)));
        var client = app.CreateClient();
        await Login(client);
        (await Login(client)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests); // the login bucket is now empty

        for (var i = 0; i < 5; i++)
        {
            var preflight = new HttpRequestMessage(HttpMethod.Options, "/auth/login");
            preflight.Headers.Add("Origin", dashboard);
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            preflight.Headers.Add("Access-Control-Request-Headers", "content-type");
            (await client.SendAsync(preflight)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
    }

    [Fact] // CA-165
    public async Task SeveralForwardedForEntries_FromATrustedProxy_UseOnlyTheLastOne()
    {
        using var app = Create(Limit("Login:PerMinute", 1, ("ForwardedHeaders:KnownProxies:0", "203.0.113.50")));
        var client = app.CreateClient();

        Task<HttpResponseMessage> Send(string forwardedFor)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login") { Content = new StringContent("") };
            request.Headers.Add(FakeRemoteHeader, "203.0.113.50");
            request.Headers.Add("X-Forwarded-For", forwardedFor);
            return client.SendAsync(request);
        }

        // The last entry is the one our proxy added (the real client). The first ones were written by the client itself.
        await Send("1.1.1.1, 198.51.100.7");
        var sameClientNewFakes = await Send("2.2.2.2, 198.51.100.7");
        var otherClient = await Send("1.1.1.1, 198.51.100.8");

        sameClientNewFakes.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        otherClient.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact] // CA-160
    public async Task TheLimitAnswer_DoesNotRepeatTheSubmittedEmail()
    {
        using var app = Create(Limit("Login:PerMinute", 1));
        var client = app.CreateClient();
        var email = "secret.person@example.test";

        await Login(client, email: email);
        var limited = await Login(client, email: email);
        var body = await limited.Content.ReadAsStringAsync();

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        body.Should().NotContain("secret.person").And.NotContain("example.test");
        string.Join(";", limited.Headers.Select(h => string.Join(",", h.Value))).Should().NotContain("secret.person");
    }
}
