using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DawaiSehat.Prescription.Data;
using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Catalog;
using DawaiSehat.Prescription.Features.Embeddings;
using DawaiSehat.Prescription.Features.Extraction;
using DawaiSehat.Prescription.Features.Matching;
using DawaiSehat.Prescription.Features.Prescriptions;
using DawaiSehat.Prescription.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace DawaiSehat.Prescription.Tests.Matching;

// Real PostgreSQL (Docker) with the real catalog file. Embeddings are always the fake; Gemini is never called.
[Collection("postgres")]
[Trait("Category", "Integration")]
public class MatchingIntegrationTests(PostgresFixture postgres, ITestOutputHelper output)
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, 1, 2, 3, 4];

    private static readonly Dictionary<string, string?> Settings = new()
    {
        ["PrescriptionReader:UseFake"] = "true",
        ["Embeddings:UseFake"] = "true",
        ["Gemini:ApiKey"] = "",
    };

    /// <summary>The fake generator, counting calls and remembering the task type; can be told to fail.</summary>
    private sealed class SpyGenerator(bool fail = false) : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly FakeEmbeddingGenerator _inner = new();
        public List<(int Count, object? TaskType)> Calls { get; } = [];

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = values.ToList();
            Calls.Add((list.Count, options?.AdditionalProperties?[EmbeddingDefaults.TaskTypeKey]));
            return fail ? throw new InvalidOperationException("secret " + string.Join(",", list)) : _inner.GenerateAsync(list, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);
        public void Dispose() { }
    }

    private sealed class FixedReader(params ExtractedMedicine[] items) : IPrescriptionReader
    {
        public string ModelName => "test-reader";
        public Task<ReaderResult> ReadAsync(byte[] image, string contentType, CancellationToken ct) =>
            Task.FromResult(new ReaderResult(items, "test-reader", 10, 5));
    }

    /// <summary>An "AI" matcher for tests: fails, or returns a chosen id and confidence for every item.</summary>
    private sealed class StubMatcher(Func<ItemToMatch, MatchChoice>? choose = null) : IMedicineMatcher
    {
        public string? ModelName => "stub-model";
        public Task<MatcherResult> ChooseAsync(IReadOnlyList<ItemToMatch> items, CancellationToken ct) => choose is null
            ? throw new MedicineMatcherException("MatcherTimeout", "failed")
            : Task.FromResult(new MatcherResult(items.Select(choose).ToList(), "stub-model", 7, 3));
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

    private async Task<string> SeededDatabaseAsync()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);
        await new CatalogSeeder(db, NullLogger<CatalogSeeder>.Instance, new FakeEmbeddingGenerator()).SeedAsync(CatalogLoader.LoadEmbedded());
        return connectionString;
    }

    private static CandidateRetriever Retriever(PrescriptionDbContext db, IEmbeddingGenerator<string, Embedding<float>>? generator) =>
        new(db, NullLogger<CandidateRetriever>.Instance, generator);

    [Fact] // PX-176
    public async Task Retrieve_OneEmbeddingCallForAllItems_UnionOfVectorAndSpelling()
    {
        await using var db = PostgresFixture.CreateContext(await SeededDatabaseAsync());
        var spy = new SpyGenerator();

        var result = await Retriever(db, spy).RetrieveAsync([MatchQuery.From("Glucophag", "500mg"), MatchQuery.From("Norvsc", null)], default);

        spy.Calls.Should().Equal((2, EmbeddingDefaults.TaskTypeQuery));
        result.Should().HaveCount(2);
        result[0].Should().Contain(c => c.BrandName == "Glucophage" && c.Strength == "500 mg");
        result[1].Should().Contain(c => c.BrandName == "Norvasc");
        result.Should().AllSatisfy(list =>
        {
            list.Count.Should().BeInRange(1, 2 * CandidateRetriever.PerSearch);
            list.Select(c => c.Id).Should().OnlyHaveUniqueItems();
        });
    }

    [Fact] // PX-177
    public async Task Retrieve_WithoutGeneratorOrWhenItFails_UsesSpellingOnly()
    {
        await using var db = PostgresFixture.CreateContext(await SeededDatabaseAsync());
        var queries = new[] { MatchQuery.From("Glucophag", "500mg") };

        var withoutGenerator = (await Retriever(db, null).RetrieveAsync(queries, default))[0];
        var failing = (await Retriever(db, new SpyGenerator(fail: true)).RetrieveAsync(queries, default))[0];

        withoutGenerator.Should().NotBeEmpty();
        withoutGenerator.Count.Should().BeLessThanOrEqualTo(CandidateRetriever.PerSearch);
        failing.Should().Equal(withoutGenerator);
    }

    [Fact] // PX-178
    public async Task Retrieve_VectorSearchUsesOnlyRowsOfTheSameModel()
    {
        await using var db = PostgresFixture.CreateContext(await SeededDatabaseAsync());
        var nothingAlike = new[] { MatchQuery.From("qqqq", null) }; // no spelling candidates: only the vector search can answer

        (await Retriever(db, new FakeEmbeddingGenerator()).RetrieveAsync(nothingAlike, default))[0].Should().HaveCount(CandidateRetriever.PerSearch);

        await db.Database.ExecuteSqlRawAsync("UPDATE medicine_catalog SET embedding_model = 'another-model'");
        (await Retriever(db, new FakeEmbeddingGenerator()).RetrieveAsync(nothingAlike, default))[0].Should().BeEmpty();
    }

    private static async Task<PrescriptionDetail> UploadAsync(HttpClient client)
    {
        var file = new ByteArrayContent(Jpeg);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("image/jpeg");
        var response = await client.PostAsync("/prescriptions", new MultipartFormDataContent { { file, "file", "rx.jpg" } });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<PrescriptionDetail>())!;
    }

    private async Task<(TestApp App, HttpClient Client)> StartAsync(
        Action<IServiceCollection>? services = null, Dictionary<string, string?>? settings = null)
    {
        var app = new TestApp(await SeededDatabaseAsync(), settings: settings ?? Settings, configureServices: services);
        return (app, app.CreateClientFor(Guid.NewGuid()));
    }

    [Fact] // PX-179
    public async Task Upload_ShowsMatches_AndGetReturnsTheSame_WithoutChangingWhatWasRead()
    {
        var reader = new FixedReader(new("Glucophag", "500mg"), new("Norvsc", "20 mg"), new("Zzzzqqq"));
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader), new(Settings) { ["Embeddings:UseFake"] = "false" });
        using var _ = app;

        var created = await UploadAsync(client);

        var glucophage = created.Items[0];
        glucophage.Name.Should().Be("Glucophag");
        glucophage.Strength.Should().Be("500mg");
        glucophage.Match!.BrandName.Should().Be("Glucophage");
        glucophage.Match.Strength.Should().Be("500 mg");
        glucophage.Match.GenericName.Should().Be("Metformin");
        glucophage.Match.StrengthMismatch.Should().BeFalse();
        glucophage.Match.LowConfidence.Should().Be(glucophage.Match.Confidence < 0.7);

        var norvasc = created.Items[1];
        norvasc.Strength.Should().Be("20 mg"); // as read, although the catalog only has 5 and 10 mg
        norvasc.Match!.BrandName.Should().Be("Norvasc");
        norvasc.Match.StrengthMismatch.Should().BeTrue();
        norvasc.Match.Confidence.Should().BeLessThanOrEqualTo(0.5);
        norvasc.Match.LowConfidence.Should().BeTrue();

        created.Items[2].Match.Should().BeNull();

        var again = await client.GetFromJsonAsync<PrescriptionDetail>($"/prescriptions/{created.Id}");
        again!.Items.Select(i => i.Match).Should().Equal(created.Items.Select(i => i.Match));
        await using var db = app.CreateDbContext();
        (await db.ExtractionRuns.CountAsync()).Should().Be(1); // the score matcher is not an AI call
    }

    [Fact] // PX-180
    public async Task Upload_LowConfidenceThresholdIsASetting()
    {
        var reader = new FixedReader(new ExtractedMedicine("Glucophag", "500mg"));
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader),
            new(Settings) { ["Prescriptions:LowConfidenceThreshold"] = "1" });
        using var _ = app;

        (await UploadAsync(client)).Items[0].Match!.LowConfidence.Should().BeTrue();
    }

    [Fact] // PX-181
    public async Task Upload_AiMatcher_WritesARun_AndAnIdThatIsNotACandidateIsDropped()
    {
        var reader = new FixedReader(new("Glucophage", "500 mg"), new("Norvasc", "5 mg"));
        var matcher = new StubMatcher(item => item.Name == "Glucophage"
            ? new MatchChoice(item.Candidates.First(c => c.BrandName == "Glucophage" && c.Strength == "500 mg").Id, 0.95)
            : new MatchChoice(Guid.NewGuid(), 0.95));
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader).AddSingleton<IMedicineMatcher>(matcher));
        using var _ = app;

        var created = await UploadAsync(client);

        created.Items[0].Match!.Confidence.Should().Be(0.95);
        created.Items[0].Match!.LowConfidence.Should().BeFalse();
        created.Items[1].Match.Should().BeNull();
        await using var db = app.CreateDbContext();
        var run = await db.ExtractionRuns.SingleAsync(r => r.Model == "stub-model");
        (run.InputTokens, run.OutputTokens, run.ErrorType).Should().Be((7, 3, null));
    }

    [Fact] // PX-182
    public async Task Upload_AiMatcherFails_StaysReady_FallsBackToSpelling_AndRecordsTheError()
    {
        var reader = new FixedReader(new ExtractedMedicine("Glucophage", "500 mg"));
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader).AddSingleton<IMedicineMatcher>(new StubMatcher()));
        using var _ = app;

        var created = await UploadAsync(client);

        created.Status.Should().Be("Ready");
        created.Items[0].Match!.BrandName.Should().Be("Glucophage");
        await using var db = app.CreateDbContext();
        (await db.ExtractionRuns.SingleAsync(r => r.Model == "stub-model")).ErrorType.Should().Be("MatcherTimeout");
    }

    [Fact] // PX-183
    public async Task Upload_MatchingBreaks_StaysReady_ItemsUnmatched_AndNoContentInLogs()
    {
        var reader = new FixedReader(new ExtractedMedicine("Glucophagesecret", "500 mg"));
        var logs = new LogCollector();
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader)
            .AddSingleton<ILoggerProvider>(logs));
        using var _ = app;
        await using (var db = app.CreateDbContext()) await db.Database.ExecuteSqlRawAsync("ALTER TABLE medicine_catalog RENAME COLUMN search_text TO gone");

        var created = await UploadAsync(client);

        created.Status.Should().Be("Ready");
        created.Items.Should().ContainSingle().Which.Match.Should().BeNull();
        logs.Lines.Should().Contain(l => l.Contains("Matching failed"));
        string.Join('\n', logs.Lines).Should().NotContainEquivalentOf("Glucophagesecret");
    }

    [Fact] // PX-184
    public async Task Upload_EmbeddingAndMatcherFail_NoContentInLogs()
    {
        var reader = new FixedReader(new ExtractedMedicine("Glucophagesecret", "500 mg"));
        var logs = new LogCollector();
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader)
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new SpyGenerator(fail: true))
            .AddSingleton<IMedicineMatcher>(new StubMatcher())
            .AddSingleton<ILoggerProvider>(logs));
        using var _ = app;

        (await UploadAsync(client)).Status.Should().Be("Ready");

        logs.Lines.Should().Contain(l => l.Contains("Query embedding failed"));
        logs.Lines.Should().Contain(l => l.Contains("Matcher call failed"));
        string.Join('\n', logs.Lines).Should().NotContainEquivalentOf("Glucophagesecret");
    }

    [Fact] // PX-193
    public async Task Upload_FlagsNoStrength_WrongForm_AndStrengthInsideTheName()
    {
        var reader = new FixedReader(new("Metformin"), new("Tab. Paracetamol"), new("Syp Glucophage", "500 mg"), new("Glucophage 850"));
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader));
        using var _ = app;

        var created = await UploadAsync(client);

        foreach (var item in created.Items.Take(2))
        {
            item.Match!.StrengthUnverified.Should().BeTrue(item.Name);
            item.Match.Confidence.Should().BeLessThanOrEqualTo(0.5);
            item.Match.LowConfidence.Should().BeTrue();
        }
        created.Items[1].Match!.FormMismatch.Should().BeFalse();

        created.Items[2].Match!.FormMismatch.Should().BeTrue();
        created.Items[2].Match!.LowConfidence.Should().BeTrue();

        var inName = created.Items[3];
        inName.Name.Should().Be("Glucophage 850"); // the read text is not rewritten
        inName.Strength.Should().BeNull();
        inName.Match!.Strength.Should().Be("850 mg");
        inName.Match.StrengthMismatch.Should().BeFalse();
        inName.Match.StrengthUnverified.Should().BeFalse();

        var again = await client.GetFromJsonAsync<PrescriptionDetail>($"/prescriptions/{created.Id}");
        again!.Items.Select(i => i.Match).Should().Equal(created.Items.Select(i => i.Match));
    }

    [Fact] // PX-194
    public async Task Upload_AiSureAboutAnUnlikeName_IsCapped()
    {
        var reader = new FixedReader(new ExtractedMedicine("qqqq", "500 mg"));
        var matcher = new StubMatcher(item => new MatchChoice(item.Candidates[0].Id, 1));
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader).AddSingleton<IMedicineMatcher>(matcher));
        using var _ = app;

        var match = (await UploadAsync(client)).Items[0].Match!;

        match.Confidence.Should().BeLessThanOrEqualTo(0.5);
        match.LowConfidence.Should().BeTrue();
    }

    /// <summary>An "AI" matcher that never answers until its token is cancelled.</summary>
    private sealed class SlowMatcher : IMedicineMatcher
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? ModelName => "slow-model";

        public async Task<MatcherResult> ChooseAsync(IReadOnlyList<ItemToMatch> items, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact] // PX-195
    public async Task Upload_SlowMatcher_EndsAtTheTimeBudget_AndFallsBackToSpelling()
    {
        var reader = new FixedReader(new ExtractedMedicine("Glucophage", "500 mg"));
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader)
            .AddSingleton<IMedicineMatcher>(new SlowMatcher())
            .AddSingleton(new MatchingBudget(TimeSpan.FromSeconds(1))));
        using var _ = app;

        var created = await UploadAsync(client);

        created.Status.Should().Be("Ready");
        created.Items[0].Match!.BrandName.Should().Be("Glucophage");
        await using var db = app.CreateDbContext();
        (await db.ExtractionRuns.SingleAsync(r => r.Model == "slow-model")).ErrorType.Should().Be("MatcherTimeout");
    }

    [Fact] // PX-196
    public async Task Upload_CallerDisconnectsWhileMatching_TheDraftIsStillMatched()
    {
        var reader = new FixedReader(new ExtractedMedicine("Glucophage", "500 mg"));
        var matcher = new SlowMatcher();
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader)
            .AddSingleton<IMedicineMatcher>(matcher)
            .AddSingleton(new MatchingBudget(TimeSpan.FromSeconds(3))));
        using var _ = app;
        using var caller = new CancellationTokenSource();
        var file = new ByteArrayContent(Jpeg);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("image/jpeg");

        var upload = client.PostAsync("/prescriptions", new MultipartFormDataContent { { file, "file", "rx.jpg" } }, caller.Token);
        await matcher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);

        await using var db = app.CreateDbContext();
        for (var i = 0; i < 100 && !await db.ExtractionRuns.AnyAsync(r => r.Model == "slow-model"); i++) await Task.Delay(200);
        (await db.ExtractionRuns.SingleAsync(r => r.Model == "slow-model")).ErrorType.Should().Be("MatcherTimeout");
        (await db.PrescriptionItems.SingleAsync()).MatchedMedicineId.Should().NotBeNull();
    }

    private sealed class HangingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly FakeEmbeddingGenerator _inner = new();

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return [];
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);
        public void Dispose() { }
    }

    [Fact] // PX-197
    public async Task Upload_HangingEmbedding_EndsAtTheTimeBudget_AndUsesSpelling()
    {
        var reader = new FixedReader(new ExtractedMedicine("Glucophage", "500 mg"));
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader)
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new HangingGenerator())
            .AddSingleton(new MatchingBudget(TimeSpan.FromSeconds(1))));
        using var _ = app;

        (await UploadAsync(client)).Items[0].Match!.BrandName.Should().Be("Glucophage");
    }

    // Names that are NOT in the catalog, several of them look like one that is. Written before measuring, SYNTHETIC.
    // Each passes when nothing is suggested or the suggestion is shown as low confidence.
    private static readonly (string Name, string? Strength)[] Unknown =
    [
        ("Concerta", "5 mg"), ("Nexavar", "40mg"), ("Celexa", "200 mg"), ("Zantac", "10mg"), ("Losec", "20 mg"),
        ("Amlocard", "5mg"), ("Xanax", "0.5 mg"), ("Metformax", "500mg"), ("Lasoride", "40mg"), ("Brufex", "400mg"),
    ];

    private const int MinimumRejected = 10; // measured 10 of 10 on the first run

    [Fact] // PX-198
    public async Task Evaluation_UnknownNames_AreNotPresentedConfidently()
    {
        var reader = new FixedReader(Unknown.Select(x => new ExtractedMedicine(x.Name, x.Strength)).ToArray());
        var (app, client) = await StartAsync(s => s.AddSingleton<IPrescriptionReader>(reader), new(Settings) { ["Embeddings:UseFake"] = "true" });
        using var _ = app;

        var items = (await UploadAsync(client)).Items;

        foreach (var item in items.Where(i => i.Match is { LowConfidence: false }))
        {
            output.WriteLine($"confident: {item.Name} -> {item.Match!.BrandName} {item.Match.Confidence:0.00}");
        }
        var rejected = items.Count(i => i.Match is null or { LowConfidence: true });
        output.WriteLine($"unknown names not presented confidently: {rejected}/{Unknown.Length} (no match: {items.Count(i => i.Match is null)})");
        rejected.Should().BeGreaterThanOrEqualTo(MinimumRejected);
    }

    // Written before the first measurement and not tuned afterwards. SYNTHETIC misspellings and short forms made up for
    // this test, not names from real prescriptions.
    private static readonly (string Name, string? Strength, string Brand)[] Labelled =
    [
        ("Glucophag", "500mg", "Glucophage"),
        ("Glucofage", "850 mg", "Glucophage"),
        ("Norvsc", "5mg", "Norvasc"),
        ("Paracetmol", "500mg", "Paracetamol"),
        ("Risk", "20", "Risek"),
        ("Panadl", null, "Panadol"),
        ("Lipitr", "20 mg", "Lipitor"),
        ("Augmentn", "625mg", "Augmentin"),
        ("Brufn", "400mg", "Brufen"),
        ("Concr", "5 mg", "Concor"),
        ("Diamicrn MR", "60mg", "Diamicron MR"),
        ("Amryl", "2mg", "Amaryl"),
        ("Zestrl", "10 mg", "Zestril"),
        ("Lasx", "40mg", "Lasix"),
        ("Ventoln", null, "Ventolin"),
        ("Tab. Loprn", "75mg", "Loprin"),
        ("Nexum", "40mg", "Nexium"),
        ("Cipraxin", "500 mg", "Ciproxin"),
        ("Zyrtek", "10mg", "Zyrtec"),
        ("Eltroxn", "50mcg", "Eltroxin"),
        ("Flagil", "400mg", "Flagyl"),
        ("Ponstan Fort", "500mg", "Ponstan Forte"),
    ];

    /// <summary>The share of correct brands measured on this set (see docs/testing/test-report.md).</summary>
    private const int MinimumCorrect = 22; // measured 22 of 22 on the first run

    [Fact] // PX-185
    public async Task Evaluation_LabelledNames_TopOneBrandAccuracy()
    {
        await using var db = PostgresFixture.CreateContext(await SeededDatabaseAsync());
        var candidates = await Retriever(db, new FakeEmbeddingGenerator())
            .RetrieveAsync(Labelled.Select(x => MatchQuery.From(x.Name, x.Strength)).ToList(), default);
        var items = Labelled.Select((x, i) => new ItemToMatch(MatchQuery.From(x.Name, x.Strength).Name, x.Strength, candidates[i])).ToList();

        var choices = (await new ScoreMatcher().ChooseAsync(items, default)).Choices;

        var correct = 0;
        for (var i = 0; i < Labelled.Length; i++)
        {
            var chosen = candidates[i].FirstOrDefault(c => c.Id == choices[i].CandidateId);
            if (chosen?.BrandName == Labelled[i].Brand) correct++;
            else output.WriteLine($"miss: {Labelled[i].Name} -> {chosen?.BrandName ?? "(none)"}, expected {Labelled[i].Brand}");
        }
        output.WriteLine($"top-1 brand accuracy: {correct}/{Labelled.Length}");
        output.WriteLine($"spelling score at or above 0.7: {choices.Count(c => c.Confidence >= 0.7)}/{Labelled.Length}");

        correct.Should().BeGreaterThanOrEqualTo(MinimumCorrect);
    }
}
