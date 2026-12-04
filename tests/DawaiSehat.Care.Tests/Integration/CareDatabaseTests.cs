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

    [Fact] // CA-30
    public async Task Migrate_EmptyDatabase_CreatesPatientsTableWithUniqueNumberIndex()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);

        var indexDefinition = await db.Database
            .SqlQueryRaw<string>("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'patients' AND indexname = 'ux_patients_whatsapp_number'")
            .SingleAsync();
        var columns = await db.Database
            .SqlQueryRaw<string>("SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'patients'")
            .ToListAsync();
        var createdAtType = await db.Database
            .SqlQueryRaw<string>("SELECT data_type AS \"Value\" FROM information_schema.columns WHERE table_name = 'patients' AND column_name = 'created_at'")
            .SingleAsync();

        var caregiverIndex = await db.Database
            .SqlQueryRaw<string>("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'patients' AND indexname = 'ix_patients_caregiver_id'")
            .SingleAsync();
        // confdeltype 'r' = ON DELETE RESTRICT: a caregiver with patients cannot be deleted by accident.
        var foreignKeys = await db.Database
            .SqlQueryRaw<string>("SELECT confrelid::regclass::text || ':' || confdeltype::text AS \"Value\" FROM pg_constraint WHERE conrelid = 'patients'::regclass AND contype = 'f'")
            .ToListAsync();

        indexDefinition.Should().Contain("UNIQUE").And.Contain("whatsapp_number");
        caregiverIndex.Should().Contain("caregiver_id").And.NotContain("UNIQUE");
        foreignKeys.Should().Equal("caregivers:r");
        columns.Should().BeEquivalentTo(["id", "caregiver_id", "name", "whatsapp_number", "language", "time_zone", "is_active", "created_at"]);
        createdAtType.Should().Be("timestamp with time zone");
    }
}
