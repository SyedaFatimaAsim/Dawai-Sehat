using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DawaiSehat.Care.Tests.Auth;
using DawaiSehat.Care.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Tests.Medications;

// Test plan: CA-07, CA-08, CA-42 to CA-47, CA-51 to CA-53. The date-default tests are in MedicationStartDateTests.
// Real PostgreSQL via Testcontainers (Docker must be running); every test class instance gets its own database.
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class MedicationApiTests(PostgresFixture postgres) : IAsyncLifetime, IDisposable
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

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return _client.SendAsync(request);
    }

    private static async Task<Guid> ReadId(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

    private async Task<Guid> CreatePatient(string token, string? timeZone = null)
    {
        var body = timeZone is null
            ? (object)new { name = "Test Patient", whatsappNumber = NewNumber(), language = "ur" }
            : new { name = "Test Patient", whatsappNumber = NewNumber(), language = "ur", timeZone };
        var response = await Send(HttpMethod.Post, "/patients", token, body);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await ReadId(response);
    }

    private static object MedicineBody(
        string name = "Test Medicine", decimal dose = 1, string instructions = "after_food", string[]? times = null) =>
        new { name, strength = "500mg", doseQuantity = dose, instructions, times = times ?? ["08:00", "20:00"] };

    private Task<HttpResponseMessage> Post(string token, Guid patientId, object body) =>
        Send(HttpMethod.Post, $"/patients/{patientId}/medications", token, body);

    private async Task<Guid> CreateMedicine(string token, Guid patientId, string[]? times = null)
    {
        var response = await Post(token, patientId, MedicineBody(times: times));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await ReadId(response);
    }

    [Fact] // CA-07
    public async Task Create_ValidMedicineWithTwoTimes_Returns201AndSavesMedicineAndSchedules()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);
        var before = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "Asia/Karachi"));

        var response = await Post(token, patientId, MedicineBody(dose: 0.5m));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = await ReadId(response);
        response.Headers.Location!.OriginalString.Should().Be($"/patients/{patientId}/medications/{id}");
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var saved = await db.Medications.Include(m => m.Schedules).SingleAsync(m => m.Id == id);
        saved.PatientId.Should().Be(patientId);
        saved.Name.Should().Be("Test Medicine");
        saved.Strength.Should().Be("500mg");
        saved.DoseQuantity.Should().Be(0.5m);
        saved.Instructions.Should().Be("after_food");
        saved.EndDate.Should().BeNull();
        // Default start date = today in the patient's zone (Asia/Karachi); accept a midnight rollover during the test.
        var after = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "Asia/Karachi"));
        saved.StartDate.Should().BeOneOf(before, after);
        saved.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        saved.Schedules.Select(s => s.TimeOfDay).Should().BeEquivalentTo([new TimeOnly(8, 0), new TimeOnly(20, 0)]);
        // No days sent: every day of the week.
        saved.Schedules.Should().OnlyContain(s => s.DaysOfWeek.SequenceEqual(new short[] { 1, 2, 3, 4, 5, 6, 7 }));
    }

    [Fact] // CA-42
    public async Task Create_WithOwnDaysAndDates_SavesThem()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);

        var response = await Post(token, patientId, new
        {
            name = "Test Medicine",
            doseQuantity = 2,
            instructions = "before_food",
            startDate = "2030-01-10",
            endDate = "2030-01-20",
            times = new[] { "07:30" },
            daysOfWeek = new[] { 1, 3, 5 },
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var saved = await db.Medications.Include(m => m.Schedules).SingleAsync();
        saved.Strength.Should().BeNull();
        saved.StartDate.Should().Be(new DateOnly(2030, 1, 10));
        saved.EndDate.Should().Be(new DateOnly(2030, 1, 20));
        saved.Schedules.Single().DaysOfWeek.Should().Equal(1, 3, 5);
    }

    [Theory] // CA-08
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(21)]
    public async Task Create_BadDose_Returns400WithFieldErrorAndSavesNothing(int dose)
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);

        var response = await Post(token, patientId, MedicineBody(dose: dose));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("doseQuantity");
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.CountAsync()).Should().Be(0);
    }

    [Fact] // CA-08, CA-38, CA-39
    public async Task Create_BadInstructionsTimesOrName_Returns400WithFieldErrors()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);

        var badInstructions = await Post(token, patientId, MedicineBody(instructions: "take with milk"));
        var badTime = await Post(token, patientId, MedicineBody(times: ["8:00"]));
        var duplicateTimes = await Post(token, patientId, MedicineBody(times: ["08:00", "08:00"]));
        var noTimes = await Post(token, patientId, MedicineBody(times: []));
        var badName = await Post(token, patientId, MedicineBody(name: "Test\nMedicine"));

        badInstructions.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badInstructions.Content.ReadAsStringAsync()).Should().Contain("instructions");
        badTime.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badTime.Content.ReadAsStringAsync()).Should().Contain("times");
        duplicateTimes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        noTimes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        badName.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badName.Content.ReadAsStringAsync()).Should().Contain("name");
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.CountAsync()).Should().Be(0);
    }

    [Fact] // CA-41
    public async Task Create_EndDateBeforeStartDate_Returns400()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);

        var response = await Post(token, patientId, new
        {
            name = "Test Medicine", doseQuantity = 1, instructions = "any_time", times = new[] { "08:00" },
            startDate = "2030-01-10", endDate = "2030-01-09",
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("endDate");
    }

    [Fact] // CA-40
    public async Task Create_BadDays_Returns400()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);

        var response = await Post(token, patientId, new
        {
            name = "Test Medicine", doseQuantity = 1, instructions = "any_time", times = new[] { "08:00" },
            daysOfWeek = new[] { 0, 8 },
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("daysOfWeek");
    }

    [Fact] // CA-43
    public async Task Create_ThirtyFirstMedicine_Returns400AndSavesNothingMore()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);
        for (var i = 0; i < 30; i++) await CreateMedicine(token, patientId);

        var response = await Post(token, patientId, MedicineBody());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.CountAsync()).Should().Be(30);
    }

    private async Task<HttpResponseMessage> PostRaw(string token, Guid patientId, string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/patients/{patientId}/medications")
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    private const string ValidStart = """{"name":"Test Medicine","doseQuantity":1,"instructions":"any_time",""";

    [Theory] // CA-51
    [InlineData("""{"name":""")] // malformed JSON
    [InlineData("")] // empty body
    [InlineData("null")] // JSON null
    [InlineData("[]")] // an array instead of an object
    [InlineData("""{"name":"Test Medicine","doseQuantity":1,"instructions":"any_time","times":["08:00",null]}""")] // null element
    [InlineData("""{"name":"Test Medicine","doseQuantity":1,"instructions":"any_time","times":"08:00"}""")] // times is not a list
    [InlineData("""{"name":"Test Medicine","doseQuantity":1,"instructions":"any_time","times":[800]}""")] // number instead of text
    [InlineData("""{"name":"Test Medicine","doseQuantity":"lots","instructions":"any_time","times":["08:00"]}""")]
    [InlineData("""{"name":"Test Medicine","doseQuantity":1,"instructions":"any_time","times":["08:00"],"daysOfWeek":["monday"]}""")]
    [InlineData("""{"name":"Test Medicine","doseQuantity":1,"instructions":"any_time","times":["08:00"],"startDate":"tomorrow"}""")]
    [InlineData("""{"name":42,"doseQuantity":1,"instructions":"any_time","times":["08:00"]}""")]
    public async Task Create_BrokenBody_Returns400NeverA500(string json)
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);

        var response = await PostRaw(token, patientId, json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.CountAsync()).Should().Be(0);
    }

    [Fact] // CA-52
    public async Task Create_HugeDaysList_Returns400()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);
        var days = string.Join(",", Enumerable.Repeat(1, 100_000));

        var response = await PostRaw(token, patientId, $$"""{{ValidStart}}"times":["08:00"],"daysOfWeek":[{{days}}]}""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("daysOfWeek");
    }

    [Fact] // CA-52
    public async Task Create_HugeTimesList_Returns400()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);
        var times = string.Join(",", Enumerable.Repeat("\"08:00\"", 100_000));

        var response = await PostRaw(token, patientId, $$"""{{ValidStart}}"times":[{{times}}]}""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("times");
    }

    [Fact] // CA-53
    public async Task Create_StrengthOfOnlyZeroWidthCharacters_IsSavedAsNull()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patientId = await CreatePatient(token);

        var response = await Post(token, patientId, new
        {
            name = "Test Medicine", strength = "​﻿ ", doseQuantity = 1, instructions = "any_time", times = new[] { "08:00" },
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.SingleAsync()).Strength.Should().BeNull();
    }

    [Fact] // CA-44
    public async Task AnotherCaregiver_GetsTheSame404ForForeignAndMissingPatientOnEveryEndpoint()
    {
        var tokenA = await CareTestApp.SignupAndLoginAsync(_client);
        var tokenB = await CareTestApp.SignupAndLoginAsync(_client);
        var patientOfA = await CreatePatient(tokenA);
        var medicineOfA = await CreateMedicine(tokenA, patientOfA);
        var missingPatient = Guid.NewGuid();

        async Task AssertSame(HttpMethod method, string foreignUrl, string missingUrl, object? body = null)
        {
            var foreign = await Send(method, foreignUrl, tokenB, body);
            var missing = await Send(method, missingUrl, tokenB, body);
            foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
            var foreignBody = await foreign.Content.ReadAsStringAsync();
            foreignBody.Should().Contain("Patient not found.").And.Be(await missing.Content.ReadAsStringAsync());
        }

        await AssertSame(HttpMethod.Post, $"/patients/{patientOfA}/medications", $"/patients/{missingPatient}/medications", MedicineBody());
        await AssertSame(HttpMethod.Get, $"/patients/{patientOfA}/medications", $"/patients/{missingPatient}/medications");
        await AssertSame(HttpMethod.Delete, $"/patients/{patientOfA}/medications/{medicineOfA}", $"/patients/{missingPatient}/medications/{medicineOfA}");

        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.CountAsync()).Should().Be(1); // B created nothing and deleted nothing
    }

    [Fact] // CA-44
    public async Task Delete_MedicineOfAnotherOfMyOwnPatients_Is404LikeAMissingMedicine()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var first = await CreatePatient(token);
        var second = await CreatePatient(token);
        var medicineOfFirst = await CreateMedicine(token, first);

        var wrongPatient = await Send(HttpMethod.Delete, $"/patients/{second}/medications/{medicineOfFirst}", token);
        var missing = await Send(HttpMethod.Delete, $"/patients/{second}/medications/{Guid.NewGuid()}", token);

        wrongPatient.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await wrongPatient.Content.ReadAsStringAsync()).Should().Contain("Medicine not found.")
            .And.Be(await missing.Content.ReadAsStringAsync());
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.CountAsync(m => m.Id == medicineOfFirst)).Should().Be(1);
    }

    [Fact] // CA-44
    public async Task Create_ClientSendsPatientIdInBody_ItIsIgnored()
    {
        var tokenA = await CareTestApp.SignupAndLoginAsync(_client);
        var tokenB = await CareTestApp.SignupAndLoginAsync(_client);
        var patientOfA = await CreatePatient(tokenA);
        var patientOfB = await CreatePatient(tokenB);

        var response = await Send(HttpMethod.Post, $"/patients/{patientOfB}/medications", tokenB, new
        {
            name = "Test Medicine", doseQuantity = 1, instructions = "any_time", times = new[] { "08:00" },
            patientId = patientOfA,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.SingleAsync()).PatientId.Should().Be(patientOfB);
    }

    [Fact] // CA-45
    public async Task List_ReturnsOnlyThisPatientsMedicinesWithTimesSorted()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patient = await CreatePatient(token);
        var other = await CreatePatient(token);
        var medicine = await CreateMedicine(token, patient, times: ["20:00", "08:00", "13:30"]);
        await CreateMedicine(token, other);

        var response = await Send(HttpMethod.Get, $"/patients/{patient}/medications", token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        items.Should().ContainSingle();
        items[0].GetProperty("id").GetGuid().Should().Be(medicine);
        items[0].GetProperty("doseQuantity").GetDecimal().Should().Be(1m);
        items[0].GetProperty("instructions").GetString().Should().Be("after_food");
        items[0].GetProperty("schedules").EnumerateArray().Select(s => s.GetProperty("time").GetString())
            .Should().Equal("08:00", "13:30", "20:00");
    }

    [Fact] // CA-46
    public async Task Delete_OwnMedicine_Returns204AndRemovesMedicineAndSchedules()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var patient = await CreatePatient(token);
        var medicine = await CreateMedicine(token, patient);
        var kept = await CreateMedicine(token, patient, times: ["09:00"]);

        var response = await Send(HttpMethod.Delete, $"/patients/{patient}/medications/{medicine}", token);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.Medications.Select(m => m.Id).ToListAsync()).Should().Equal(kept);
        (await db.MedicationSchedules.CountAsync()).Should().Be(1); // only the kept medicine's time is left
    }

    [Fact] // CA-47
    public async Task Medications_WithoutToken_Return401()
    {
        var url = $"/patients/{Guid.NewGuid()}/medications";

        (await Send(HttpMethod.Post, url, token: null, MedicineBody())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Send(HttpMethod.Get, url, token: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Send(HttpMethod.Delete, $"{url}/{Guid.NewGuid()}", token: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
