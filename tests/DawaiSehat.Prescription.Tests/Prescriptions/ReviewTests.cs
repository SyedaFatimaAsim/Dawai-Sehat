using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Extraction;
using DawaiSehat.Prescription.Features.Prescriptions;
using DawaiSehat.Prescription.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DawaiSehat.Prescription.Tests.Prescriptions;

// The confirm step with real tokens and a real PostgreSQL (Docker). The reader is always the fake (3 medicines).
[Collection("postgres")]
[Trait("Category", "Integration")]
public class ReviewTests(PostgresFixture postgres)
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, 1, 2, 3, 4];

    private static readonly Dictionary<string, string?> FakeReaderSettings = new()
    {
        ["PrescriptionReader:UseFake"] = "true",
        ["Gemini:ApiKey"] = "",
    };

    private sealed class SettableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class EmptyReader : IPrescriptionReader
    {
        public string ModelName => "test-model";
        public Task<ReaderResult> ReadAsync(byte[] image, string contentType, CancellationToken ct) =>
            Task.FromResult(new ReaderResult([], "test-model", 1, 1));
    }

    private sealed class FailingReader : IPrescriptionReader
    {
        public string ModelName => "test-model";
        public Task<ReaderResult> ReadAsync(byte[] image, string contentType, CancellationToken ct) =>
            throw new PrescriptionReaderException("ReaderTimeout", "timeout");
    }

    private string _connectionString = "";

    private async Task<TestApp> StartAsync(Action<IServiceCollection>? services = null)
    {
        _connectionString = await postgres.CreateMigratedDatabaseAsync();
        return new TestApp(_connectionString, settings: FakeReaderSettings, configureServices: services);
    }

    private static async Task<PrescriptionDetail> UploadAsync(HttpClient client)
    {
        var file = new ByteArrayContent(Jpeg);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        var response = await client.PostAsync("/prescriptions", new MultipartFormDataContent { { file, "file", "rx.jpg" } });
        return (await response.Content.ReadFromJsonAsync<PrescriptionDetail>())!;
    }

    private static Task<HttpResponseMessage> SetStatus(HttpClient client, Guid id, Guid itemId, string status) =>
        client.PostAsJsonAsync($"/prescriptions/{id}/items/{itemId}/status", new { status });

    private static Task<HttpResponseMessage> Confirm(HttpClient client, Guid id) => client.PostAsync($"/prescriptions/{id}/confirm", null);

    private static async Task SetAll(HttpClient client, PrescriptionDetail p, string status)
    {
        foreach (var item in p.Items) (await SetStatus(client, p.Id, item.Id, status)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static Task<PrescriptionDetail?> Get(HttpClient client, Guid id) => client.GetFromJsonAsync<PrescriptionDetail>($"/prescriptions/{id}");

    private static async Task ShouldBeError(HttpResponseMessage response, HttpStatusCode status)
    {
        response.StatusCode.Should().Be(status);
        (await response.Content.ReadFromJsonAsync<ApiError>())!.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact] // PX-199
    public async Task SetStatus_PendingRejectedAndAdded_ReturnsTheDetail_AndChangesOnlyThatStatus()
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        var first = created.Items[0];

        foreach (var status in new[] { "Rejected", "Pending", "Added" })
        {
            var response = await SetStatus(client, created.Id, first.Id, status);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = (await response.Content.ReadFromJsonAsync<PrescriptionDetail>())!;
            body.Should().BeEquivalentTo(await Get(client, created.Id));
            body.Items[0].Should().BeEquivalentTo(first with { Status = status }); // nothing that was read is edited
            body.Items.Skip(1).Should().OnlyContain(i => i.Status == "Pending");
        }
    }

    [Fact] // PX-200
    public async Task SetStatus_RejectedToAdded_IsAllowed_AndTheSameStatusAgainIs200()
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        var itemId = created.Items[0].Id;

        foreach (var status in new[] { "Pending", "Rejected", "Rejected", "Added", "Added" })
        {
            (await SetStatus(client, created.Id, itemId, status)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        (await Get(client, created.Id))!.Items[0].Status.Should().Be("Added");
    }

    [Theory] // PX-201
    [InlineData("Pending")]
    [InlineData("Rejected")]
    public async Task SetStatus_AddedIsFinal(string status)
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        await SetStatus(client, created.Id, created.Items[0].Id, "Added");

        await ShouldBeError(await SetStatus(client, created.Id, created.Items[0].Id, status), HttpStatusCode.Conflict);

        (await Get(client, created.Id))!.Items[0].Status.Should().Be("Added");
    }

    [Theory] // PX-202
    [InlineData("""{"status":"Accepted"}""")]
    [InlineData("""{"status":"added"}""")]
    [InlineData("""{"status":"3"}""")]
    [InlineData("""{"status":3}""")]
    [InlineData("""{"status":null}""")]
    [InlineData("""{}""")]
    [InlineData("""["Added"]""")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task SetStatus_BadBody_Returns400_AndChangesNothing(string json)
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        var url = $"/prescriptions/{created.Id}/items/{created.Items[0].Id}/status";

        await ShouldBeError(await client.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json")), HttpStatusCode.BadRequest);

        (await Get(client, created.Id))!.Items.Should().OnlyContain(i => i.Status == "Pending");
    }

    [Fact] // PX-203
    public async Task SetStatus_NotJsonContentType_Returns400()
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        var url = $"/prescriptions/{created.Id}/items/{created.Items[0].Id}/status";

        await ShouldBeError(await client.PostAsync(url, new StringContent("""{"status":"Added"}""")), HttpStatusCode.BadRequest);
    }

    [Fact] // PX-204
    public async Task ForeignOrMissingPrescriptionOrItem_Returns404_AndChangesNothing()
    {
        using var app = await StartAsync();
        var owner = app.CreateClientFor(Guid.NewGuid());
        var other = app.CreateClientFor(Guid.NewGuid());
        var mine = await UploadAsync(owner);
        var second = await UploadAsync(owner);
        var itemId = mine.Items[0].Id;

        var answers = new[]
        {
            await SetStatus(other, mine.Id, itemId, "Added"),
            await Confirm(other, mine.Id),
            await SetStatus(owner, Guid.NewGuid(), itemId, "Added"),
            await Confirm(owner, Guid.NewGuid()),
            await SetStatus(owner, mine.Id, Guid.NewGuid(), "Added"),
            await SetStatus(owner, mine.Id, second.Items[0].Id, "Added"), // own item, but of another prescription
        };

        answers.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.NotFound);
        (await Get(owner, mine.Id))!.Items.Should().OnlyContain(i => i.Status == "Pending");
        (await Get(owner, second.Id))!.Items.Should().OnlyContain(i => i.Status == "Pending");
    }

    [Fact] // PX-205
    public async Task WithoutToken_BothEndpointsReturn401()
    {
        using var app = await StartAsync();
        var client = app.CreateClient();

        (await SetStatus(client, Guid.NewGuid(), Guid.NewGuid(), "Added")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Confirm(client, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // PX-206
    public async Task Confirm_WithEveryItemAddedOrRejected_SetsConfirmedAndTheTime()
    {
        var time = new SettableTime(new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero));
        using var app = await StartAsync(s => s.AddSingleton<TimeProvider>(time));
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        await SetAll(client, created, "Rejected");
        await SetStatus(client, created.Id, created.Items[0].Id, "Added");

        var response = await Confirm(client, created.Id);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await response.Content.ReadFromJsonAsync<PrescriptionDetail>())!;
        body.Status.Should().Be("Confirmed");
        body.ConfirmedAt.Should().Be(time.Now.UtcDateTime);
        body.Should().BeEquivalentTo(await Get(client, created.Id));
    }

    [Fact] // PX-207
    public async Task Confirm_Again_Returns200_WithTheFirstConfirmedAt()
    {
        // Ticks below one microsecond: PostgreSQL cannot store them, the two answers must still be equal.
        var time = new SettableTime(new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero).AddTicks(1234567));
        using var app = await StartAsync(s => s.AddSingleton<TimeProvider>(time));
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        await SetAll(client, created, "Added");
        var first = (await (await Confirm(client, created.Id)).Content.ReadFromJsonAsync<PrescriptionDetail>())!;
        time.Now = time.Now.AddHours(1);

        var response = await Confirm(client, created.Id);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<PrescriptionDetail>())!.ConfirmedAt.Should().Be(first.ConfirmedAt);
    }

    [Theory] // PX-208
    [InlineData("Pending")]
    [InlineData("Accepted")] // no endpoint sets it, so the test writes it to the database
    public async Task Confirm_WithAnUndecidedItem_Returns409_AndStaysReady(string status)
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        await SetAll(client, created, "Rejected");
        var itemId = created.Items[2].Id;
        await using (var db = app.CreateDbContext())
        {
            await db.PrescriptionItems.Where(i => i.Id == itemId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, Enum.Parse<PrescriptionItemStatus>(status)));
        }

        await ShouldBeError(await Confirm(client, created.Id), HttpStatusCode.Conflict);

        var after = (await Get(client, created.Id))!;
        after.Status.Should().Be("Ready");
        after.ConfirmedAt.Should().BeNull();
    }

    [Theory] // PX-209
    [InlineData(false, "Ready")]
    [InlineData(true, "Failed")]
    public async Task Confirm_ZeroItemsOrFailed_Returns409(bool fails, string expected)
    {
        using var app = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(fails ? new FailingReader() : new EmptyReader()));
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);

        await ShouldBeError(await Confirm(client, created.Id), HttpStatusCode.Conflict);

        (await Get(client, created.Id))!.Status.Should().Be(expected);
    }

    [Theory] // PX-210
    [InlineData(PrescriptionStatus.Draft)]
    [InlineData(PrescriptionStatus.Failed)]
    [InlineData(PrescriptionStatus.Confirmed)]
    public async Task SetStatus_WhenNotReady_Returns409(PrescriptionStatus prescriptionStatus)
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        await using (var db = app.CreateDbContext())
        {
            await db.Prescriptions.ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, prescriptionStatus));
        }

        await ShouldBeError(await SetStatus(client, created.Id, created.Items[0].Id, "Pending"), HttpStatusCode.Conflict);
    }

    // The next two tests play "the other request" by hand: they hold the row lock, send the real request, check that
    // it WAITS, change the data and commit. The request must then decide on the new data, not on what was there before.

    [Fact] // PX-211
    public async Task Confirm_WaitsForARunningItemChange_AndThenSeesThePendingItem()
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        await SetAll(client, created, "Rejected");

        var response = await SendWhileLockedAsync(created.Id, () => Confirm(client, created.Id),
            $"UPDATE prescription_items SET status = 'Pending' WHERE id = '{created.Items[0].Id}'");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Get(client, created.Id))!.Status.Should().Be("Ready");
    }

    [Fact] // PX-212
    public async Task SetStatus_WaitsForARunningConfirm_AndThenIsRefused()
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = await UploadAsync(client);
        await SetAll(client, created, "Rejected");

        var response = await SendWhileLockedAsync(created.Id, () => SetStatus(client, created.Id, created.Items[0].Id, "Pending"),
            $"UPDATE prescriptions SET status = 'Confirmed', confirmed_at = now() WHERE id = '{created.Id}'");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Get(client, created.Id))!.Items.Should().OnlyContain(i => i.Status == "Rejected");
    }

    [Fact] // PX-213
    public async Task ConfirmAndSetPendingAtTheSameTime_NeverLeaveAConfirmedPrescriptionWithAPendingItem()
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());

        for (var round = 0; round < 10; round++)
        {
            var created = await UploadAsync(client);
            await SetAll(client, created, "Rejected");

            var answers = await Task.WhenAll(Confirm(client, created.Id), SetStatus(client, created.Id, created.Items[0].Id, "Pending"));

            // Whoever comes first wins, the other one gets 409.
            answers.Select(a => a.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
            var after = (await Get(client, created.Id))!;
            if (after.Status == "Confirmed") after.Items.Should().NotContain(i => i.Status == "Pending");
        }
    }

    private async Task<HttpResponseMessage> SendWhileLockedAsync(Guid prescriptionId, Func<Task<HttpResponseMessage>> send, string change)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, $"SELECT id FROM prescriptions WHERE id = '{prescriptionId}' FOR UPDATE");

        var request = send();
        await WaitUntilBlockedAsync(request);

        await ExecuteAsync(connection, change);
        await transaction.CommitAsync();
        return await request;
    }

    // Asks PostgreSQL (on its own connection) until a session of this database waits for a lock.
    private async Task WaitUntilBlockedAsync(Task request)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if ((long)(await command.ExecuteScalarAsync())! > 0) return;
            request.IsCompleted.Should().BeFalse("the request must wait for the row lock");
            await Task.Delay(50);
        }
        Assert.Fail("The request never waited for the row lock.");
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
