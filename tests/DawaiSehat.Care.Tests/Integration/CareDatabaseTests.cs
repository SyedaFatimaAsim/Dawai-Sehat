using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Tests.Integration;

// Test plan: CA-20. Real PostgreSQL via Testcontainers; Docker must be running.
[Collection("postgres")]
[Trait("Category", "Integration")]
public class CareDatabaseTests(PostgresFixture postgres)
{
    [Fact] // CA-20
    public async Task Migrate_EmptyDatabase_CreatesCaregiversTableWithUniqueEmailIndex()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);

        var indexDefinition = await db.Database
            .SqlQueryRaw<string>("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'caregivers' AND indexname = 'ux_caregivers_normalized_email'")
            .SingleAsync();
        var columns = await db.Database
            .SqlQueryRaw<string>("SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'caregivers'")
            .ToListAsync();

        indexDefinition.Should().Contain("UNIQUE").And.Contain("normalized_email");
        columns.Should().Contain(["id", "name", "whatsapp_number", "email", "password_hash", "access_failed_count"]);
    }
}
