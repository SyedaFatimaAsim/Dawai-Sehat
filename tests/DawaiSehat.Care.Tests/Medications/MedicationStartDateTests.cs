using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DawaiSehat.Care.Tests.Auth;
using DawaiSehat.Care.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Tests.Medications;

// Test plan: CA-42, CA-50. The clock is pinned, so these tests give the same answer at any time of day.
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class MedicationStartDateTests(PostgresFixture postgres)
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Long expiry: the token is issued by the pinned clock (see CareTestApp), but checked against real time.
    private async Task<(CareTestApp App, HttpClient Client, string ConnectionString)> StartAt(string utcInstant)
    {
        var connectionString = await postgres.CreateEmptyDatabaseAsync();
        var clock = new FixedClock(DateTimeOffset.Parse(utcInstant, null, System.Globalization.DateTimeStyles.AssumeUniversal));
        var app = new CareTestApp(connectionString, expiresMinutes: "5000000", clock: clock);
        return (app, app.CreateClient(), connectionString);
    }

    private static async Task<Guid> CreatePatient(HttpClient client, string token, string timeZone)
    {
        var number = "92" + Random.Shared.NextInt64(1_000_000_000, 9_999_999_999);
        var response = await Send(client, "/patients", token,
            new { name = "Test Patient", whatsappNumber = number, language = "ur", timeZone });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, string url, string token, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostMedicine(HttpClient client, string token, Guid patientId) =>
        Send(client, $"/patients/{patientId}/medications", token,
            new { name = "Test Medicine", doseQuantity = 1, instructions = "any_time", times = new[] { "08:00" } });

    [Theory] // CA-42
    [InlineData("2026-12-04T20:00:00Z", "Asia/Karachi", "2026-12-05")] // 01:00 next day in Karachi
    [InlineData("2026-12-04T20:00:00Z", "UTC", "2026-12-04")]
    [InlineData("2026-12-04T18:59:00Z", "Asia/Karachi", "2026-12-04")] // 23:59 in Karachi: last minute of the day
    [InlineData("2026-12-04T19:00:00Z", "Asia/Karachi", "2026-12-05")] // 00:00 in Karachi: first minute of the next day
    public async Task Create_NoStartDate_DefaultsToTodayInThePatientsTimeZone(string utcInstant, string timeZone, string expectedStart)
    {
        var (app, client, connectionString) = await StartAt(utcInstant);
        using var _ = app;
        var token = await CareTestApp.SignupAndLoginAsync(client);
        var patientId = await CreatePatient(client, token, timeZone);

        (await PostMedicine(client, token, patientId)).StatusCode.Should().Be(HttpStatusCode.Created);

        await using var db = PostgresFixture.CreateContext(connectionString);
        (await db.Medications.SingleAsync()).StartDate.Should().Be(DateOnly.Parse(expectedStart));
    }

    [Fact] // CA-50
    public async Task Create_StoredTimeZoneTheServerCannotResolve_FallsBackToKarachiInsteadOfA500()
    {
        var (app, client, connectionString) = await StartAt("2026-12-04T20:00:00Z");
        using var _ = app;
        var token = await CareTestApp.SignupAndLoginAsync(client);
        var patientId = await CreatePatient(client, token, "UTC");
        await using (var db = PostgresFixture.CreateContext(connectionString))
            await db.Database.ExecuteSqlAsync($"UPDATE patients SET time_zone = 'Mars/Olympus_Mons' WHERE id = {patientId}");

        (await PostMedicine(client, token, patientId)).StatusCode.Should().Be(HttpStatusCode.Created);

        await using var check = PostgresFixture.CreateContext(connectionString);
        (await check.Medications.SingleAsync()).StartDate.Should().Be(new DateOnly(2026, 12, 5)); // Karachi, not UTC
    }
}
