using DawaiSehat.Prescription.Data;
using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Catalog;
using DawaiSehat.Prescription.Features.Embeddings;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace DawaiSehat.Prescription.Tests.Integration;

// Real PostgreSQL with pgvector via Testcontainers; Docker must be running.
[Collection("postgres")]
[Trait("Category", "Integration")]
public class EmbeddingModelTests(PostgresFixture postgres)
{
    // Another "model": same vectors as the fake one, but it reports another model id (like switching to Gemini).
    private sealed class OtherModelGenerator(string modelId) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public List<EmbeddingGenerationOptions?> OptionsSeen { get; } = [];

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            OptionsSeen.Add(options);
            var result = new GeneratedEmbeddings<Embedding<float>>();
            foreach (var v in values) result.Add(new Embedding<float>(FakeEmbeddingGenerator.Embed("other " + v)));
            return Task.FromResult(result);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata) ? new EmbeddingGeneratorMetadata("other", null, modelId, 768) : null;

        public void Dispose() { }
    }

    private static CatalogSeeder Seeder(PrescriptionDbContext db, IEmbeddingGenerator<string, Embedding<float>>? generator) =>
        new(db, NullLogger<CatalogSeeder>.Instance, generator);

    [Fact] // PX-96
    public async Task Seed_WithAnotherModelId_ReEmbedsEveryRow()
    {
        var rows = CatalogLoader.LoadEmbedded();
        await using var db = PostgresFixture.CreateContext(await postgres.CreateMigratedDatabaseAsync());
        await Seeder(db, new FakeEmbeddingGenerator()).SeedAsync(rows);
        var other = new OtherModelGenerator("gemini-embedding-001");

        var result = await Seeder(db, other).SeedAsync(rows);

        result.Embedded.Should().Be(rows.Count);
        (await db.MedicineCatalog.AsNoTracking().CountAsync(x => x.EmbeddingModel == "gemini-embedding-001")).Should().Be(rows.Count);
    }

    [Fact] // PX-97
    public async Task Seed_WithTheSameModelId_KeepsTheVectors()
    {
        var rows = CatalogLoader.LoadEmbedded();
        await using var db = PostgresFixture.CreateContext(await postgres.CreateMigratedDatabaseAsync());
        await Seeder(db, new FakeEmbeddingGenerator()).SeedAsync(rows);
        (await db.MedicineCatalog.AsNoTracking().CountAsync(x => x.EmbeddingModel == FakeEmbeddingGenerator.ModelId)).Should().Be(rows.Count);

        var result = await Seeder(db, new FakeEmbeddingGenerator()).SeedAsync(rows);

        result.Embedded.Should().Be(0);
    }

    [Fact] // PX-98
    public async Task Seed_RowsWithEmbeddingButNoModel_AreEmbeddedAgain()
    {
        // The state of a catalog embedded before the embedding_model column existed.
        var rows = CatalogLoader.LoadEmbedded();
        await using var db = PostgresFixture.CreateContext(await postgres.CreateMigratedDatabaseAsync());
        await Seeder(db, new FakeEmbeddingGenerator()).SeedAsync(rows);
        await db.Database.ExecuteSqlRawAsync("UPDATE medicine_catalog SET embedding_model = NULL");

        var result = await Seeder(db, new FakeEmbeddingGenerator()).SeedAsync(rows);

        result.Embedded.Should().Be(rows.Count);
    }

    [Fact] // PX-99
    public async Task Seed_AsksForTheDocumentTaskType()
    {
        await using var db = PostgresFixture.CreateContext(await postgres.CreateMigratedDatabaseAsync());
        var generator = new OtherModelGenerator("m");

        await Seeder(db, generator).SeedAsync(CatalogLoader.LoadEmbedded().Take(3).ToList());

        generator.OptionsSeen.Should().OnlyContain(o => (string?)o!.AdditionalProperties![EmbeddingDefaults.TaskTypeKey] == "RETRIEVAL_DOCUMENT");
    }

    [Fact] // PX-100
    public async Task SeedCommand_OnUnmigratedDatabase_ReturnsExitCode1WithAShortHint()
    {
        await using var db = PostgresFixture.CreateContext(await postgres.CreateEmptyDatabaseAsync()); // no tables
        var error = new StringWriter();

        var exitCode = await SeedCommand.RunAsync(Seeder(db, null), error, NullLogger.Instance);

        exitCode.Should().Be(1);
        error.ToString().Should().Contain("--migrate").And.NotContain(" at ").And.NotContain("Exception");
    }

    [Fact] // PX-101
    public async Task SeedCommand_Success_ReturnsExitCode0()
    {
        await using var db = PostgresFixture.CreateContext(await postgres.CreateMigratedDatabaseAsync());

        var exitCode = await SeedCommand.RunAsync(Seeder(db, null), new StringWriter(), NullLogger.Instance);

        exitCode.Should().Be(0);
        (await db.MedicineCatalog.CountAsync()).Should().BeGreaterThanOrEqualTo(120);
    }
}
