using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using DawaiSehat.Care.Tests.Auth;
using DawaiSehat.Care.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DawaiSehat.Care.Tests.Patients;

// Test plan: CA-04, CA-05, CA-06, CA-09, CA-26 to CA-29, CA-32 to CA-37.
// Real PostgreSQL via Testcontainers (Docker must be running); every test class instance gets its own database.
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class PatientApiTests(PostgresFixture postgres) : IAsyncLifetime, IDisposable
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

    // 92 followed by 10 random digits: a fake number, unique per call.
    private static string NewNumber() => "92" + Random.Shared.NextInt64(1_000_000_000, 9_999_999_999);

    private static object PatientBody(string? number = null, string name = "Test Patient", string language = "ur", string? timeZone = null) =>
        timeZone is null
            ? new { name, whatsappNumber = number ?? NewNumber(), language }
            : new { name, whatsappNumber = number ?? NewNumber(), language, timeZone };

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> Post(string token, object body) => Send(HttpMethod.Post, "/patients", token, body);

    private async Task<Guid> CreatePatient(string token, string? number = null, string name = "Test Patient")
    {
        var response = await Post(token, PatientBody(number, name));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await ReadId(response);
    }

    private static async Task<Guid> ReadId(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

    private async Task<Guid> CaregiverId(string token)
    {
        var me = await Send(HttpMethod.Get, "/me", token);
        return (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [Fact] // CA-04
    public async Task Create_ValidPatient_Returns201AndSavesRowOwnedByTheTokenCaregiver()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();

        var response = await Post(token, PatientBody(number, name: "  Test Patient  "));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = await ReadId(response);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var saved = await db.Patients.SingleAsync(p => p.Id == id);
        saved.CaregiverId.Should().Be(await CaregiverId(token));
        saved.Name.Should().Be("Test Patient");
        saved.WhatsappNumber.Should().Be(number);
        saved.Language.Should().Be("ur");
        saved.TimeZone.Should().Be("Asia/Karachi");
        saved.IsActive.Should().BeTrue();
        saved.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        saved.CreatedAt.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact] // CA-04
    public async Task Create_ClientSendsCaregiverIdAndIsActive_BothAreIgnored()
    {
        var tokenA = await CareTestApp.SignupAndLoginAsync(_client);
        var tokenB = await CareTestApp.SignupAndLoginAsync(_client);
        var caregiverB = await CaregiverId(tokenB);

        var response = await Post(tokenA, new
        {
            name = "Test Patient",
            whatsappNumber = NewNumber(),
            language = "en",
            caregiverId = caregiverB,
            isActive = false,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = await ReadId(response);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var saved = await db.Patients.SingleAsync(p => p.Id == id);
        saved.CaregiverId.Should().Be(await CaregiverId(tokenA)).And.NotBe(caregiverB);
        saved.IsActive.Should().BeTrue();
    }

    [Fact] // CA-04
    public async Task Create_WithOwnTimeZone_SavesIt()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);

        var response = await Post(token, PatientBody(timeZone: "Europe/London"));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Patients.SingleAsync()).TimeZone.Should().Be("Europe/London");
    }

    [Theory] // CA-05
    [InlineData("0300-123")]
    [InlineData("+923001234567")]
    [InlineData("92300123456")]
    [InlineData("923001234567\n")]
    public async Task Create_BadNumber_Returns400WithFieldErrorAndSavesNothing(string number)
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);

        var response = await Post(token, PatientBody(number));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("whatsappNumber");
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Patients.CountAsync()).Should().Be(0);
    }

    [Fact] // CA-06
    public async Task Create_SameNumberTwiceBySameCaregiver_SecondIs409()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();
        await CreatePatient(token, number);

        var again = await Post(token, PatientBody(number));

        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact] // CA-06: unique across ALL patients, not per caregiver
    public async Task Create_NumberUsedByAnotherCaregiversPatient_Is409()
    {
        var tokenA = await CareTestApp.SignupAndLoginAsync(_client);
        var tokenB = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();
        await CreatePatient(tokenA, number);

        var response = await Post(tokenB, PatientBody(number));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact] // CA-27
    public async Task Create_SameNumberAtTheSameTime_OneCreatedTheRestConflictNeverServerError()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();

        // Start gate: every request is built and waiting, then all are released together, so they really overlap
        // (Task.WhenAll alone would start them one after the other).
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 5).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            return await Post(token, PatientBody(number));
        })).ToList();
        await Task.Delay(200); // let all five reach the gate
        gate.SetResult();
        var responses = await Task.WhenAll(requests);

        responses.Select(r => r.StatusCode).Should().BeEquivalentTo(
            [HttpStatusCode.Created, HttpStatusCode.Conflict, HttpStatusCode.Conflict, HttpStatusCode.Conflict, HttpStatusCode.Conflict]);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Patients.CountAsync(p => p.WhatsappNumber == number)).Should().Be(1);
    }

    [Fact] // CA-09
    public async Task Get_AnotherCaregiversPatient_Is404WithTheSameBodyAsAMissingPatient()
    {
        var tokenA = await CareTestApp.SignupAndLoginAsync(_client);
        var tokenB = await CareTestApp.SignupAndLoginAsync(_client);
        var patientOfA = await CreatePatient(tokenA);

        var others = await Send(HttpMethod.Get, $"/patients/{patientOfA}", tokenB);
        var missing = await Send(HttpMethod.Get, $"/patients/{Guid.NewGuid()}", tokenB);

        others.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        others.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        missing.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        var othersBody = await others.Content.ReadAsStringAsync();
        othersBody.Should().Contain("Patient not found.");
        othersBody.Should().Be(await missing.Content.ReadAsStringAsync());
    }

    [Fact] // CA-09
    public async Task List_DoesNotShowAnotherCaregiversPatients()
    {
        var tokenA = await CareTestApp.SignupAndLoginAsync(_client);
        var tokenB = await CareTestApp.SignupAndLoginAsync(_client);
        var patientOfA = await CreatePatient(tokenA);
        var patientOfB = await CreatePatient(tokenB);

        var listForB = await Send(HttpMethod.Get, "/patients", tokenB);

        var ids = (await listForB.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Select(p => p.GetProperty("id").GetGuid());
        ids.Should().Equal(patientOfB).And.NotContain(patientOfA);
    }

    [Fact] // CA-28
    public async Task Get_OwnPatient_Returns200WithItsFields()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();
        var id = await CreatePatient(token, number, "Test Patient");

        var response = await Send(HttpMethod.Get, $"/patients/{id}", token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("id").GetGuid().Should().Be(id);
        body.GetProperty("name").GetString().Should().Be("Test Patient");
        body.GetProperty("whatsappNumber").GetString().Should().Be(number);
        body.GetProperty("language").GetString().Should().Be("ur");
        body.GetProperty("timeZone").GetString().Should().Be("Asia/Karachi");
        body.GetProperty("isActive").GetBoolean().Should().BeTrue();
    }

    [Fact] // CA-28
    public async Task List_ReturnsOnlyOwnPatientsNewestFirst()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var first = await CreatePatient(token);
        await Task.Delay(20); // CreatedAt differs, so the order is certain
        var second = await CreatePatient(token);
        await Task.Delay(20);
        var third = await CreatePatient(token);

        var response = await Send(HttpMethod.Get, "/patients", token);

        var ids = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Select(p => p.GetProperty("id").GetGuid());
        ids.Should().Equal(third, second, first);
    }

    [Fact] // CA-29
    public async Task Patients_WithoutToken_Return401()
    {
        (await Send(HttpMethod.Post, "/patients", token: null, PatientBody())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Send(HttpMethod.Get, "/patients", token: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Send(HttpMethod.Get, $"/patients/{Guid.NewGuid()}", token: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-26
    public async Task Create_BadLanguageTimeZoneOrName_Returns400WithFieldErrors()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);

        var badLanguage = await Post(token, PatientBody(language: "fr"));
        var badTimeZone = await Post(token, PatientBody(timeZone: "Not/AZone"));
        var emptyName = await Post(token, PatientBody(name: "  "));
        var longName = await Post(token, PatientBody(name: new string('n', 101)));

        badLanguage.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badLanguage.Content.ReadAsStringAsync()).Should().Contain("language");
        badTimeZone.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badTimeZone.Content.ReadAsStringAsync()).Should().Contain("timeZone");
        emptyName.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await emptyName.Content.ReadAsStringAsync()).Should().Contain("name");
        longName.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // A validly signed token whose sub is missing or not a Guid is refused, not treated as "some caregiver".
    private string SignedToken(params Claim[] claims) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = CareTestApp.Issuer,
            Audience = CareTestApp.Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_app.SigningKey)), SecurityAlgorithms.HmacSha256),
        });

    [Fact] // CA-29
    public async Task Patients_ValidlySignedTokenWithoutSubOrWithBadSub_Return401()
    {
        var noSub = SignedToken(new Claim("email", "someone@example.test"));
        var badSub = SignedToken(new Claim("sub", "not-a-guid"));

        (await Send(HttpMethod.Get, "/patients", noSub)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Send(HttpMethod.Get, "/patients", badSub)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Post(noSub, PatientBody())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-35
    public async Task Create_CaregiverDeletedButTokenStillValid_Returns401()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var caregiverId = await CaregiverId(token);
        await using (var db = PostgresFixture.CreateContext(_connectionString))
            await db.Database.ExecuteSqlRawAsync("DELETE FROM caregivers WHERE id = {0}", caregiverId);

        var response = await Post(token, PatientBody());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await using var check = PostgresFixture.CreateContext(_connectionString);
        (await check.Patients.CountAsync()).Should().Be(0);
    }

    [Theory] // CA-32
    [InlineData("۳")] // Urdu-script digit three
    [InlineData("٣")] // Arabic-Indic digit three
    public async Task Create_NumberWithNonAsciiDigits_Returns400AndSavesNothing(string digit)
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);

        var response = await Post(token, PatientBody("92" + string.Concat(Enumerable.Repeat(digit, 10))));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("whatsappNumber");
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Patients.CountAsync()).Should().Be(0);
    }

    [Theory] // CA-32: signup uses the same PhoneNumber rule
    [InlineData("۳")]
    [InlineData("٣")]
    public async Task Signup_NumberWithNonAsciiDigits_Returns400(string digit)
    {
        var body = CareTestApp.SignupBody(whatsappNumber: "92" + string.Concat(Enumerable.Repeat(digit, 10)));

        var response = await _client.PostAsJsonAsync("/auth/signup", body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("whatsappNumber");
    }

    [Theory] // CA-33
    [InlineData("Pakistan Standard Time")] // Windows id: resolves on Windows only
    [InlineData("PKT")]
    public async Task Create_WindowsStyleTimeZoneId_Returns400(string timeZone)
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);

        var response = await Post(token, PatientBody(timeZone: timeZone));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("timeZone");
    }

    [Fact] // CA-34
    public async Task Create_NameWithNewlineOrTab_Returns400()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);

        var newline = await Post(token, PatientBody(name: "Test\nPatient"));
        var tab = await Post(token, PatientBody(name: "Test\tPatient"));

        newline.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await newline.Content.ReadAsStringAsync()).Should().Contain("name");
        tab.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact] // CA-36
    public async Task Create_ValidPatient_ReturnsLocationHeaderOfTheNewPatient()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);

        var response = await Post(token, PatientBody());

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = await ReadId(response);
        response.Headers.Location!.OriginalString.Should().Be($"/patients/{id}");
        (await Send(HttpMethod.Get, response.Headers.Location.OriginalString, token)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact] // CA-37
    public async Task Create_DuplicateNumber_Returns409WithoutLoggingAnError()
    {
        var logs = new ErrorLogCapture();
        using var app = new CareTestApp(_connectionString, configureServices: s => s.AddLogging(b => b.AddProvider(logs)));
        var client = app.CreateClient();
        var token = await CareTestApp.SignupAndLoginAsync(client);
        var number = NewNumber();
        var body = PatientBody(number);
        var first = new HttpRequestMessage(HttpMethod.Post, "/patients") { Content = JsonContent.Create(body) };
        first.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await client.SendAsync(first)).StatusCode.Should().Be(HttpStatusCode.Created);
        var second = new HttpRequestMessage(HttpMethod.Post, "/patients") { Content = JsonContent.Create(body) };
        second.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        (await client.SendAsync(second)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        logs.ErrorCategories.Should().NotContain(c => c.StartsWith("Microsoft.EntityFrameworkCore"));
    }

    // Remembers the category of every Error or Critical log line (never the message, which could hold private data).
    private sealed class ErrorLogCapture : ILoggerProvider
    {
        public ConcurrentBag<string> ErrorCategories { get; } = [];
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, ErrorCategories);
        public void Dispose() { }

        private sealed class CaptureLogger(string category, ConcurrentBag<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Error) sink.Add(category);
            }
        }
    }
}
