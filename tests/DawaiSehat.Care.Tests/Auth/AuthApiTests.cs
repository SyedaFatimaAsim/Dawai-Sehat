using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Auth;
using DawaiSehat.Care.Tests.Integration;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DawaiSehat.Care.Tests.Auth;

// Test plan: CA-01, CA-02, CA-03, CA-11, CA-12, CA-13, CA-15, CA-16, CA-18, CA-19, CA-21 to CA-24.
// Real PostgreSQL via Testcontainers (Docker must be running); every test class instance gets its own database.
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class AuthApiTests(PostgresFixture postgres) : IAsyncLifetime, IDisposable
{
    private CareTestApp _app = null!;
    private HttpClient _client = null!;
    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await postgres.CreateEmptyDatabaseAsync();
        _app = new CareTestApp(_connectionString);
        _client = _app.CreateClient();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _app.Dispose();

    private Task<HttpResponseMessage> Login(string email, string password) =>
        _client.PostAsJsonAsync("/auth/login", new { email, password });

    private Task<HttpResponseMessage> Me(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    [Fact] // CA-01
    public async Task Signup_ThenLogin_Returns201ThenTokenWithExpiry()
    {
        var email = CareTestApp.UniqueEmail();

        var signup = await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email));
        var login = await Login(email, CareTestApp.Password);

        signup.StatusCode.Should().Be(HttpStatusCode.Created);
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
        body.AccessToken.Should().NotBeNullOrWhiteSpace();
        body.ExpiresAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(60), TimeSpan.FromMinutes(2));
    }

    [Fact] // CA-01: email is case-insensitive at login
    public async Task Login_EmailInDifferentCase_Works()
    {
        var email = CareTestApp.UniqueEmail();
        await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email));

        var login = await Login(email.ToUpperInvariant(), CareTestApp.Password);

        login.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact] // CA-02
    public async Task Login_WrongPassword_Returns401()
    {
        var email = CareTestApp.UniqueEmail();
        await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email));

        var login = await Login(email, "WrongPassw0rd");

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-03
    public async Task Me_WithoutToken_Returns401()
    {
        var response = await _client.GetAsync("/me");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-03
    public async Task Me_WithToken_Returns200AndOwnName()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);

        var response = await Me(token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Test Caregiver");
    }

    [Fact] // CA-11
    public async Task Signup_DuplicateEmailInAnyCase_Returns409()
    {
        var email = CareTestApp.UniqueEmail();
        await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email));

        var again = await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email.ToUpperInvariant()));

        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Theory] // CA-12
    [InlineData("short1")]       // under 8 characters
    [InlineData("nodigitshere")] // no digit
    public async Task Signup_WeakPassword_Returns400WithPasswordError(string password)
    {
        var response = await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(password: password));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("password");
    }

    [Fact] // CA-12
    public async Task Signup_EmptyName_Returns400WithNameError()
    {
        var response = await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(name: "  "));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("name");
    }

    [Fact] // CA-12
    public async Task Signup_InvalidEmail_Returns400()
    {
        var response = await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email: "not-an-email"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory] // CA-13
    [InlineData("0300-123")]
    [InlineData("03001234567")]
    [InlineData("")]
    public async Task Signup_BadPhoneNumber_Returns400WithFieldError(string number)
    {
        var response = await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(whatsappNumber: number));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("whatsappNumber");
    }

    [Fact] // CA-16
    public async Task Login_UnknownEmailAndWrongPassword_GiveTheSameResponse()
    {
        var email = CareTestApp.UniqueEmail();
        await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email));

        var unknown = await Login(CareTestApp.UniqueEmail(), CareTestApp.Password);
        var wrongPassword = await Login(email, "WrongPassw0rd");

        unknown.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongPassword.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await unknown.Content.ReadAsStringAsync()).Should().Be(await wrongPassword.Content.ReadAsStringAsync());
    }

    [Fact] // CA-18
    public async Task Login_FiveWrongPasswords_LocksAccountEvenForTheRightPassword()
    {
        var email = CareTestApp.UniqueEmail();
        await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email));

        for (var i = 0; i < 5; i++)
            (await Login(email, "WrongPassw0rd")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var withRightPassword = await Login(email, CareTestApp.Password);

        withRightPassword.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-18
    public async Task Login_FourWrongPasswordsThenRightOne_StillWorks()
    {
        var email = CareTestApp.UniqueEmail();
        await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email));

        for (var i = 0; i < 4; i++) await Login(email, "WrongPassw0rd");
        var withRightPassword = await Login(email, CareTestApp.Password);

        withRightPassword.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact] // CA-15
    public async Task Me_TamperedToken_Returns401()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var parts = token.Split('.');
        // Change the FIRST character of the signature (the last character can hold unused bits, so changing
        // it may not change the signature at all).
        var flipped = (parts[2][0] == 'A' ? 'B' : 'A') + parts[2][1..];
        var tampered = $"{parts[0]}.{parts[1]}.{flipped}";

        (await Me(tampered)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-24
    public async Task Me_TokenForAnotherAudience_Returns401()
    {
        var wrongAudience = CreateToken(audience: "someone-else", algorithm: SecurityAlgorithms.HmacSha256);

        (await Me(wrongAudience)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-24: right key, right issuer and audience, but an algorithm we do not accept
    public async Task Me_TokenSignedWithHs512_Returns401()
    {
        var hs512 = CreateToken(audience: CareTestApp.Audience, algorithm: SecurityAlgorithms.HmacSha512);

        (await Me(hs512)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-24: the classic "alg: none" attack, a token with no signature at all
    public async Task Me_UnsignedTokenWithAlgNone_Returns401()
    {
        static string B64(string json) => Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(json);
        var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var header = B64("""{"alg":"none","typ":"JWT"}""");
        var payload = B64($$"""{"sub":"{{Guid.NewGuid()}}","iss":"{{CareTestApp.Issuer}}","aud":"{{CareTestApp.Audience}}","exp":{{exp}}}""");

        (await Me($"{header}.{payload}.")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-22: with the default 5 minute skew this token (expired 2 minutes ago) would still be accepted
    public async Task Me_TokenExpiredTwoMinutesAgo_Returns401()
    {
        var options = Options.Create(new JwtOptions
        {
            SigningKey = _app.SigningKey,
            Issuer = CareTestApp.Issuer,
            Audience = CareTestApp.Audience,
            ExpiresMinutes = 60,
        });
        var issuedSixtyTwoMinutesAgo = new PastClock(DateTimeOffset.UtcNow.AddMinutes(-62));
        var token = new JwtTokenFactory(options, issuedSixtyTwoMinutesAgo).Create(new Caregiver { Id = Guid.NewGuid(), Email = "x@example.test" });

        (await Me(token.Value)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // A valid-looking token (right key, issuer, lifetime) so a test can change just one thing.
    private string CreateToken(string audience, string algorithm)
    {
        var key = JwtTokenFactory.SigningKey(new JwtOptions { SigningKey = _app.SigningKey });
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString())]),
            Issuer = CareTestApp.Issuer,
            Audience = audience,
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(key, algorithm),
        });
    }

    [Fact] // CA-21
    public async Task Signup_SameEmailAtTheSameTime_OneCreatedOneConflictNeverServerError()
    {
        var email = CareTestApp.UniqueEmail();

        var responses = await Task.WhenAll(
            _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email)),
            _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email)));

        responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Created, HttpStatusCode.Conflict]);
    }

    [Theory] // CA-23
    [InlineData("password")]
    [InlineData("email")]
    [InlineData("name")]
    public async Task Signup_FieldTooLong_Returns400(string field)
    {
        var response = await _client.PostAsJsonAsync("/auth/signup", field switch
        {
            "password" => CareTestApp.SignupBody(password: new string('a', 128) + "1"),
            "email" => CareTestApp.SignupBody(email: new string('a', 250) + "@example.test"),
            _ => CareTestApp.SignupBody(name: new string('n', 101)),
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(field);
    }

    [Fact] // CA-23: exactly at the limits is fine
    public async Task Signup_FieldsAtTheLimit_Returns201()
    {
        var email = new string('a', 254 - "@example.test".Length) + "@example.test";
        var password = new string('a', 127) + "1";

        var response = await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email, password, name: new string('n', 100)));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact] // CA-23
    public async Task Login_PasswordOrEmailTooLong_Returns401LikeAnyFailedLogin()
    {
        var failed = await Login(CareTestApp.UniqueEmail(), "WrongPassw0rd");
        var longPassword = await Login(CareTestApp.UniqueEmail(), new string('a', 129));
        var longEmail = await Login(new string('a', 250) + "@example.test", CareTestApp.Password);

        longPassword.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        longEmail.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await longPassword.Content.ReadAsStringAsync()).Should().Be(await failed.Content.ReadAsStringAsync());
        (await longEmail.Content.ReadAsStringAsync()).Should().Be(await failed.Content.ReadAsStringAsync());
    }

    [Fact] // CA-15
    public async Task Me_ExpiredToken_Returns401()
    {
        await CareTestApp.SignupAndLoginAsync(_client);
        var options = Options.Create(new JwtOptions
        {
            SigningKey = _app.SigningKey,
            Issuer = CareTestApp.Issuer,
            Audience = CareTestApp.Audience,
            ExpiresMinutes = 60,
        });
        var threeHoursAgo = new PastClock(DateTimeOffset.UtcNow.AddHours(-3));
        var expired = new JwtTokenFactory(options, threeHoursAgo).Create(new Caregiver { Id = Guid.NewGuid(), Email = "x@example.test" });

        (await Me(expired.Value)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-15
    public async Task Me_TokenFromAnotherIssuer_Returns401()
    {
        var options = Options.Create(new JwtOptions
        {
            SigningKey = _app.SigningKey,
            Issuer = "someone-else",
            Audience = CareTestApp.Audience,
            ExpiresMinutes = 60,
        });
        var foreign = new JwtTokenFactory(options, TimeProvider.System).Create(new Caregiver { Id = Guid.NewGuid(), Email = "x@example.test" });

        (await Me(foreign.Value)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-19
    public async Task Signup_StoresPasswordHashedNotPlain()
    {
        var email = CareTestApp.UniqueEmail();
        await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody(email));

        await using var db = PostgresFixture.CreateContext(_connectionString);
        var saved = await db.Users.SingleAsync(u => u.Email == email);

        saved.PasswordHash.Should().NotBeNullOrEmpty().And.NotContain(CareTestApp.Password);
        saved.Name.Should().Be("Test Caregiver");
        saved.WhatsappNumber.Should().Be(CareTestApp.PhoneNumber);
    }

    [Fact] // CA-19: nothing sensitive in the response bodies
    public async Task Signup_ResponseDoesNotEchoPasswordOrHash()
    {
        var response = await _client.PostAsJsonAsync("/auth/signup", CareTestApp.SignupBody());

        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        json.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("id");
    }

    private sealed class PastClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
