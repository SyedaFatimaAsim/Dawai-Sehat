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

namespace DawaiSehat.Care.Tests.Today;

// Test plan: CA-112 to CA-118, CA-127 to CA-128. Real PostgreSQL (Docker must be running). The clock is fixed at 12:00 in Karachi on Monday
// 7 Dec 2026 (07:00 UTC), so the answers do not depend on the time of day the tests run.
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class TodayApiTests(PostgresFixture postgres) : IAsyncLifetime, IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 7, 0, 0, TimeSpan.Zero);

    private CareTestApp _app = null!;
    private HttpClient _client = null!;
    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await postgres.CreateEmptyDatabaseAsync();
        // Long expiry: the token is issued by the fixed clock but checked against real time (see CareTestApp).
        _app = new CareTestApp(_connectionString, expiresMinutes: "5000000", clock: new FixedClock(Now));
        _client = _app.CreateClient();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _app.Dispose();

    private static string NewNumber() => "92" + Random.Shared.NextInt64(1_000_000_000, 9_999_999_999);

    private Task<HttpResponseMessage> GetToday(string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/today");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private async Task<(string Token, Guid CaregiverId)> NewCaregiverAsync()
    {
        var token = await CareTestApp.SignupAndLoginAsync(_client);
        var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var me = await _client.SendAsync(request);
        return (token, (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
    }

    private async Task<Guid> AddPatientAsync(Guid caregiverId, string name = "Test Patient", string timeZone = "Asia/Karachi",
        bool active = true)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var patient = new Patient
        {
            Id = Guid.NewGuid(), CaregiverId = caregiverId, Name = name, WhatsappNumber = NewNumber(), Language = "ur",
            TimeZone = timeZone, IsActive = active, CreatedAt = Now,
        };
        db.Patients.Add(patient);
        await db.SaveChangesAsync();
        return patient.Id;
    }

    private async Task AddMedicationAsync(Guid patientId, string name, string strength, params string[] times)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        db.Medications.Add(new Medication
        {
            Id = Guid.NewGuid(), PatientId = patientId, Name = name, Strength = strength, DoseQuantity = 1,
            Instructions = FoodInstruction.AnyTime, StartDate = new DateOnly(2026, 1, 1), CreatedAt = Now,
            Schedules = times.Select(t => new MedicationSchedule { Id = Guid.NewGuid(), TimeOfDay = TimeOnly.Parse(t) }).ToList(),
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

    private static DateTimeOffset KarachiUtc(int hour, int minute = 0) => new DateTimeOffset(2026, 12, 7, hour, minute, 0, TimeSpan.Zero).AddHours(-5);

    private async Task<List<JsonElement>> ReadAsync(string token)
    {
        var response = await GetToday(token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<List<JsonElement>>())!;
    }

    [Fact] // CA-112
    public async Task WithoutToken_Is401()
    {
        (await GetToday(null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // CA-113
    public async Task ShowsTakenMissedWaitingAndUpcoming_InTimeOrder_WithLocalTimes()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId);
        await AddMedicationAsync(patientId, "Panadol", "500mg", "08:00", "10:00", "11:00", "14:00");
        await RecordAsync(patientId, KarachiUtc(8), DoseOutcome.Taken);
        await RecordAsync(patientId, KarachiUtc(10), DoseOutcome.Missed);

        var patients = await ReadAsync(token);

        var patient = patients.Should().ContainSingle().Subject;
        patient.GetProperty("patientId").GetGuid().Should().Be(patientId);
        patient.GetProperty("patientName").GetString().Should().Be("Test Patient");
        var doses = patient.GetProperty("doses").EnumerateArray().ToList();
        doses.Select(d => d.GetProperty("localTime").GetString()).Should().Equal("08:00", "10:00", "11:00", "14:00");
        doses.Select(d => d.GetProperty("status").GetString()).Should().Equal("Taken", "Missed", "Waiting", "Upcoming");
        doses.Select(d => d.GetProperty("scheduledAt").GetDateTimeOffset()).Should().Equal(
            KarachiUtc(8), KarachiUtc(10), KarachiUtc(11), KarachiUtc(14));
        doses[0].GetProperty("medicines").GetString().Should().Be("Panadol 500mg");
    }

    [Fact] // CA-114
    public async Task OnlyTheCallersPatients_AreListed()
    {
        var (tokenA, caregiverA) = await NewCaregiverAsync();
        var (tokenB, caregiverB) = await NewCaregiverAsync();
        var patientA = await AddPatientAsync(caregiverA, "Patient A");
        var patientB = await AddPatientAsync(caregiverB, "Patient B");
        await AddMedicationAsync(patientA, "Panadol", "500mg", "08:00");
        await AddMedicationAsync(patientB, "Brufen", "400mg", "09:00");
        await RecordAsync(patientB, KarachiUtc(9), DoseOutcome.Taken);

        var forA = await ReadAsync(tokenA);
        var forB = await ReadAsync(tokenB);

        forA.Should().ContainSingle().Which.GetProperty("patientName").GetString().Should().Be("Patient A");
        forA[0].GetProperty("doses").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("status").GetString().Should().Be("NoRecord"); // 4 hours ago, no row; B's Taken row is not A's
        forB.Should().ContainSingle().Which.GetProperty("patientName").GetString().Should().Be("Patient B");
        forB[0].GetProperty("doses")[0].GetProperty("medicines").GetString().Should().Be("Brufen 400mg");
    }

    [Fact] // CA-115
    public async Task SeveralMedicinesAtOneTime_AreOneDose_AndInactivePatientsAreLeftOut()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId, "Active Patient");
        await AddMedicationAsync(patientId, "Panadol", "500mg", "08:00");
        await AddMedicationAsync(patientId, "Brufen", "400mg", "08:00");
        var inactive = await AddPatientAsync(caregiverId, "Inactive Patient", active: false);
        await AddMedicationAsync(inactive, "Panadol", "500mg", "08:00");

        var patients = await ReadAsync(token);

        var patient = patients.Should().ContainSingle().Subject;
        patient.GetProperty("patientName").GetString().Should().Be("Active Patient");
        patient.GetProperty("doses").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("medicines").GetString().Should().Be("Brufen 400mg, Panadol 500mg");
    }

    [Fact] // CA-116
    public async Task Today_IsTheDayInThePatientsTimeZone_NotInUtc()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        // 07:00 UTC is 02:00 on 7 Dec in New York (UTC-5): the 08:00 dose is 13:00 UTC and still Upcoming.
        var patientId = await AddPatientAsync(caregiverId, timeZone: "America/New_York");
        await AddMedicationAsync(patientId, "Panadol", "500mg", "08:00");

        var patients = await ReadAsync(token);

        var dose = patients.Should().ContainSingle().Subject.GetProperty("doses").EnumerateArray().Should().ContainSingle().Subject;
        dose.GetProperty("scheduledAt").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero));
        dose.GetProperty("status").GetString().Should().Be("Upcoming");
    }

    [Fact] // CA-117
    public async Task StatusOfAnotherDay_DoesNotLeakIntoToday()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId);
        await AddMedicationAsync(patientId, "Panadol", "500mg", "08:00");
        await RecordAsync(patientId, KarachiUtc(8).AddDays(-1), DoseOutcome.Taken); // yesterday's dose at the same local time

        var patients = await ReadAsync(token);

        patients[0].GetProperty("doses")[0].GetProperty("status").GetString().Should().Be("NoRecord"); // not Taken, and long past
    }

    [Fact] // CA-118
    public async Task NoPatients_GiveAnEmptyList_AndAPatientWithoutMedicinesGivesNoDoses()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        (await ReadAsync(token)).Should().BeEmpty();

        await AddPatientAsync(caregiverId);
        var patients = await ReadAsync(token);

        patients.Should().ContainSingle().Which.GetProperty("doses").GetArrayLength().Should().Be(0);
    }

    [Fact] // CA-127
    public async Task ADeletedMedicine_DisappearsFromToday_EvenWithATakenRow()
    {
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId);
        await AddMedicationAsync(patientId, "Panadol", "500mg", "08:00");
        await AddMedicationAsync(patientId, "Brufen", "400mg", "10:00");
        await RecordAsync(patientId, KarachiUtc(8), DoseOutcome.Taken);
        await using (var db = PostgresFixture.CreateContext(_connectionString))
            await db.Medications.Where(m => m.Name == "Panadol").ExecuteDeleteAsync(); // its schedules go with it (cascade)

        var patients = await ReadAsync(token);

        var doses = patients.Should().ContainSingle().Subject.GetProperty("doses").EnumerateArray().ToList();
        doses.Should().ContainSingle().Which.GetProperty("medicines").GetString().Should().Be("Brufen 400mg");
    }

    [Fact] // CA-128: every reason for "no outcome" looks the same: a long past dose with no row is NoRecord, never Waiting or Missed
    public async Task APastDoseWithoutAnyRow_IsNoRecord_WhateverTheReason()
    {
        // Reasons (unwell reply, opted-out patient, medicine added after its time today, Reminder down, lost event) all
        // leave no dose_status row. Care cannot tell them apart, and must not guess "Missed".
        var (token, caregiverId) = await NewCaregiverAsync();
        var patientId = await AddPatientAsync(caregiverId);
        await AddMedicationAsync(patientId, "Panadol", "500mg", "07:00", "10:50", "11:00");

        var patients = await ReadAsync(token);

        // Clock = 12:00. 07:00 is 5 hours ago, 10:50 is 70 minutes ago (still inside the window), 11:00 is 60 minutes ago.
        patients[0].GetProperty("doses").EnumerateArray().Select(d => d.GetProperty("status").GetString())
            .Should().Equal("NoRecord", "Waiting", "Waiting");
    }
}
