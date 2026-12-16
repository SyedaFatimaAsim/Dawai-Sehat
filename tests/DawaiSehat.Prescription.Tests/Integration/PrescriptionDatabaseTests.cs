using DawaiSehat.Prescription.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

#pragma warning disable EF1003 // the raw SQL is built from constants in this file

namespace DawaiSehat.Prescription.Tests.Integration;

// Real PostgreSQL with pgvector via Testcontainers; Docker must be running.
[Collection("postgres")]
[Trait("Category", "Integration")]
public class PrescriptionDatabaseTests(PostgresFixture postgres)
{
    private async Task<List<string>> Query(string sql)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);
        return await db.Database.SqlQueryRaw<string>(sql).ToListAsync();
    }

    [Fact] // PX-01
    public async Task Migrate_EmptyDatabase_CreatesTheVectorAndTrigramExtensions()
    {
        var extensions = await Query("SELECT extname AS \"Value\" FROM pg_extension");

        extensions.Should().Contain(["vector", "pg_trgm"]);
    }

    [Fact] // PX-02
    public async Task Migrate_EmptyDatabase_CreatesTheFourTables()
    {
        var tables = await Query("SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public'");

        tables.Should().Contain(["medicine_catalog", "prescriptions", "prescription_items", "extraction_runs"]);
    }

    [Fact] // PX-03
    public async Task Migrate_EmptyDatabase_CreatesEmbeddingColumnOfSize768AndTrigramIndex()
    {
        var columnType = await Query(
            "SELECT format_type(atttypid, atttypmod) AS \"Value\" FROM pg_attribute WHERE attrelid = 'medicine_catalog'::regclass AND attname = 'embedding'");
        var indexes = await Query("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'medicine_catalog'");

        columnType.Should().ContainSingle().Which.Should().Be("vector(768)");
        indexes.Should().Contain(i => i.Contains("gin") && i.Contains("gin_trgm_ops") && i.Contains("search_text"));
        indexes.Should().Contain(i => i.Contains("UNIQUE") && i.Contains("brand_name") && i.Contains("generic_name") && i.Contains("strength") && i.Contains("form"));
    }

    [Fact] // PX-04
    public async Task Migrate_EmptyDatabase_ExtractionRunsHasNoColumnForPrescriptionContent()
    {
        var columns = await Query("SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'extraction_runs'");

        columns.Should().BeEquivalentTo(
            ["id", "prescription_id", "model", "input_tokens", "output_tokens", "duration_ms", "error_type", "created_at"]);
    }

    [Fact] // PX-05
    public async Task DeletingAPrescription_AlsoDeletesItsItemsAndExtractionRuns()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);
        var id = await InsertPrescription(db, imageSql: "'\\x00'::bytea", sizeBytes: 1);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO prescription_items (id, prescription_id, position, extracted_name, status)
            VALUES ({Guid.NewGuid()}, {id}, 1, 'Test', 'Pending')
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO extraction_runs (id, prescription_id, model, input_tokens, output_tokens, duration_ms, created_at)
            VALUES ({Guid.NewGuid()}, {id}, 'fake-model', 1, 1, 1, now())
            """);

        await db.Database.ExecuteSqlAsync($"DELETE FROM prescriptions WHERE id = {id}");

        (await db.PrescriptionItems.CountAsync()).Should().Be(0);
        (await db.ExtractionRuns.CountAsync()).Should().Be(0);
    }

    [Fact] // PX-06
    public async Task Insert_ImageOver5MbOrEmpty_IsRefusedByTheSizeCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);

        // size_bytes matches the real image length here, so only the 1 byte to 5 MB rule can refuse the row.
        var tooBig = () => InsertPrescription(db, imageSql: "convert_to(repeat('a', 5242881), 'UTF8')", sizeBytes: 5242881);
        var empty = () => InsertPrescription(db, imageSql: "''::bytea", sizeBytes: 0);
        var exactlyFiveMb = () => InsertPrescription(db, imageSql: "convert_to(repeat('a', 5242880), 'UTF8')", sizeBytes: 5242880);

        (await tooBig.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("ck_prescriptions_size_bytes");
        (await empty.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("ck_prescriptions_size_bytes");
        await exactlyFiveMb.Should().NotThrowAsync();
    }

    [Fact] // PX-07
    public async Task Insert_SizeBytesThatDoesNotMatchTheImage_IsRefused()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);

        var lie = () => InsertPrescription(db, imageSql: "'\\x00'::bytea", sizeBytes: 2);

        (await lie.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("ck_prescriptions_size_matches_image");
    }

    [Fact] // PX-08
    public async Task Insert_UnknownStatusOrConfidenceOutOfRange_IsRefused()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);
        var id = await InsertPrescription(db, imageSql: "'\\x00'::bytea", sizeBytes: 1);

        var badPrescriptionStatus = () => InsertPrescription(db, imageSql: "'\\x00'::bytea", sizeBytes: 1, status: "Uploaded");
        var badItemStatus = () => InsertItem(db, id, position: 1, status: "Draft", confidence: null);
        var confidenceTooHigh = () => InsertItem(db, id, position: 2, status: "Pending", confidence: 1.5);
        var confidenceNegative = () => InsertItem(db, id, position: 3, status: "Pending", confidence: -0.1);
        var goodItem = () => InsertItem(db, id, position: 4, status: "Added", confidence: 0.9);

        (await badPrescriptionStatus.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("ck_prescriptions_status");
        (await badItemStatus.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("ck_prescription_items_status");
        (await confidenceTooHigh.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("ck_prescription_items_confidence");
        (await confidenceNegative.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("ck_prescription_items_confidence");
        await goodItem.Should().NotThrowAsync();
    }

    // Plain SQL on purpose: it skips EF, so the CHECK constraints are the only thing that can refuse a row.
    // imageSql comes from constants in this file, never from user input.
    private static async Task<Guid> InsertPrescription(PrescriptionDbContext db, string imageSql, int sizeBytes, string status = "Draft")
    {
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync(
            $"INSERT INTO prescriptions (id, caregiver_id, image, content_type, size_bytes, status, created_at) " +
            $"VALUES ('{id}', '{Guid.NewGuid()}', {imageSql}, 'image/jpeg', {sizeBytes}, '{status}', now())");
        return id;
    }

    private static Task<int> InsertItem(PrescriptionDbContext db, Guid prescriptionId, int position, string status, double? confidence) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO prescription_items (id, prescription_id, position, extracted_name, confidence, status)
            VALUES ({Guid.NewGuid()}, {prescriptionId}, {position}, 'Test', {confidence}, {status})
            """);
}
