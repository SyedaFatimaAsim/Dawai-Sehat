using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Tests.Auth;
using DawaiSehat.Care.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Tests.Alerts;

// Test plan: CA-76 to CA-81. Real PostgreSQL (Docker must be running); every test class instance gets its own database.
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class AlertApiTests(PostgresFixture postgres) : IAsyncLifetime, IDisposable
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

    private static string NewNumber() => "92" + Random.Shared.NextInt64(1_000_000_000, 9_999_999_999);

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string? token)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private async Task<(string Token, Guid CaregiverId, Guid PatientId)> NewCaregiverWithPatientAsync()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var me = await Send(HttpMethod.Get, "/me", token);
        var caregiverId = (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var request = new HttpRequestMessage(HttpMethod.Post, "/patients")
        {
            Content = JsonContent.Create(new { name = "Test Patient", whatsappNumber = NewNumber(), language = "ur" }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var created = await _client.SendAsync(request);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var patientId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        return (token, caregiverId, patientId);
    }

    private async Task<Guid> AddAlertAsync(Guid caregiverId, Guid patientId, DateTimeOffset createdAt,
        string type = AlertType.Unwell, DateTimeOffset? seenAt = null)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var alert = new CaregiverAlert
        {
            Id = Guid.NewGuid(), SourceEventId = Guid.NewGuid(), CaregiverId = caregiverId, PatientId = patientId,
            Type = type, CreatedAt = createdAt, SeenAt = seenAt,
            DoseId = type == AlertType.Missed ? Guid.NewGuid() : null,
            ScheduledAt = type == AlertType.Missed ? createdAt : null,
            Medicines = type == AlertType.Missed ? "Panadol" : null,
        };
        db.CaregiverAlerts.Add(alert);
        await db.SaveChangesAsync();
        return alert.Id;
    }

    private async Task<List<JsonElement>> ListAsync(string token, string query = "")
    {
        var response = await Send(HttpMethod.Get, "/alerts" + query, token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<List<JsonElement>>())!;
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);

    [Fact] // CA-76
    public async Task List_ReturnsOnlyTheCallersAlerts_NewestFirst()
    {
        var (tokenA, caregiverA, patientA) = await NewCaregiverWithPatientAsync();
        var (tokenB, caregiverB, patientB) = await NewCaregiverWithPatientAsync();
        var older = await AddAlertAsync(caregiverA, patientA, T0);
        var newer = await AddAlertAsync(caregiverA, patientA, T0.AddHours(1), AlertType.Missed);
        await AddAlertAsync(caregiverB, patientB, T0.AddHours(2));

        var alerts = await ListAsync(tokenA);

        alerts.Select(a => a.GetProperty("id").GetGuid()).Should().Equal(newer, older);
        alerts[0].GetProperty("type").GetString().Should().Be("Missed");
        alerts[0].GetProperty("patientName").GetString().Should().Be("Test Patient");
        alerts[0].GetProperty("medicines").GetString().Should().Be("Panadol");
        (await ListAsync(tokenB)).Should().HaveCount(1);
    }

    [Fact] // CA-77
    public async Task List_UnseenOnly_AndTake_AreApplied_AndTakeIsCappedAt100()
    {
        var (token, caregiverId, patientId) = await NewCaregiverWithPatientAsync();
        for (var i = 0; i < 3; i++) await AddAlertAsync(caregiverId, patientId, T0.AddMinutes(i));
        await AddAlertAsync(caregiverId, patientId, T0.AddMinutes(10), seenAt: T0.AddMinutes(11));

        (await ListAsync(token)).Should().HaveCount(4);
        (await ListAsync(token, "?unseenOnly=true")).Should().HaveCount(3);
        (await ListAsync(token, "?take=2")).Should().HaveCount(2);
        (await ListAsync(token, "?take=0")).Should().HaveCount(1);       // at least one
        (await ListAsync(token, "?take=100000")).Should().HaveCount(4);  // capped, not an error
    }

    [Fact] // CA-78
    public async Task Seen_SetsSeenAtOnce_AndSecondCallKeepsTheFirstTime()
    {
        var (token, caregiverId, patientId) = await NewCaregiverWithPatientAsync();
        var id = await AddAlertAsync(caregiverId, patientId, T0);

        var first = await Send(HttpMethod.Post, $"/alerts/{id}/seen", token);
        await using var db1 = PostgresFixture.CreateContext(_connectionString);
        var firstSeenAt = (await db1.CaregiverAlerts.SingleAsync()).SeenAt;
        await Task.Delay(50);
        var second = await Send(HttpMethod.Post, $"/alerts/{id}/seen", token);

        first.StatusCode.Should().Be(HttpStatusCode.NoContent);
        second.StatusCode.Should().Be(HttpStatusCode.NoContent);
        firstSeenAt.Should().NotBeNull();
        await using var db2 = PostgresFixture.CreateContext(_connectionString);
        (await db2.CaregiverAlerts.SingleAsync()).SeenAt.Should().Be(firstSeenAt);
        (await ListAsync(token, "?unseenOnly=true")).Should().BeEmpty();
    }

    [Fact] // CA-79
    public async Task Seen_ForeignOrMissingAlert_Returns404_AndDoesNotChangeTheForeignAlert()
    {
        var (tokenA, caregiverA, patientA) = await NewCaregiverWithPatientAsync();
        var (tokenB, _, _) = await NewCaregiverWithPatientAsync();
        var id = await AddAlertAsync(caregiverA, patientA, T0);

        var foreign = await Send(HttpMethod.Post, $"/alerts/{id}/seen", tokenB);
        var missing = await Send(HttpMethod.Post, $"/alerts/{Guid.NewGuid()}/seen", tokenA);

        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.Content.ReadAsStringAsync()).Should().Be(await missing.Content.ReadAsStringAsync()); // same answer
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.CaregiverAlerts.SingleAsync()).SeenAt.Should().BeNull();
    }

    [Theory] // CA-80
    [InlineData("GET", "/alerts")]
    [InlineData("POST", "/alerts/00000000-0000-0000-0000-000000000001/seen")]
    public async Task Alerts_WithoutToken_Return401(string method, string url)
    {
        var response = await Send(new HttpMethod(method), url, token: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-81
    public async Task List_NeverShowsPhoneNumbers()
    {
        var (token, caregiverId, patientId) = await NewCaregiverWithPatientAsync();
        await AddAlertAsync(caregiverId, patientId, T0, AlertType.Missed);

        var response = await Send(HttpMethod.Get, "/alerts", token);

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("whatsappNumber").And.NotContain(CareTestApp.PhoneNumber);
    }
}
