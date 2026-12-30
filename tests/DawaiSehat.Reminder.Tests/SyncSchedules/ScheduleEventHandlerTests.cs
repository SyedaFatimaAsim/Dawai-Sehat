using DawaiSehat.Contracts;
using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Features.SyncSchedules;
using DawaiSehat.Reminder.Tests.Integration;
using DawaiSehat.Reminder.Tests.Messaging;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static DawaiSehat.Reminder.Tests.SyncSchedules.Events;

namespace DawaiSehat.Reminder.Tests.SyncSchedules;

// Test plan: RM-01 to RM-09, RM-15, RM-16. Real PostgreSQL (Docker must be running).
[Collection("postgres")]
[Trait("Category", "Integration")]
public class ScheduleEventHandlerTests(PostgresFixture postgres)
{
    // A new context per call, like one scope per Kafka message in the real service.
    private static Task<HandleResult> Handle(string connectionString, string topic, object evt) =>
        HandleRaw(connectionString, topic, Serialize(evt));

    private static async Task<HandleResult> HandleRaw(string connectionString, string topic, string payload)
    {
        await using var db = PostgresFixture.CreateContext(connectionString);
        return await new ScheduleEventHandler(db, TimeProvider.System, NullLogger<ScheduleEventHandler>.Instance)
            .HandleAsync(topic, payload, CancellationToken.None);
    }

    private static Task<HandleResult> HandleSchedule(string cs, MedicationScheduleChanged evt) => Handle(cs, Topics.Medications, evt);

    private static Task<HandleResult> HandlePatient(string cs, PatientRegistered evt) => Handle(cs, Topics.Patients, evt);

    private static async Task<List<PatientScheduleRow>> Rows(string cs, Guid patientId)
    {
        await using var db = PostgresFixture.CreateContext(cs);
        return await db.PatientSchedules.AsNoTracking().Where(s => s.PatientId == patientId)
            .OrderBy(s => s.MedicationName).ThenBy(s => s.TimeOfDay).ToListAsync();
    }

    [Fact] // RM-01
    public async Task Migrate_EmptyDatabase_CreatesSyncTablesAndPatientIdIndex()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(cs);

        var tables = await db.Database.SqlQueryRaw<string>(
            "SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public'").ToListAsync();
        var index = await db.Database.SqlQueryRaw<string>(
            "SELECT indexdef AS \"Value\" FROM pg_indexes WHERE indexname = 'ix_patient_schedules_patient_id'").SingleAsync();

        tables.Should().Contain(["patients", "patient_schedules", "schedule_versions", "processed_events"]);
        index.Should().Contain("patient_schedules").And.Contain("patient_id");
    }

    [Fact] // RM-02
    public async Task Schedule_NewSnapshot_SavesOneRowPerMedicineTime()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        var panadol = Medicine("Panadol", "08:00", "20:30");
        var evt = Schedule(PatientA, T0, panadol, Medicine("Disprin", "13:00"));

        var result = await HandleSchedule(cs, evt);

        result.Should().Be(HandleResult.Applied);
        var rows = await Rows(cs, PatientA);
        rows.Should().HaveCount(3);
        var evening = rows.Single(r => r.MedicationName == "Panadol" && r.TimeOfDay == new TimeOnly(20, 30));
        evening.MedicationId.Should().Be(panadol.MedicationId);
        evening.Strength.Should().Be("500mg");
        evening.DoseQuantity.Should().Be(1m);
        evening.Instructions.Should().Be("AfterFood");
        evening.StartDate.Should().Be(new DateOnly(2026, 12, 1));
        evening.EndDate.Should().BeNull();
        evening.DaysOfWeek.Should().Equal(1, 2, 3, 4, 5, 6, 7);
    }

    [Fact] // RM-03
    public async Task Schedule_SameEventTwice_ChangesOnlyOnce()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        var evt = Schedule(PatientA, T0, Medicine("Panadol", "08:00"));

        var first = await HandleSchedule(cs, evt);
        // Remove the row by hand: if the second delivery were applied again, the row would come back.
        await using (var db = PostgresFixture.CreateContext(cs))
            await db.PatientSchedules.ExecuteDeleteAsync();
        var second = await HandleSchedule(cs, evt);

        first.Should().Be(HandleResult.Applied);
        second.Should().Be(HandleResult.Duplicate);
        (await Rows(cs, PatientA)).Should().BeEmpty();
        await using var check = PostgresFixture.CreateContext(cs);
        (await check.ProcessedEvents.CountAsync()).Should().Be(1);
    }

    [Fact] // RM-16
    public async Task Schedule_SameEventManyTimesInParallel_IsAppliedExactlyOnce()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        var evt = Schedule(PatientA, T0, Medicine("Panadol", "08:00"));

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => HandleSchedule(cs, evt)));

        results.Count(r => r == HandleResult.Applied).Should().Be(1);
        results.Count(r => r == HandleResult.Duplicate).Should().Be(9);
        (await Rows(cs, PatientA)).Should().HaveCount(1);
    }

    [Fact] // RM-04
    public async Task Schedule_NewerSnapshot_ReplacesTheOldRows()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await HandleSchedule(cs, Schedule(PatientA, T0, Medicine("Panadol", "08:00"), Medicine("Disprin", "13:00")));

        var result = await HandleSchedule(cs, Schedule(PatientA, T0.AddMinutes(1), Medicine("Disprin", "14:00")));

        result.Should().Be(HandleResult.Applied);
        var rows = await Rows(cs, PatientA);
        rows.Should().ContainSingle();
        rows[0].MedicationName.Should().Be("Disprin");
        rows[0].TimeOfDay.Should().Be(new TimeOnly(14, 0));
    }

    [Fact] // RM-05
    public async Task Schedule_EmptySnapshot_RemovesAllRowsOfThePatient()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await HandleSchedule(cs, Schedule(PatientA, T0, Medicine("Panadol", "08:00")));

        var result = await HandleSchedule(cs, Schedule(PatientA, T0.AddMinutes(1)));

        result.Should().Be(HandleResult.Applied);
        (await Rows(cs, PatientA)).Should().BeEmpty();
    }

    [Fact] // RM-06
    public async Task Schedule_OlderSnapshotArrivingLate_IsIgnored()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await HandleSchedule(cs, Schedule(PatientA, T0.AddMinutes(5), Medicine("Newer", "09:00")));

        var result = await HandleSchedule(cs, Schedule(PatientA, T0, Medicine("Older", "07:00")));

        result.Should().Be(HandleResult.Stale);
        var rows = await Rows(cs, PatientA);
        rows.Should().ContainSingle();
        rows[0].MedicationName.Should().Be("Newer");
    }

    [Fact] // RM-06
    public async Task Schedule_OlderEmptySnapshotArrivingLate_DoesNotDeleteNewerRows()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await HandleSchedule(cs, Schedule(PatientA, T0.AddMinutes(5), Medicine("Newer", "09:00")));

        var result = await HandleSchedule(cs, Schedule(PatientA, T0));

        result.Should().Be(HandleResult.Stale);
        (await Rows(cs, PatientA)).Should().ContainSingle();
    }

    [Fact] // RM-18
    public async Task Schedule_TwoDifferentEventsWithEqualOccurredAt_BothApplyAndTheSecondWins()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();

        var first = await HandleSchedule(cs, Schedule(PatientA, T0, Medicine("First", "08:00")));
        var second = await HandleSchedule(cs, Schedule(PatientA, T0, Medicine("Second", "09:00")));

        first.Should().Be(HandleResult.Applied);
        second.Should().Be(HandleResult.Applied);
        var rows = await Rows(cs, PatientA);
        rows.Should().ContainSingle().Which.MedicationName.Should().Be("Second");
    }

    [Fact] // RM-18
    public async Task Patient_TwoDifferentEventsWithEqualOccurredAt_BothApplyAndTheSecondWins()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();

        var first = await HandlePatient(cs, Patient(PatientA, T0, name: "First"));
        var second = await HandlePatient(cs, Patient(PatientA, T0, name: "Second"));

        first.Should().Be(HandleResult.Applied);
        second.Should().Be(HandleResult.Applied);
        await using var db = PostgresFixture.CreateContext(cs);
        (await db.Patients.AsNoTracking().SingleAsync()).Name.Should().Be("Second");
    }

    [Fact] // RM-07
    public async Task Schedule_ArrivingBeforeThePatientEvent_IsKeptAndPatientCanFollow()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();

        var schedule = await HandleSchedule(cs, Schedule(PatientA, T0.AddSeconds(1), Medicine("Panadol", "08:00")));
        var patient = await HandlePatient(cs, Patient(PatientA, T0));

        schedule.Should().Be(HandleResult.Applied);
        patient.Should().Be(HandleResult.Applied);
        (await Rows(cs, PatientA)).Should().ContainSingle();
        await using var db = PostgresFixture.CreateContext(cs);
        (await db.Patients.CountAsync(p => p.Id == PatientA)).Should().Be(1);
    }

    [Fact] // RM-08
    public async Task Schedule_ForOnePatient_LeavesOtherPatientsUntouched()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await HandleSchedule(cs, Schedule(PatientB, T0, Medicine("Insulin", "07:00")));

        await HandleSchedule(cs, Schedule(PatientA, T0, Medicine("Panadol", "08:00")));
        await HandleSchedule(cs, Schedule(PatientA, T0.AddMinutes(1))); // A becomes empty

        (await Rows(cs, PatientA)).Should().BeEmpty();
        (await Rows(cs, PatientB)).Should().ContainSingle(r => r.MedicationName == "Insulin");
    }

    [Fact] // RM-09
    public async Task Patient_NewEvent_IsSavedAndLaterEventUpdatesIt()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();

        await HandlePatient(cs, Patient(PatientA, T0, name: "Old Name"));
        var result = await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(1), name: "New Name", number: "920000000002", isActive: false));

        result.Should().Be(HandleResult.Applied);
        await using var db = PostgresFixture.CreateContext(cs);
        var row = await db.Patients.AsNoTracking().SingleAsync();
        row.Name.Should().Be("New Name");
        row.WhatsappNumber.Should().Be("920000000002");
        row.Language.Should().Be("ur");
        row.TimeZone.Should().Be("Asia/Karachi");
        row.IsActive.Should().BeFalse();
        row.AppliedAt.Should().Be(T0.AddMinutes(1));
    }

    [Fact] // RM-09
    public async Task Patient_OlderEventArrivingLate_IsIgnoredAndSameEventTwiceIsSkipped()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        var newer = Patient(PatientA, T0.AddMinutes(5), name: "Newer");
        await HandlePatient(cs, newer);

        var older = await HandlePatient(cs, Patient(PatientA, T0, name: "Older"));
        var again = await HandlePatient(cs, newer);

        older.Should().Be(HandleResult.Stale);
        again.Should().Be(HandleResult.Duplicate);
        await using var db = PostgresFixture.CreateContext(cs);
        (await db.Patients.AsNoTracking().SingleAsync()).Name.Should().Be("Newer");
    }

    [Fact] // RM-98
    public async Task Patient_ArchiveThenRestoreEvents_ToggleIsActiveAndKeepOptOutAndWelcomeColumns()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await HandlePatient(cs, Patient(PatientA, T0));
        var optedOutAt = T0.AddMinutes(1);
        await using (var setup = PostgresFixture.CreateContext(cs))
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE patients SET opted_out_at = {optedOutAt}, welcomed_at = {T0}, welcome_attempts = 3 WHERE id = {PatientA}");

        var archive = await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(2), name: "Renamed", isActive: false));
        await using (var db = PostgresFixture.CreateContext(cs))
        {
            var archived = await db.Patients.AsNoTracking().SingleAsync();
            archive.Should().Be(HandleResult.Applied);
            archived.IsActive.Should().BeFalse();
            archived.Name.Should().Be("Renamed");
        }

        var restore = await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(3), name: "Renamed", isActive: true));
        await using var check = PostgresFixture.CreateContext(cs);
        var restored = await check.Patients.AsNoTracking().SingleAsync();
        restore.Should().Be(HandleResult.Applied);
        restored.IsActive.Should().BeTrue();
        restored.OptedOutAt.Should().Be(optedOutAt);
        restored.WelcomedAt.Should().Be(T0);
        restored.WelcomeAttempts.Should().Be(3);
    }

    [Theory] // RM-147: only the patient's own START clears an opt-out; a Care event never sets or clears it
    [InlineData(false)] // state after STOP then START
    [InlineData(true)]  // state after STOP: opted_out_at is SET before the Care events and must stay unchanged
    public async Task Patient_CareEvents_NeverTouchOptedOutAt(bool optedOut)
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await HandlePatient(cs, Patient(PatientA, T0));
        DateTimeOffset? optedOutAt = optedOut ? T0.AddSeconds(30) : null;
        await using (var setup = PostgresFixture.CreateContext(cs))
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE patients SET opted_out_at = {optedOutAt}, welcomed_at = {T0} WHERE id = {PatientA}");

        await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(1), name: "Renamed", isActive: false));
        await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(2), name: "Renamed", isActive: true));

        await using var check = PostgresFixture.CreateContext(cs);
        var patient = await check.Patients.AsNoTracking().SingleAsync();
        patient.OptedOutAt.Should().Be(optedOutAt);
        patient.WelcomedAt.Should().Be(T0);
    }

    [Fact] // RM-100
    public async Task Patient_ArchiveThenOlderActiveEventArrivingLate_IsStaleAndPatientStaysArchived()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await HandlePatient(cs, Patient(PatientA, T0));
        await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(2), isActive: false));

        var late = await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(1), isActive: true));

        late.Should().Be(HandleResult.Stale);
        await using var db = PostgresFixture.CreateContext(cs);
        (await db.Patients.AsNoTracking().SingleAsync()).IsActive.Should().BeFalse();
    }

    [Fact] // RM-122
    public async Task Patient_RestoreArrivingBeforeTheOlderArchive_IsHandledInTimeOrder_PatientStaysActive()
    {
        // Two outbox publishers (SKIP LOCKED) can deliver an archive then restore pair in the other order.
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await HandlePatient(cs, Patient(PatientA, T0));
        var restore = await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(2), isActive: true));

        var lateArchive = await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(1), isActive: false));

        restore.Should().Be(HandleResult.Applied);
        lateArchive.Should().Be(HandleResult.Stale);
        await using var db = PostgresFixture.CreateContext(cs);
        (await db.Patients.AsNoTracking().SingleAsync()).IsActive.Should().BeTrue();
    }

    [Fact] // RM-101
    public async Task Patient_TwoEventsWithTheSameOccurredAt_BothApplyAndTheLastToArriveWins()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await HandlePatient(cs, Patient(PatientA, T0));

        var archive = await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(1), isActive: false));
        var restore = await HandlePatient(cs, Patient(PatientA, T0.AddMinutes(1), isActive: true)); // same OccurredAt

        // The comparison is "<=": a tie is not stale. This documents the rule (see ScheduleEventHandler).
        archive.Should().Be(HandleResult.Applied);
        restore.Should().Be(HandleResult.Applied);
        await using var db = PostgresFixture.CreateContext(cs);
        (await db.Patients.AsNoTracking().SingleAsync()).IsActive.Should().BeTrue();
    }

    [Fact] // RM-15
    public async Task Handler_Logs_NeverPhoneNameOrMedicineName()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        var logger = new CapturingLogger<ScheduleEventHandler>();
        var patient = Patient(PatientA, T0, name: "Secretname Testperson", number: "920000000777");
        var schedule = Schedule(PatientA, T0, Medicine("Secretmedicine", "08:00"));

        foreach (var (topic, evt) in new (string, object)[] { (Topics.Patients, patient), (Topics.Medications, schedule) })
        {
            await using var db = PostgresFixture.CreateContext(cs);
            await new ScheduleEventHandler(db, TimeProvider.System, logger).HandleAsync(topic, Serialize(evt), CancellationToken.None);
        }

        logger.Lines.Should().NotBeEmpty();
        logger.AllText.Should().NotContain("Secretname").And.NotContain("920000000777").And.NotContain("Secretmedicine");
    }
}
