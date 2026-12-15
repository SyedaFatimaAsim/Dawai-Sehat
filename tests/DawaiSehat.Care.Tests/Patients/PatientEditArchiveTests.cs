using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DawaiSehat.Care.Data.Outbox;
using DawaiSehat.Care.Tests.Auth;
using DawaiSehat.Care.Tests.Integration;
using DawaiSehat.Contracts;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Tests.Patients;

// Test plan: CA-132 to CA-147. Real PostgreSQL via Testcontainers (Docker must be running).
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class PatientEditArchiveTests(PostgresFixture postgres) : IAsyncLifetime, IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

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

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return _client.SendAsync(request);
    }

    private async Task<Guid> CreatePatient(string token, string? number = null)
    {
        var response = await Send(HttpMethod.Post, "/patients", token,
            new { name = "Test Patient", whatsappNumber = number ?? NewNumber(), language = "ur" });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private Task<HttpResponseMessage> Edit(string token, Guid id, object body) => Send(HttpMethod.Put, $"/patients/{id}", token, body);

    private Task<HttpResponseMessage> Archive(string token, Guid id) => Send(HttpMethod.Post, $"/patients/{id}/archive", token);

    private Task<HttpResponseMessage> Restore(string token, Guid id) => Send(HttpMethod.Post, $"/patients/{id}/restore", token);

    private async Task<List<PatientRegistered>> PatientEvents(Guid patientId)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var rows = await db.OutboxMessages.AsNoTracking()
            .Where(m => m.Topic == Topics.Patients && m.Key == patientId.ToString())
            .OrderBy(m => m.CreatedAt).ToListAsync();
        return rows.Select(r => JsonSerializer.Deserialize<PatientRegistered>(r.Payload, Web)!).ToList();
    }

    private async Task<List<Guid>> ListIds(string token, bool? includeArchived = null)
    {
        var url = includeArchived is null ? "/patients" : $"/patients?includeArchived={includeArchived.ToString()!.ToLowerInvariant()}";
        var response = await Send(HttpMethod.Get, url, token);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Select(p => p.GetProperty("id").GetGuid()).ToList();
    }

    [Fact] // CA-132
    public async Task Edit_OwnPatient_SavesNewValuesKeepsNumberAndWritesOneOutboxEvent()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();
        var id = await CreatePatient(token, number);

        var response = await Edit(token, id, new { name = "  New Name  ", language = "en", timeZone = "Europe/London" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var saved = await db.Patients.AsNoTracking().SingleAsync(p => p.Id == id);
        (saved.Name, saved.Language, saved.TimeZone, saved.WhatsappNumber, saved.IsActive)
            .Should().Be(("New Name", "en", "Europe/London", number, true));
        var events = await PatientEvents(id);
        events.Should().HaveCount(2); // registered + edited
        var edited = events[1];
        (edited.Name, edited.Language, edited.TimeZone, edited.WhatsappNumber, edited.IsActive)
            .Should().Be(("New Name", "en", "Europe/London", number, true));
        edited.EventId.Should().NotBe(events[0].EventId);
        edited.OccurredAt.Should().BeOnOrAfter(events[0].OccurredAt);
    }

    [Fact] // CA-133
    public async Task Edit_WhatsappNumberInBody_IsIgnored()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();
        var id = await CreatePatient(token, number);

        var response = await Edit(token, id, new { name = "New Name", language = "ur", whatsappNumber = NewNumber() });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Patients.AsNoTracking().SingleAsync(p => p.Id == id)).WhatsappNumber.Should().Be(number);
    }

    [Fact] // CA-134
    public async Task Edit_BadNameLanguageOrTimeZone_Returns400AndChangesNothing()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var id = await CreatePatient(token);

        var emptyName = await Edit(token, id, new { name = " ", language = "ur" });
        var badLanguage = await Edit(token, id, new { name = "A", language = "fr" });
        var badZone = await Edit(token, id, new { name = "A", language = "ur", timeZone = "Not/AZone" });

        emptyName.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await emptyName.Content.ReadAsStringAsync()).Should().Contain("name");
        badLanguage.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badLanguage.Content.ReadAsStringAsync()).Should().Contain("language");
        badZone.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badZone.Content.ReadAsStringAsync()).Should().Contain("timeZone");
        (await PatientEvents(id)).Should().HaveCount(1);
    }

    [Fact] // CA-135
    public async Task EditArchiveRestore_AnotherCaregiversOrMissingPatient_Is404WithSameBodyAndNothingChanges()
    {
        var tokenA = await CareTestApp.SignupAndLoginAsync(_client);
        var tokenB = await CareTestApp.SignupAndLoginAsync(_client);
        var patientOfA = await CreatePatient(tokenA);
        var missing = Guid.NewGuid();

        foreach (var call in new Func<Guid, Task<HttpResponseMessage>>[]
                 { id => Edit(tokenB, id, new { name = "X", language = "ur" }), id => Archive(tokenB, id), id => Restore(tokenB, id) })
        {
            var others = await call(patientOfA);
            var gone = await call(missing);
            others.StatusCode.Should().Be(HttpStatusCode.NotFound);
            gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await others.Content.ReadAsStringAsync()).Should().Be(await gone.Content.ReadAsStringAsync());
        }

        await using var db = PostgresFixture.CreateContext(_connectionString);
        var saved = await db.Patients.AsNoTracking().SingleAsync(p => p.Id == patientOfA);
        (saved.Name, saved.IsActive).Should().Be(("Test Patient", true));
        (await PatientEvents(patientOfA)).Should().HaveCount(1);
    }

    [Fact] // CA-136
    public async Task EditArchiveRestore_WithoutToken_Return401()
    {
        var id = Guid.NewGuid();
        (await Edit(null!, id, new { name = "X", language = "ur" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Send(HttpMethod.Post, $"/patients/{id}/archive", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Send(HttpMethod.Post, $"/patients/{id}/restore", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-137
    public async Task Archive_SetsInactiveAndWritesPatientRegisteredEventWithIsActiveFalse()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();
        var id = await CreatePatient(token, number);

        var response = await Archive(token, id);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isActive").GetBoolean().Should().BeFalse();
        var events = await PatientEvents(id);
        events.Should().HaveCount(2);
        events[1].IsActive.Should().BeFalse();
        events[1].WhatsappNumber.Should().Be(number);
        events[1].EventId.Should().NotBe(events[0].EventId);
    }

    [Fact] // CA-138
    public async Task Restore_SetsActiveAgainAndWritesEventWithIsActiveTrue()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var id = await CreatePatient(token);
        await Archive(token, id);

        var response = await Restore(token, id);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var events = await PatientEvents(id);
        events.Should().HaveCount(3);
        events[2].IsActive.Should().BeTrue();
        events.Select(e => e.OccurredAt).Should().BeInAscendingOrder();
    }

    [Fact] // CA-139
    public async Task ArchiveAndRestore_Repeated_Return200AndWriteNoExtraEvent()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var id = await CreatePatient(token);

        (await Restore(token, id)).StatusCode.Should().Be(HttpStatusCode.OK); // already active
        await Archive(token, id);
        (await Archive(token, id)).StatusCode.Should().Be(HttpStatusCode.OK); // already archived

        (await PatientEvents(id)).Should().HaveCount(2); // registered + one archive
    }

    [Fact] // CA-140
    public async Task List_HidesArchivedByDefaultAndShowsThemWithIncludeArchived()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var active = await CreatePatient(token);
        var archived = await CreatePatient(token);
        await Archive(token, archived);

        (await ListIds(token)).Should().Equal(active);
        (await ListIds(token, includeArchived: false)).Should().Equal(active);
        (await ListIds(token, includeArchived: true)).Should().BeEquivalentTo([active, archived]);
        (await Send(HttpMethod.Get, $"/patients/{archived}", token)).StatusCode.Should().Be(HttpStatusCode.OK); // detail still opens
    }

    [Fact] // CA-141
    public async Task IncludeArchived_NeverShowsAnotherCaregiversArchivedPatient()
    {
        var tokenA = await CareTestApp.SignupAndLoginAsync(_client);
        var tokenB = await CareTestApp.SignupAndLoginAsync(_client);
        var patientOfA = await CreatePatient(tokenA);
        await Archive(tokenA, patientOfA);

        (await ListIds(tokenB, includeArchived: true)).Should().BeEmpty();
    }

    [Fact] // CA-142
    public async Task Create_NumberOfOwnArchivedPatient_Is409SayingArchivedAndRestorable()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();
        var id = await CreatePatient(token, number);
        await Archive(token, id);

        var response = await Send(HttpMethod.Post, "/patients", token,
            new { name = "Other", whatsappNumber = number, language = "ur" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("archived").And.Contain("restore");
    }

    [Fact] // CA-143
    public async Task Create_NumberOfAnotherCaregiversArchivedPatient_Is409WithThePlainMessage()
    {
        var tokenA = await CareTestApp.SignupAndLoginAsync(_client);
        var tokenB = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();
        await Archive(tokenA, await CreatePatient(tokenA, number));

        var response = await Send(HttpMethod.Post, "/patients", tokenB,
            new { name = "Other", whatsappNumber = number, language = "ur" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("archived");
    }

    [Fact] // CA-144
    public async Task AddMedicine_ToArchivedPatient_Is409AndSavesNothingThenWorksAfterRestore()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var id = await CreatePatient(token);
        await Archive(token, id);
        var body = new { name = "Panadol", doseQuantity = 1, instructions = "after_food", times = new[] { "08:00" } };

        var refused = await Send(HttpMethod.Post, $"/patients/{id}/medications", token, body);
        await Restore(token, id);
        var accepted = await Send(HttpMethod.Post, $"/patients/{id}/medications", token, body);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.CountAsync(m => m.PatientId == id)).Should().Be(1);
    }

    [Fact] // CA-145
    public async Task EditAndArchiveAtTheSameTime_NeverServerError_AndLastEventMatchesTheSavedRow()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var id = await CreatePatient(token);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            await gate.Task;
            return i % 2 == 0 ? await Edit(token, id, new { name = $"Name {i}", language = "ur" }) : await Archive(token, id);
        })).ToList();
        await Task.Delay(200);
        gate.SetResult();
        var responses = await Task.WhenAll(calls);

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var saved = await db.Patients.AsNoTracking().SingleAsync(p => p.Id == id);
        var last = (await PatientEvents(id)).Last();
        (last.Name, last.IsActive).Should().Be((saved.Name, saved.IsActive)); // the newest event carries the final state
    }

    [Fact] // CA-146
    public async Task Edit_ArchivedPatient_KeepsItArchived()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var id = await CreatePatient(token);
        await Archive(token, id);

        var response = await Edit(token, id, new { name = "Renamed", language = "ur" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var last = (await PatientEvents(id)).Last();
        (last.Name, last.IsActive).Should().Be(("Renamed", false));
    }

    [Fact] // CA-147
    public async Task Edit_SameValues_WritesNoNewEvent()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var id = await CreatePatient(token);

        (await Edit(token, id, new { name = "Test Patient", language = "ur" })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await PatientEvents(id)).Should().HaveCount(1);
    }
}
