using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Prescription.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "Integration")]
public class ExtractionMigrationTests(PostgresFixture postgres)
{
    [Fact] // PX-163
    public async Task Migrate_CreatesTheUploadCountersTable()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);

        var tables = await db.Database.SqlQueryRaw<string>("SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public'").ToListAsync();

        tables.Should().Contain("upload_counters");
    }

    [Fact] // PX-153
    public async Task Migrate_AddsDurationFoodInstructionAndFailureReasonColumns_AllNullable()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);

        var columns = await db.Database.SqlQueryRaw<string>(
            "SELECT table_name || '.' || column_name || ':' || is_nullable AS \"Value\" FROM information_schema.columns WHERE table_schema = 'public'").ToListAsync();

        columns.Should().Contain(["prescription_items.duration:YES", "prescription_items.food_instruction:YES", "prescriptions.failure_reason:YES"]);
    }
}
