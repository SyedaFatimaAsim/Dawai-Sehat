using DawaiSehat.Prescription.Data;
using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Catalog;
using DawaiSehat.Prescription.Features.Embeddings;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace DawaiSehat.Prescription.Tests.Integration;

// Real PostgreSQL with pgvector via Testcontainers; Docker must be running. Embeddings come from the fake generator.
[Collection("postgres")]
[Trait("Category", "Integration")]
public class CatalogSeederTests(PostgresFixture postgres)
{
    private static CatalogSeeder Seeder(PrescriptionDbContext db, bool withGenerator = true) =>
        new(db, NullLogger<CatalogSeeder>.Instance, withGenerator ? new FakeEmbeddingGenerator() : null);

    private static CatalogRow Row(string brand, string generic, string strength, string form) =>
        new(brand, generic, strength, form, CatalogCsv.BuildSearchText(brand, generic, strength, form));

    private async Task<(PrescriptionDbContext Db, CatalogSeeder Seeder)> SeededWithEmbeddedCatalog()
    {
        var db = PostgresFixture.CreateContext(await postgres.CreateMigratedDatabaseAsync());
        var seeder = Seeder(db);
        await seeder.SeedAsync(CatalogLoader.LoadEmbedded());
        return (db, seeder);
    }

    [Fact] // PX-68
    public async Task Seed_TwiceWithTheEmbeddedCatalog_GivesTheSameRowCount()
    {
        var rows = CatalogLoader.LoadEmbedded();
        await using var db = PostgresFixture.CreateContext(await postgres.CreateMigratedDatabaseAsync());

        await Seeder(db).SeedAsync(rows);
        var second = await Seeder(db).SeedAsync(rows);

        (await db.MedicineCatalog.CountAsync()).Should().Be(rows.Count);
        second.Embedded.Should().Be(0); // nothing changed, so nothing is embedded again
    }

    [Fact] // PX-69
    public async Task Seed_WithGenerator_FillsEveryEmbeddingWith768Numbers()
    {
        var (db, _) = await SeededWithEmbeddedCatalog();
        await using var _ = db;

        (await db.MedicineCatalog.CountAsync(x => x.Embedding == null)).Should().Be(0);
        (await db.MedicineCatalog.AsNoTracking().FirstAsync()).Embedding!.ToArray().Should().HaveCount(768);
    }

    [Fact] // PX-70
    public async Task Seed_WithoutGenerator_SavesRowsAndLeavesEmbeddingsNull()
    {
        var rows = CatalogLoader.LoadEmbedded();
        await using var db = PostgresFixture.CreateContext(await postgres.CreateMigratedDatabaseAsync());

        var result = await Seeder(db, withGenerator: false).SeedAsync(rows);

        result.EmbeddingsSkipped.Should().BeTrue();
        (await db.MedicineCatalog.CountAsync()).Should().Be(rows.Count);
        (await db.MedicineCatalog.CountAsync(x => x.Embedding != null)).Should().Be(0);
    }

    [Fact] // PX-71
    public async Task Seed_ChangedSearchText_ReEmbedsOnlyThatRow()
    {
        await using var db = PostgresFixture.CreateContext(await postgres.CreateMigratedDatabaseAsync());
        var panadol = Row("Panadol", "Paracetamol", "500 mg", "Tablet");
        var brufen = Row("Brufen", "Ibuprofen", "400 mg", "Tablet");
        await Seeder(db).SeedAsync([panadol, brufen]);
        var brufenBefore = (await db.MedicineCatalog.AsNoTracking().SingleAsync(x => x.BrandName == "Brufen")).Embedding!.ToArray();
        var panadolBefore = (await db.MedicineCatalog.AsNoTracking().SingleAsync(x => x.BrandName == "Panadol")).Embedding!.ToArray();

        // Same key, different text (for example a spelling fix in the generic name's casing/extra words).
        var changed = panadol with { SearchText = "panadol paracetamol 500 mg tablet extra" };
        var result = await Seeder(db).SeedAsync([changed, brufen]);

        result.Embedded.Should().Be(1);
        var panadolAfter = await db.MedicineCatalog.AsNoTracking().SingleAsync(x => x.BrandName == "Panadol");
        panadolAfter.SearchText.Should().Be(changed.SearchText);
        panadolAfter.Embedding!.ToArray().Should().NotEqual(panadolBefore);
        (await db.MedicineCatalog.AsNoTracking().SingleAsync(x => x.BrandName == "Brufen")).Embedding!.ToArray().Should().Equal(brufenBefore);
    }

    [Fact] // PX-72
    public async Task VectorSearch_MisspelledBrand_ReturnsTheExactRowFirst()
    {
        var (db, _) = await SeededWithEmbeddedCatalog();
        await using var _ = db;
        var query = new Vector(FakeEmbeddingGenerator.Embed("lipitr atorvastatin 20 mg tablet"));

        var top = await db.MedicineCatalog.AsNoTracking()
            .OrderBy(x => x.Embedding!.CosineDistance(query)) // SQL: ORDER BY embedding <=> @q
            .Take(3).ToListAsync();

        top[0].Should().BeEquivalentTo(new { BrandName = "Lipitor", Strength = "20 mg" });
    }

    [Fact] // PX-73
    public async Task TrigramSearch_MisspelledName_FindsTheRow()
    {
        var (db, _) = await SeededWithEmbeddedCatalog();
        await using var _ = db;

        var found = await db.Database.SqlQuery<string>(
            $"SELECT brand_name AS \"Value\" FROM medicine_catalog WHERE search_text % 'paracetmol' ORDER BY similarity(search_text, 'paracetmol') DESC LIMIT 5").ToListAsync();

        found.Should().Contain(["Paracetamol"]);
    }
}
