using DawaiSehat.Care.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

// The raw SQL below is built from constants written in this file, never from user input.
#pragma warning disable EF1003

namespace DawaiSehat.Care.Tests.Integration;

// Test plan: CA-20, CA-30, CA-48. Real PostgreSQL via Testcontainers; Docker must be running.
[Collection("postgres")]
[Trait("Category", "Integration")]
public class CareDatabaseTests(PostgresFixture postgres)
{
    // Plain SQL on purpose: it skips the API, so the CHECK constraints are the only thing that can refuse a row.
    private static async Task<Guid> SeedPatient(CareDbContext db)
    {
        var (caregiverId, patientId) = (Guid.NewGuid(), Guid.NewGuid());
        await db.Database.ExecuteSqlRawAsync(
            $"INSERT INTO caregivers (id, name, whatsapp_number, user_name, email, email_confirmed, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count) " +
            $"VALUES ('{caregiverId}', 'Test', '920000000001', 'u', 'u@example.test', false, false, false, false, 0); " +
            $"INSERT INTO patients (id, caregiver_id, name, whatsapp_number, language, time_zone, is_active, created_at) " +
            $"VALUES ('{patientId}', '{caregiverId}', 'Test', '920000000002', 'ur', 'Asia/Karachi', true, now());");
        return patientId;
    }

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

    [Fact] // CA-48
    public async Task Migrate_EmptyDatabase_CreatesMedicationTablesWithTypesKeysAndIndexes()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);

        async Task<List<string>> Query(string sql) => await db.Database.SqlQueryRaw<string>(sql).ToListAsync();
        string ColumnType(string table, string column) =>
            $"SELECT data_type || coalesce('(' || numeric_precision || ',' || numeric_scale || ')', '') AS \"Value\" FROM information_schema.columns WHERE table_name = '{table}' AND column_name = '{column}'";

        var medicationColumns = await Query("SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'medications'");
        var scheduleColumns = await Query("SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'medication_schedules'");
        var doseType = await Query(ColumnType("medications", "dose_quantity"));
        var createdAtType = await Query(ColumnType("medications", "created_at"));
        var timeType = await Query(ColumnType("medication_schedules", "time_of_day"));
        var daysType = await Query("SELECT udt_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'medication_schedules' AND column_name = 'days_of_week'");
        // confdeltype: 'r' = ON DELETE RESTRICT, 'c' = ON DELETE CASCADE.
        var medicationKeys = await Query("SELECT confrelid::regclass::text || ':' || confdeltype::text AS \"Value\" FROM pg_constraint WHERE conrelid = 'medications'::regclass AND contype = 'f'");
        var scheduleKeys = await Query("SELECT confrelid::regclass::text || ':' || confdeltype::text AS \"Value\" FROM pg_constraint WHERE conrelid = 'medication_schedules'::regclass AND contype = 'f'");
        var patientIndex = await Query("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE indexname = 'ix_medications_patient_id'");
        var timeIndex = await Query("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE indexname = 'ux_medication_schedules_medication_time'");

        medicationColumns.Should().BeEquivalentTo(["id", "patient_id", "name", "strength", "dose_quantity", "instructions", "start_date", "end_date", "created_at"]);
        scheduleColumns.Should().BeEquivalentTo(["id", "medication_id", "time_of_day", "days_of_week"]);
        doseType.Should().Equal("numeric(5,2)");
        createdAtType.Should().Equal("timestamp with time zone");
        timeType.Should().Equal("time without time zone");
        daysType.Should().Equal("_int2"); // smallint[]
        medicationKeys.Should().Equal("patients:r");
        scheduleKeys.Should().Equal("medications:c");
        patientIndex.Single().Should().Contain("patient_id").And.NotContain("UNIQUE");
        timeIndex.Single().Should().Contain("UNIQUE").And.Contain("medication_id").And.Contain("time_of_day");
    }

    // Each row below breaks exactly one CHECK constraint; the database must refuse it even without the API.
    [Theory] // CA-48
    [InlineData("'take with milk'", "1", "NULL", "ck_medications_instructions")]
    [InlineData("'any_time'", "0", "NULL", "ck_medications_dose_quantity")]
    [InlineData("'any_time'", "20.01", "NULL", "ck_medications_dose_quantity")]
    [InlineData("'any_time'", "1", "'2026-01-01'", "ck_medications_end_date")] // start date is 2026-01-02
    public async Task Migrate_MedicationCheckConstraints_RejectBadRows(string instructions, string dose, string endDate, string constraint)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);
        var patientId = await SeedPatient(db);

        var insert = $"INSERT INTO medications (id, patient_id, name, dose_quantity, instructions, start_date, end_date, created_at) " +
                     $"VALUES ('{Guid.NewGuid()}', '{patientId}', 'Test', {dose}, {instructions}, '2026-01-02', {endDate}, now())";
        var act = () => db.Database.ExecuteSqlRawAsync(insert);

        (await act.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain(constraint);
    }

    [Theory] // CA-48
    [InlineData("ARRAY[]::smallint[]")] // no days
    [InlineData("ARRAY[1,2,3,4,5,6,7,1]::smallint[]")] // more than 7
    public async Task Migrate_ScheduleCheckConstraint_RejectsBadDays(string days)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(connectionString);
        var medicationId = Guid.NewGuid();
        var patientId = await SeedPatient(db);
        await db.Database.ExecuteSqlRawAsync(
            $"INSERT INTO medications (id, patient_id, name, dose_quantity, instructions, start_date, created_at) " +
            $"VALUES ('{medicationId}', '{patientId}', 'Test', 1, 'any_time', '2026-01-02', now());");

        var insert = $"INSERT INTO medication_schedules (id, medication_id, time_of_day, days_of_week) " +
                     $"VALUES ('{Guid.NewGuid()}', '{medicationId}', '08:00', {days})";
        var act = () => db.Database.ExecuteSqlRawAsync(insert);

        (await act.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("ck_medication_schedules_days_of_week");
    }
}
