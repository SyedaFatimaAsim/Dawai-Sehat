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

namespace DawaiSehat.Care.Tests.Outbox;

// Test plan: CA-31, CA-49, CA-54 to CA-57, CA-63. Real PostgreSQL via Testcontainers (Docker must be running).
// No Kafka here: the outbox rows are only checked in the database. Sending is tested in OutboxPublisherTests.
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class OutboxWriteTests(PostgresFixture postgres) : IAsyncLifetime, IDisposable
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

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return _client.SendAsync(request);
    }

    private static async Task<Guid> ReadId(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

    private async Task<Guid> CreatePatient(string token, string? number = null)
    {
        var response = await Send(HttpMethod.Post, "/patients", token,
            new { name = "Test Patient", whatsappNumber = number ?? NewNumber(), language = "ur" });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await ReadId(response);
    }

    private async Task<Guid> CreateMedicine(string token, Guid patientId, string name, string[] times)
    {
        var response = await Send(HttpMethod.Post, $"/patients/{patientId}/medications", token,
            new { name, strength = "500mg", doseQuantity = 1, instructions = "after_food", times });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await ReadId(response);
    }

    private async Task<List<OutboxMessage>> OutboxRows()
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        return await db.OutboxMessages.AsNoTracking().OrderBy(m => m.CreatedAt).ToListAsync();
    }

    private static string[] PropertyNames(JsonElement element) => element.EnumerateObject().Select(p => p.Name).Order().ToArray();

    [Fact] // CA-31
    public async Task CreatePatient_SavesOnePatientRegisteredRowForThePatient()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();

        var patientId = await CreatePatient(token, number);

        var row = (await OutboxRows()).Should().ContainSingle().Subject;
        row.Topic.Should().Be("care.patients");
        row.Key.Should().Be(patientId.ToString());
        row.Type.Should().Be("PatientRegistered");
        row.SentAt.Should().BeNull();
        row.Attempts.Should().Be(0);
        row.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        var evt = JsonSerializer.Deserialize<PatientRegistered>(row.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        evt.EventId.Should().Be(row.Id);
        evt.PatientId.Should().Be(patientId);
        evt.Name.Should().Be("Test Patient");
        evt.WhatsappNumber.Should().Be(number);
        evt.Language.Should().Be("ur");
        evt.TimeZone.Should().Be("Asia/Karachi");
        evt.IsActive.Should().BeTrue();
    }

    [Fact] // CA-54
    public async Task CreatePatient_PayloadHasExactlyTheContractFields_NoCaregiverId()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        await CreatePatient(token);

        var row = (await OutboxRows()).Single();

        using var json = JsonDocument.Parse(row.Payload);
        PropertyNames(json.RootElement).Should().Equal(
            "eventId", "isActive", "language", "name", "occurredAt", "patientId", "timeZone", "whatsappNumber");
    }

    [Fact] // CA-55
    public async Task CreatePatient_FailedRequests_WriteNoOutboxRow()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var number = NewNumber();
        await CreatePatient(token, number);

        // Same number: the patient insert fails in the database, so its outbox row must be rolled back with it.
        var duplicate = await Send(HttpMethod.Post, "/patients", token, new { name = "Other", whatsappNumber = number, language = "ur" });
        // Invalid body: refused before anything is added.
        var invalid = await Send(HttpMethod.Post, "/patients", token, new { name = "", whatsappNumber = "123", language = "xx" });

        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await OutboxRows()).Should().ContainSingle(); // only the first, successful patient
    }

    [Fact] // CA-49
    public async Task CreateMedicine_SavesSnapshotWithAllCurrentMedicines()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);
        var firstId = await CreateMedicine(token, patientId, "First Medicine", ["08:00", "20:00"]);
        var secondId = await CreateMedicine(token, patientId, "Second Medicine", ["13:30"]);

        var rows = (await OutboxRows()).Where(r => r.Topic == "care.medications").ToList();

        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(r => r.Key == patientId.ToString() && r.Type == "MedicationScheduleChanged" && r.SentAt == null);
        var snapshot1 = Read(rows[0]);
        snapshot1.PatientId.Should().Be(patientId);
        snapshot1.Medications.Select(m => m.MedicationId).Should().Equal(firstId);
        snapshot1.Medications[0].Schedules.Select(s => s.Time).Should().Equal("08:00", "20:00");
        snapshot1.Medications[0].Schedules[0].DaysOfWeek.Should().Equal(1, 2, 3, 4, 5, 6, 7);
        // The second event is a full snapshot: the first medicine is in it again.
        Read(rows[1]).Medications.Select(m => m.MedicationId).Should().Equal(firstId, secondId);
        rows[1].Id.Should().Be(Read(rows[1]).EventId);
        rows[0].Id.Should().NotBe(rows[1].Id);
    }

    [Fact] // CA-56
    public async Task DeleteMedicine_SnapshotLeavesOutTheDeletedOne_AndIsEmptyAfterTheLast()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);
        var keepId = await CreateMedicine(token, patientId, "Keep Medicine", ["08:00"]);
        var removeId = await CreateMedicine(token, patientId, "Remove Medicine", ["09:00"]);

        (await Send(HttpMethod.Delete, $"/patients/{patientId}/medications/{removeId}", token)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var afterFirstDelete = Read((await OutboxRows()).Last());
        (await Send(HttpMethod.Delete, $"/patients/{patientId}/medications/{keepId}", token)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var afterSecondDelete = Read((await OutboxRows()).Last());

        afterFirstDelete.Medications.Select(m => m.MedicationId).Should().Equal(keepId);
        afterSecondDelete.Medications.Should().BeEmpty();
        (await OutboxRows()).Where(r => r.Topic == "care.medications").Should().HaveCount(4); // 2 adds + 2 deletes
    }

    [Fact] // CA-57
    public async Task MedicineRequests_ThatFail_WriteNoOutboxRow()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var otherToken = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);
        var medicineId = await CreateMedicine(token, patientId, "Test Medicine", ["08:00"]);
        var before = (await OutboxRows()).Count; // patient + medicine

        var invalid = await Send(HttpMethod.Post, $"/patients/{patientId}/medications", token, new { name = "", times = new[] { "99:99" } });
        var foreignCreate = await Send(HttpMethod.Post, $"/patients/{patientId}/medications", otherToken,
            new { name = "X", doseQuantity = 1, instructions = "any_time", times = new[] { "08:00" } });
        var foreignDelete = await Send(HttpMethod.Delete, $"/patients/{patientId}/medications/{medicineId}", otherToken);
        var unknownDelete = await Send(HttpMethod.Delete, $"/patients/{patientId}/medications/{Guid.NewGuid()}", token);

        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        foreignCreate.StatusCode.Should().Be(HttpStatusCode.NotFound);
        foreignDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknownDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await OutboxRows()).Should().HaveCount(before);
    }

    [Fact] // CA-54
    public async Task MedicineSnapshot_PayloadHasExactlyTheContractFields()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);
        await CreateMedicine(token, patientId, "Test Medicine", ["08:00"]);

        var row = (await OutboxRows()).Single(r => r.Topic == "care.medications");

        using var json = JsonDocument.Parse(row.Payload);
        PropertyNames(json.RootElement).Should().Equal("eventId", "medications", "occurredAt", "patientId");
        var medicine = json.RootElement.GetProperty("medications")[0];
        PropertyNames(medicine).Should().Equal(
            "doseQuantity", "endDate", "instructions", "medicationId", "name", "schedules", "startDate", "strength");
        PropertyNames(medicine.GetProperty("schedules")[0]).Should().Equal("daysOfWeek", "time");
    }

    [Fact] // CA-63
    public async Task CreateMedicine_ParallelRequestsForOnePatient_LastSnapshotHasAllMedicines()
    {
        const int parallel = 5;
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);

        var responses = await Task.WhenAll(Enumerable.Range(1, parallel).Select(i =>
            Send(HttpMethod.Post, $"/patients/{patientId}/medications", token,
                new { name = $"Parallel Medicine {i}", doseQuantity = 1, instructions = "any_time", times = new[] { "08:00" } })));

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Created);
        var created = await Task.WhenAll(responses.Select(ReadId));
        var rows = (await OutboxRows()).Where(r => r.Topic == "care.medications").ToList();
        rows.Should().HaveCount(parallel);
        // The lock makes each request see the earlier commits: snapshots grow 1, 2, 3, 4, 5 in created_at order.
        rows.Select(r => Read(r).Medications.Count).Should().Equal(1, 2, 3, 4, 5);
        Read(rows.Last()).Medications.Select(m => m.MedicationId).Should().BeEquivalentTo(created);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.CountAsync(m => m.PatientId == patientId)).Should().Be(parallel);
    }

    private static MedicationScheduleChanged Read(OutboxMessage row) =>
        JsonSerializer.Deserialize<MedicationScheduleChanged>(row.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
}
