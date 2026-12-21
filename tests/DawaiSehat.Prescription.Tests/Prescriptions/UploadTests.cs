using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Extraction;
using DawaiSehat.Prescription.Features.Prescriptions;
using DawaiSehat.Prescription.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DawaiSehat.Prescription.Tests.Prescriptions;

// Upload, read, image and delete with real tokens and a real PostgreSQL (Docker). The reader is always a fake.
[Collection("postgres")]
[Trait("Category", "Integration")]
public class UploadTests(PostgresFixture postgres)
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, 1, 2, 3, 4];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9];

    private static readonly Dictionary<string, string?> FakeReaderSettings = new()
    {
        ["PrescriptionReader:UseFake"] = "true",
        ["Gemini:ApiKey"] = "", // user-secrets may hold a real key on a developer machine: tests must never use it
    };

    private sealed class SettableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ThrowingReader(Exception error) : IPrescriptionReader
    {
        public string ModelName => "test-model";
        public Task<ReaderResult> ReadAsync(byte[] image, string contentType, CancellationToken ct) => throw error;
    }

    private sealed class FixedReader(IReadOnlyList<ExtractedMedicine> items) : IPrescriptionReader
    {
        public string ModelName => "test-model";
        public Task<ReaderResult> ReadAsync(byte[] image, string contentType, CancellationToken ct) =>
            Task.FromResult(new ReaderResult(items, "test-model", 10, 5));
    }

    private sealed class LogCollector : ILoggerProvider
    {
        public List<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Collecting(Lines);
        public void Dispose() { }

        private sealed class Collecting(List<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (lines) lines.Add(formatter(state, exception) + " " + exception);
            }
        }
    }

    private async Task<TestApp> StartAsync(Action<IServiceCollection>? services = null, Dictionary<string, string?>? settings = null) =>
        new(await postgres.CreateMigratedDatabaseAsync(), settings: settings ?? FakeReaderSettings, configureServices: services);

    private static MultipartFormDataContent Form(byte[] bytes, string contentType = "image/jpeg", string field = "file", string fileName = "rx.jpg")
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return new MultipartFormDataContent { { file, field, fileName } };
    }

    private static async Task<int> Count(TestApp app, Func<Data.PrescriptionDbContext, IQueryable<object>> query)
    {
        await using var db = app.CreateDbContext();
        return await query(db).CountAsync();
    }

    [Fact] // PX-132
    public async Task Upload_HappyPath_StoresImageItemsAndRun_AndReturns201WithItems()
    {
        var caregiver = Guid.NewGuid();
        using var app = await StartAsync();

        var response = await app.CreateClientFor(caregiver).PostAsync("/prescriptions", Form(Jpeg));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = (await response.Content.ReadFromJsonAsync<PrescriptionDetail>())!;
        response.Headers.Location!.ToString().Should().Be($"/prescriptions/{body.Id}");
        body.Status.Should().Be("Ready");
        body.ContentType.Should().Be("image/jpeg");
        body.SizeBytes.Should().Be(Jpeg.Length);
        body.Items.Should().HaveCount(3);
        body.Items[0].Should().Match<PrescriptionItemDto>(i =>
            i.Position == 1 && i.Name == "Metformin" && i.Strength == "500 mg" && i.TimesPerDay == 2 && i.FoodInstruction == "after food" && i.Status == "Pending");
        body.Items[2].Strength.Should().BeNull();

        await using var db = app.CreateDbContext();
        var stored = await db.Prescriptions.Include(p => p.Items).SingleAsync();
        stored.CaregiverId.Should().Be(caregiver);
        stored.Image.Should().Equal(Jpeg);
        stored.Items.Should().HaveCount(3);
        var run = await db.ExtractionRuns.SingleAsync();
        run.Model.Should().Be("fake-reader");
        run.ErrorType.Should().BeNull();
        run.PrescriptionId.Should().Be(stored.Id);
    }

    [Fact] // PX-133
    public async Task Upload_Png_IsAccepted()
    {
        using var app = await StartAsync();

        var response = await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(Png, "image/png", fileName: "rx.png"));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await response.Content.ReadFromJsonAsync<PrescriptionDetail>())!.ContentType.Should().Be("image/png");
    }

    [Fact] // PX-134
    public async Task Upload_WithoutToken_Returns401()
    {
        using var app = await StartAsync();

        (await app.CreateClient().PostAsync("/prescriptions", Form(Jpeg))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // PX-135
    public async Task Upload_TextFileNamedJpg_IsRejectedByTheMagicBytes_AndNothingIsStored()
    {
        using var app = await StartAsync();

        var response = await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form("hello, not an image"u8.ToArray()));

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await response.Content.ReadFromJsonAsync<ApiError>())!.Error.Should().NotBeNullOrWhiteSpace();
        (await Count(app, db => db.Prescriptions)).Should().Be(0);
    }

    [Fact] // PX-136
    public async Task Upload_PngBytesDeclaredAsJpeg_IsRejected()
    {
        using var app = await StartAsync();

        (await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(Png, "image/jpeg"))).StatusCode
            .Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Theory] // PX-137
    [InlineData("text/plain")]
    [InlineData("application/pdf")]
    [InlineData("image/gif")]
    public async Task Upload_WrongContentType_Returns415(string contentType)
    {
        using var app = await StartAsync();

        var response = await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(Jpeg, contentType));

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await Count(app, db => db.Prescriptions)).Should().Be(0);
    }

    [Fact] // PX-138
    public async Task Upload_EmptyFile_Returns400()
    {
        using var app = await StartAsync();

        (await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form([]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact] // PX-139
    public async Task Upload_MissingFileField_Returns400()
    {
        using var app = await StartAsync();

        var response = await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(Jpeg, field: "photo"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact] // PX-140
    public async Task Upload_NotMultipart_Returns415()
    {
        using var app = await StartAsync();

        var response = await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", JsonContent.Create(new { file = "x" }));

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact] // PX-141
    public async Task Upload_LargerThan5MB_Returns413_AndExactly5MBIsAccepted()
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        byte[] Big(int size) { var b = new byte[size]; Jpeg.CopyTo(b, 0); return b; }

        (await client.PostAsync("/prescriptions", Form(Big(UploadRules.MaxImageBytes + 1)))).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await client.PostAsync("/prescriptions", Form(Big(UploadRules.MaxImageBytes)))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Count(app, db => db.Prescriptions)).Should().Be(1);
    }

    [Fact] // PX-142
    public async Task Upload_DailyLimit_ThirdUploadGets429WithRetryAfter_OtherCaregiverAndNextDayAreFine()
    {
        var time = new SettableTime(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
        var settings = new Dictionary<string, string?>(FakeReaderSettings) { ["Prescriptions:DailyUploadLimit"] = "2" };
        using var app = await StartAsync(s => s.AddSingleton<TimeProvider>(time), settings);
        var (a, b) = (app.CreateClientFor(Guid.NewGuid()), app.CreateClientFor(Guid.NewGuid()));

        (await a.PostAsync("/prescriptions", Form(Jpeg))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await a.PostAsync("/prescriptions", Form(Jpeg))).StatusCode.Should().Be(HttpStatusCode.Created);
        var third = await a.PostAsync("/prescriptions", Form(Jpeg));

        third.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        third.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromHours(14)); // until 00:00 UTC
        (await Count(app, db => db.Prescriptions)).Should().Be(2);
        (await b.PostAsync("/prescriptions", Form(Jpeg))).StatusCode.Should().Be(HttpStatusCode.Created);

        time.Now = new DateTimeOffset(2026, 12, 21, 0, 0, 1, TimeSpan.Zero);
        (await a.PostAsync("/prescriptions", Form(Jpeg))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact] // PX-143
    public async Task Upload_DailyLimitZero_MeansOff()
    {
        var settings = new Dictionary<string, string?>(FakeReaderSettings) { ["Prescriptions:DailyUploadLimit"] = "0" };
        using var app = await StartAsync(settings: settings);
        var client = app.CreateClientFor(Guid.NewGuid());

        for (var i = 0; i < 3; i++) (await client.PostAsync("/prescriptions", Form(Jpeg))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact] // PX-144
    public async Task Upload_NoReaderConfigured_Returns503_AndStoresNothing()
    {
        var settings = new Dictionary<string, string?> { ["PrescriptionReader:UseFake"] = "false", ["Gemini:ApiKey"] = "" };
        using var app = await StartAsync(settings: settings); // the service starts fine without a reader

        var response = await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(Jpeg));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadFromJsonAsync<ApiError>())!.Error.Should().Be("Prescription reading is not configured.");
        (await Count(app, db => db.Prescriptions)).Should().Be(0);
        (await app.CreateClient().GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory] // PX-145
    [InlineData("reader", "ReaderTimeout")]
    [InlineData("other", "ReaderError")]
    public async Task Upload_ReaderFails_StatusFailedWithReason_RunRowWithErrorType_ImageKept_Still201(string kind, string expected)
    {
        Exception error = kind == "reader" ? new PrescriptionReaderException("ReaderTimeout", "timeout") : new InvalidOperationException("secret text Metformin");
        using var app = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(new ThrowingReader(error)));

        var response = await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(Jpeg));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = (await response.Content.ReadFromJsonAsync<PrescriptionDetail>())!;
        body.Status.Should().Be("Failed");
        body.FailureReason.Should().Be(expected);
        body.Items.Should().BeEmpty();
        await using var db = app.CreateDbContext();
        (await db.Prescriptions.SingleAsync()).Image.Should().Equal(Jpeg);
        var run = await db.ExtractionRuns.SingleAsync();
        run.ErrorType.Should().Be(expected);
        run.Model.Should().Be("test-model");
    }

    [Fact] // PX-146
    public async Task Upload_HugeOrInvalidReaderOutput_IsClamped()
    {
        var items = Enumerable.Range(1, 100).Select(i => new ExtractedMedicine($"  Med{i}\u0007 ", TimesPerDay: 99, Food: "with tea")).ToList();
        items.Insert(0, new ExtractedMedicine(new string('x', 500)));
        using var app = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(new FixedReader(items)));

        var response = await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(Jpeg));

        var body = (await response.Content.ReadFromJsonAsync<PrescriptionDetail>())!;
        body.Items.Should().HaveCount(30);
        body.Items[0].Name.Should().Be("Med1");
        body.Items.Should().OnlyContain(i => i.TimesPerDay == null && i.FoodInstruction == null);
        (await app.CreateDbContext().ExtractionRuns.SingleAsync()).InputTokens.Should().Be(10);
    }

    [Fact] // PX-147
    public async Task Get_ReturnsTheOwnPrescriptionWithItems_AndItAppearsInTheList()
    {
        var caregiver = Guid.NewGuid();
        using var app = await StartAsync();
        var client = app.CreateClientFor(caregiver);
        var created = (await (await client.PostAsync("/prescriptions", Form(Jpeg))).Content.ReadFromJsonAsync<PrescriptionDetail>())!;

        var one = await client.GetFromJsonAsync<PrescriptionDetail>($"/prescriptions/{created.Id}");
        var list = await client.GetFromJsonAsync<List<PrescriptionSummary>>("/prescriptions");

        one!.Items.Select(i => i.Name).Should().Equal("Metformin", "Amlodipine", "Panadol");
        list.Should().ContainSingle().Which.Id.Should().Be(created.Id);
    }

    [Fact] // PX-148
    public async Task AnotherCaregiver_GetsTheSame404_OnGetImageAndDelete_AndNothingIsDeleted()
    {
        using var app = await StartAsync();
        var created = (await (await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(Jpeg))).Content.ReadFromJsonAsync<PrescriptionDetail>())!;
        var other = app.CreateClientFor(Guid.NewGuid());
        var missing = Guid.NewGuid();

        foreach (var url in new[] { $"/prescriptions/{created.Id}", $"/prescriptions/{created.Id}/image" })
        {
            var foreign = await other.GetAsync(url);
            var absent = await other.GetAsync(url.Replace(created.Id.ToString(), missing.ToString()));
            foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
            absent.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await foreign.Content.ReadAsStringAsync()).Should().Be(await absent.Content.ReadAsStringAsync());
        }
        (await other.DeleteAsync($"/prescriptions/{created.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Count(app, db => db.Prescriptions)).Should().Be(1);
    }

    [Fact] // PX-149
    public async Task Unauthenticated_GetImageAndDelete_Return401()
    {
        using var app = await StartAsync();
        var id = Guid.NewGuid();

        (await app.CreateClient().GetAsync($"/prescriptions/{id}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.CreateClient().GetAsync($"/prescriptions/{id}/image")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.CreateClient().DeleteAsync($"/prescriptions/{id}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // PX-150
    public async Task Image_ReturnsTheBytesWithTheStoredTypeAndPrivateHeaders()
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = (await (await client.PostAsync("/prescriptions", Form(Png, "image/png"))).Content.ReadFromJsonAsync<PrescriptionDetail>())!;

        var response = await client.GetAsync($"/prescriptions/{created.Id}/image");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.CacheControl.Private.Should().BeTrue();
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle().Which.Should().Be("nosniff");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(Png);
    }

    [Fact] // PX-151
    public async Task Delete_Returns204_AndRemovesItemsAndRunsToo()
    {
        using var app = await StartAsync();
        var client = app.CreateClientFor(Guid.NewGuid());
        var created = (await (await client.PostAsync("/prescriptions", Form(Jpeg))).Content.ReadFromJsonAsync<PrescriptionDetail>())!;
        (await Count(app, db => db.PrescriptionItems)).Should().Be(3);

        (await client.DeleteAsync($"/prescriptions/{created.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await Count(app, db => db.Prescriptions)).Should().Be(0);
        (await Count(app, db => db.PrescriptionItems)).Should().Be(0);
        (await Count(app, db => db.ExtractionRuns)).Should().Be(0);
        (await client.GetAsync($"/prescriptions/{created.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"/prescriptions/{created.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact] // PX-152
    public async Task Logs_NeverContainExtractedNamesOrImageBytes()
    {
        var logs = new LogCollector();
        var secretImage = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.Concat("SECRETPIXELS"u8.ToArray()).ToArray();
        using var app = await StartAsync(s => s.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace)));
        var client = app.CreateClientFor(Guid.NewGuid());

        await client.PostAsync("/prescriptions", Form(secretImage));
        var failing = await StartAsync(s =>
        {
            s.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            s.AddSingleton<IPrescriptionReader>(new ThrowingReader(new InvalidOperationException("Metformin")));
        });
        await failing.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(secretImage));
        failing.Dispose();

        logs.Lines.Should().Contain(l => l.Contains("uploaded")); // the test really captured something
        logs.Lines.Should().NotContain(l => l.Contains("Metformin") || l.Contains("Amlodipine") || l.Contains("Panadol") || l.Contains("SECRETPIXELS")
            || l.Contains(Convert.ToBase64String(secretImage)));
    }

    private static Dictionary<string, string?> WithLimit(int limit) =>
        new(FakeReaderSettings) { ["Prescriptions:DailyUploadLimit"] = limit.ToString() };

    [Fact] // PX-156
    public async Task Upload_TenParallelUploadsWithLimit3_ExactlyThreeSucceed()
    {
        using var app = await StartAsync(settings: WithLimit(3));
        var client = app.CreateClientFor(Guid.NewGuid());

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => client.PostAsync("/prescriptions", Form(Jpeg))));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(3);
        responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests).Should().Be(7);
        (await Count(app, db => db.Prescriptions)).Should().Be(3);
        (await app.CreateDbContext().UploadCounters.SingleAsync()).Count.Should().Be(3);
    }

    [Fact] // PX-157
    public async Task Delete_DoesNotGiveTheDailyPlaceBack()
    {
        using var app = await StartAsync(settings: WithLimit(2));
        var client = app.CreateClientFor(Guid.NewGuid());
        var first = (await (await client.PostAsync("/prescriptions", Form(Jpeg))).Content.ReadFromJsonAsync<PrescriptionDetail>())!;
        (await client.DeleteAsync($"/prescriptions/{first.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await client.PostAsync("/prescriptions", Form(Jpeg))).StatusCode.Should().Be(HttpStatusCode.Created);
        var third = await client.PostAsync("/prescriptions", Form(Jpeg));

        third.StatusCode.Should().Be(HttpStatusCode.TooManyRequests); // two uploads were made today, one was deleted
    }

    [Fact] // PX-158
    public async Task List_ShowsOnlyTheCallersOwnPrescriptions()
    {
        using var app = await StartAsync();
        var (a, b) = (app.CreateClientFor(Guid.NewGuid()), app.CreateClientFor(Guid.NewGuid()));
        await a.PostAsync("/prescriptions", Form(Jpeg));

        (await b.GetFromJsonAsync<List<PrescriptionSummary>>("/prescriptions")).Should().BeEmpty();
        (await a.GetFromJsonAsync<List<PrescriptionSummary>>("/prescriptions")).Should().ContainSingle();
    }

    // TestServer has no Kestrel limit (IHttpMaxRequestBodySizeFeature is read-only or missing there), so this test shows that a
    // body over 6 MB never ends as a stored prescription (the 5 MB file rule answers 413). The 6 MB feature itself is verified
    // only against Kestrel by hand (see the test plan, PX-159).
    [Fact] // PX-159
    public async Task Upload_BodyOver6MB_Returns413_AndStoresNothing()
    {
        using var app = await StartAsync();
        var body = new byte[7 * 1024 * 1024];
        Jpeg.CopyTo(body, 0);

        var response = await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(body));

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await Count(app, db => db.Prescriptions)).Should().Be(0);
    }

    [Fact] // PX-160
    public async Task Upload_AtTheDailyLimit_AnswersBeforeTheBodyIsChecked()
    {
        using var app = await StartAsync(settings: WithLimit(1));
        var client = app.CreateClientFor(Guid.NewGuid());
        await client.PostAsync("/prescriptions", Form(Jpeg));

        var response = await client.PostAsync("/prescriptions", Form("not an image"u8.ToArray())); // would be 415 if the body was looked at first

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact] // PX-161
    public async Task Upload_RejectedFiles_DoNotUseUpTheDailyPlace()
    {
        using var app = await StartAsync(settings: WithLimit(1));
        var client = app.CreateClientFor(Guid.NewGuid());

        (await client.PostAsync("/prescriptions", Form("not an image"u8.ToArray()))).StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await client.PostAsync("/prescriptions", Form([]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await client.PostAsync("/prescriptions", Form(Jpeg))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact] // PX-162
    public async Task Upload_UnknownReaderErrorType_IsStoredAsReaderError()
    {
        var error = new PrescriptionReaderException("Weird Metformin free text", "x");
        using var app = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(new ThrowingReader(error)));

        var response = await app.CreateClientFor(Guid.NewGuid()).PostAsync("/prescriptions", Form(Jpeg));

        (await response.Content.ReadFromJsonAsync<PrescriptionDetail>())!.FailureReason.Should().Be("ReaderError");
        (await app.CreateDbContext().ExtractionRuns.SingleAsync()).ErrorType.Should().Be("ReaderError");
    }
}
