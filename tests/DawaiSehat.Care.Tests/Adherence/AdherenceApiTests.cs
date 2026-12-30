using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Tests.Alerts;
using DawaiSehat.Care.Tests.Auth;
using DawaiSehat.Care.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Tests.Adherence;

// Test plan: CA-190 to CA-197. Real PostgreSQL (Docker must be running). The clock is fixed at 12:00 in Karachi on Monday
// 7 Dec 2026 (07:00 UTC); a test that needs another moment moves the clock.
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class AdherenceApiTests(PostgresFixture postgres) : IAsyncLifetime, IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 7, 0, 0, TimeSpan.Zero);

    private readonly FixedClock _clock = new(Now);
    private CareTestApp _app = null!;
    private HttpClient _client = null!;
    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await postgres.CreateEmptyDatabaseAsync();
        _app = new CareTestApp(_connectionString, expiresMinutes: "5000000", clock: _clock);
        _client = _app.CreateClient();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _app.Dispose();

    private static string NewNumber() => "92" + Random.Shared.NextInt64(1_000_000_000, 9_999_999_999);

    private Task<HttpResponseMessage> Get(string? token, Guid patientId, string query = "")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/patients/{patientId}/adherence{query}");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private async Task<JsonElement> ReadAsync(string token, Guid patientId, string query = "")
    {
        var response = await Get(token, patientId, query);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<(string Token, Guid CaregiverId)> NewCaregiverAsync()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var me = await _client.SendAsync(request);
        return (token, (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
    }

    private async Task<Guid> AddPatientAsync(Guid caregiverId, string timeZone = "Asia/Karachi", bool active = true)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var patient = new Patient
        {
            Id = Guid.NewGuid(), CaregiverId = caregiverId, Name = "Test Patient", WhatsappNumber = NewNumber(), Language = "ur",
            TimeZone = timeZone, IsActive = active, CreatedAt = Now,
        };
        db.Patients.Add(patient);
        await db.SaveChangesAsync();
        return patient.Id;
    }

    private async Task AddMedicationAsync(Guid patientId, string name, DateOnly? start = null, short[]? days = null, params string[] times)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        db.Medications.Add(new Medication
        {
            Id = Guid.NewGuid(), PatientId = patientId, Name = name, Strength = "", DoseQuantity = 1,
            Instructions = FoodInstruction.AnyTime, StartDate = start ?? new DateOnly(2026, 1, 1), CreatedAt = Now,
            Schedules = times.Select(t => new MedicationSchedule
            {
                Id = Guid.NewGuid(), TimeOfDay = TimeOnly.Parse(t), DaysOfWeek = days ?? [1, 2, 3, 4, 5, 6, 7],
            }).ToList(),
        });
        await db.SaveChangesAsync();
    }

    private async Task RecordAsync(Guid patientId, DateTimeOffset scheduledAt, string status)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        db.DoseStatuses.Add(new DoseStatusEntry
        {
            PatientId = patientId, ScheduledAt = scheduledAt, DoseId = Guid.NewGuid(), Status = status, UpdatedAt = Now,
        });
        await db.SaveChangesAsync();
    }

    // 08:00 Karachi on the given December day, as UTC.
    private static DateTimeOffset Karachi8(int day) => new DateTimeOffset(2026, 12, day, 8, 0, 0, TimeSpan.Zero).AddHours(-5);

    [Fact] // CA-190
    public async Task WithoutToken_Is401()
    {
        (await Get(null, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-191
    public async Task AForeignOrMissingPatient_Is404_TheSameAnswer()
    {
        var (tokenA, caregiverA) = await NewCaregiverAsync();
        var (tokenB, _) = await NewCaregiverAsync();
        var patientA = await AddPatientAsync(caregiverA);

        var foreign = await Get(tokenB, patientA);
        var missing = await Get(tokenB, Guid.NewGuid());

        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.Content.ReadAsStringAsync()).Should().Be(await missing.Content.ReadAsStringAsync());
        (await Get(tokenA, patientA)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact] // CA-192
    public async Task Days_DefaultIsSeven_AllowedIsOneToFourteen_ElseBadRequest()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId);

        (await ReadAsync(token, patientId))!.GetProperty("days").GetArrayLength().Should().Be(7);
        (await ReadAsync(token, patientId, "?days=1")).GetProperty("days").GetArrayLength().Should().Be(1);
        (await ReadAsync(token, patientId, "?days=14")).GetProperty("days").GetArrayLength().Should().Be(14);
        foreach (var bad in new[] { "0", "15", "-1" })
            (await Get(token, patientId, $"?days={bad}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Get(token, patientId, "?days=abc")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact] // CA-193
    public async Task StatusesAndSummary_AreCountedPerDay_WithNoRecordOutsideThePercentage()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId);
        await AddMedicationAsync(patientId, "Panadol", times: ["08:00", "11:00", "14:00"]);
        await RecordAsync(patientId, Karachi8(7), DoseOutcome.Taken);       // today 08:00
        await RecordAsync(patientId, Karachi8(6), DoseOutcome.Taken);       // yesterday 08:00
        await RecordAsync(patientId, Karachi8(5), DoseOutcome.Missed);      // 5 Dec 08:00

        var result = await ReadAsync(token, patientId, "?days=3");

        // Newest first: 7 Dec, 6 Dec, 5 Dec. Clock = 12:00 on 7 Dec: 11:00 is Waiting (60 minutes ago), 14:00 Upcoming.
        var days = result.GetProperty("days").EnumerateArray().ToList();
        days.Select(d => d.GetProperty("date").GetString()).Should().Equal("2026-12-07", "2026-12-06", "2026-12-05");
        days[0].GetProperty("doses").EnumerateArray().Select(d => d.GetProperty("status").GetString())
            .Should().Equal("Taken", "Waiting", "Upcoming");
        days[0].GetProperty("doses")[0].GetProperty("localTime").GetString().Should().Be("08:00");
        days[1].GetProperty("doses").EnumerateArray().Select(d => d.GetProperty("status").GetString())
            .Should().Equal("Taken", "NoRecord", "NoRecord");
        days[2].GetProperty("doses").EnumerateArray().Select(d => d.GetProperty("status").GetString())
            .Should().Equal("Missed", "NoRecord", "NoRecord");
        (days[1].GetProperty("noRecord").GetInt32()).Should().Be(2);
        result.GetProperty("takenCount").GetInt32().Should().Be(2);
        result.GetProperty("missedCount").GetInt32().Should().Be(1);
        result.GetProperty("noRecordCount").GetInt32().Should().Be(4);
        result.GetProperty("answeredCount").GetInt32().Should().Be(3);
        result.GetProperty("adherencePercent").GetInt32().Should().Be(66);  // 2 / (2 + 1) = 66.7, rounded down
    }

    [Fact] // CA-194
    public async Task PercentIsNull_WhenFewerThanThreeDosesHaveAnOutcome()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId);
        await AddMedicationAsync(patientId, "Panadol", times: ["08:00"]);

        var result = await ReadAsync(token, patientId);

        result.GetProperty("adherencePercent").ValueKind.Should().Be(JsonValueKind.Null);
        result.GetProperty("takenCount").GetInt32().Should().Be(0);
        result.GetProperty("noRecordCount").GetInt32().Should().Be(7);

        // One Taken and six without a record: still null, with the counts next to it.
        await RecordAsync(patientId, Karachi8(7), DoseOutcome.Taken);
        var withOne = await ReadAsync(token, patientId);
        withOne.GetProperty("adherencePercent").ValueKind.Should().Be(JsonValueKind.Null);
        withOne.GetProperty("answeredCount").GetInt32().Should().Be(1);
        withOne.GetProperty("noRecordCount").GetInt32().Should().Be(6);
    }

    [Fact] // CA-195
    public async Task TheLocalDay_IsTheDayInThePatientsTimeZone_AroundMidnight()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var karachi = await AddPatientAsync(caregiverId);
        var newYork = await AddPatientAsync(caregiverId, "America/New_York");
        _clock.Now = new DateTimeOffset(2026, 12, 6, 20, 0, 0, TimeSpan.Zero); // 01:00 on 7 Dec in Karachi, 15:00 on 6 Dec in New York

        var inKarachi = await ReadAsync(token, karachi, "?days=2");
        var inNewYork = await ReadAsync(token, newYork, "?days=2");

        inKarachi.GetProperty("days").EnumerateArray().Select(d => d.GetProperty("date").GetString())
            .Should().Equal("2026-12-07", "2026-12-06"); // UTC would say 6 and 5 Dec
        inNewYork.GetProperty("days").EnumerateArray().Select(d => d.GetProperty("date").GetString())
            .Should().Equal("2026-12-06", "2026-12-05");
        inKarachi.GetProperty("timeZone").GetString().Should().Be("Asia/Karachi");
    }

    [Fact] // CA-196
    public async Task AMedicineAddedLater_HasNoDosesBeforeItsStartDate_AndWeekdaysAreHonoured()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId);
        await AddMedicationAsync(patientId, "Panadol", start: new DateOnly(2026, 12, 5), times: ["08:00"]);
        await AddMedicationAsync(patientId, "Brufen", days: [1], times: ["20:00"]); // Mondays only

        var result = await ReadAsync(token, patientId);

        var withDoses = result.GetProperty("days").EnumerateArray().Where(d => d.GetProperty("doses").GetArrayLength() > 0)
            .ToDictionary(d => d.GetProperty("date").GetString()!, d => d.GetProperty("doses").GetArrayLength());
        withDoses.Should().BeEquivalentTo(new Dictionary<string, int>
        {
            ["2026-12-07"] = 2, ["2026-12-06"] = 1, ["2026-12-05"] = 1, // Brufen only on Monday 7 Dec
        });
    }

    [Fact] // CA-197
    public async Task SeveralMedicinesAtOneTime_AreOneDose_AndAnArchivedPatientStillWorks()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId, active: false);
        await AddMedicationAsync(patientId, "Panadol", times: ["08:00"]);
        await AddMedicationAsync(patientId, "Brufen", times: ["08:00"]);
        await RecordAsync(patientId, Karachi8(7), DoseOutcome.Taken);

        var result = await ReadAsync(token, patientId, "?days=1");

        var doses = result.GetProperty("days")[0].GetProperty("doses").EnumerateArray().ToList();
        doses.Should().ContainSingle().Which.GetProperty("medicines").GetString().Should().Be("Brufen, Panadol");
        result.GetProperty("answeredCount").GetInt32().Should().Be(1);
        result.GetProperty("adherencePercent").ValueKind.Should().Be(JsonValueKind.Null); // one answer is not enough
    }

    [Fact] // CA-198
    public async Task OtherPatientsRows_AreNotUsed()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId);
        var other = await AddPatientAsync(caregiverId);
        await AddMedicationAsync(patientId, "Panadol", times: ["08:00"]);
        await RecordAsync(other, Karachi8(7), DoseOutcome.Taken);

        var result = await ReadAsync(token, patientId, "?days=1");

        result.GetProperty("takenCount").GetInt32().Should().Be(0);
        result.GetProperty("days")[0].GetProperty("doses")[0].GetProperty("status").GetString().Should().Be("NoRecord");
    }

    [Fact] // CA-202
    public async Task TheOldestDay_AtPlus14Hours_IsStillFoundInTheOutcomeWindow()
    {
        // Pacific/Kiritimati is UTC+14. With 14 days asked and the clock at 07:00 UTC on 7 Dec, the oldest local day is
        // 24 Nov and its 00:30 dose is at 10:30 UTC on 23 Nov: the earliest moment the query window must still cover.
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId, "Pacific/Kiritimati");
        await AddMedicationAsync(patientId, "Panadol", times: ["00:30"]);
        await RecordAsync(patientId, new DateTimeOffset(2026, 11, 23, 10, 30, 0, TimeSpan.Zero), DoseOutcome.Taken);

        var result = await ReadAsync(token, patientId, "?days=14");

        var days = result.GetProperty("days").EnumerateArray().ToList();
        days[0].GetProperty("date").GetString().Should().Be("2026-12-07"); // 21:00 on 7 Dec there
        var oldest = days[^1];
        oldest.GetProperty("date").GetString().Should().Be("2026-11-24");
        oldest.GetProperty("doses")[0].GetProperty("status").GetString().Should().Be("Taken");
        result.GetProperty("takenCount").GetInt32().Should().Be(1);
    }

    [Fact] // CA-203
    public async Task ChangingThePatientsTimeZone_RewritesPastDays_APastTakenBecomesNoRecord()
    {
        // Known, accepted limit: history follows the CURRENT time zone. The Taken row stays in dose_status, but the 08:00
        // dose is now at another UTC moment, so the row no longer matches.
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId);
        await AddMedicationAsync(patientId, "Panadol", times: ["08:00"]);
        await RecordAsync(patientId, Karachi8(6), DoseOutcome.Taken);
        var before = await ReadAsync(token, patientId, "?days=2");
        before.GetProperty("days")[1].GetProperty("doses")[0].GetProperty("status").GetString().Should().Be("Taken");

        await using (var db = PostgresFixture.CreateContext(_connectionString))
            await db.Database.ExecuteSqlRawAsync("UPDATE patients SET time_zone = 'America/New_York' WHERE id = {0}", patientId);
        var after = await ReadAsync(token, patientId, "?days=2");

        after.GetProperty("days")[1].GetProperty("doses")[0].GetProperty("status").GetString().Should().Be("NoRecord");
        after.GetProperty("takenCount").GetInt32().Should().Be(0);
    }
}
