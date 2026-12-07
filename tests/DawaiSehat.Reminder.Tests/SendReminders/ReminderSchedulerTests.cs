using DawaiSehat.Contracts;
using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Features.SendReminders;
using DawaiSehat.Reminder.Features.SyncSchedules;
using DawaiSehat.Reminder.Messaging;
using DawaiSehat.Reminder.Messaging.Interfaces;
using DawaiSehat.Reminder.Tests.Integration;
using DawaiSehat.Reminder.Tests.Messaging;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static DawaiSehat.Reminder.Tests.SyncSchedules.Events;

namespace DawaiSehat.Reminder.Tests.SendReminders;

// Test plan: DS-08, DS-11, RM-25 to RM-31. Real PostgreSQL (Docker must be running); fixed clock, fake sender, no real waiting.
[Collection("postgres")]
[Trait("Category", "Integration")]
public class ReminderSchedulerTests(PostgresFixture postgres)
{
    // 08:03 in Karachi on Monday 7 Dec 2026: three minutes after the 08:00 dose.
    private static readonly DateTimeOffset At0803 = new(2026, 12, 7, 3, 3, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Scheduled0800 = new(2026, 12, 7, 3, 0, 0, TimeSpan.Zero);

    private const string NumberA = "920000000001";
    private const string NumberB = "920000000002";

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Remembers what would be sent. Numbers in <see cref="FailFor"/> and medicine texts in <see cref="FailForMedicines"/> throw instead.</summary>
    private sealed class RecordingSender : IWhatsappSender
    {
        public List<(string Number, TemplateMessage Template)> Sent { get; } = [];
        public HashSet<string> FailFor { get; } = [];
        public HashSet<string> FailForMedicines { get; } = [];

        public Task SendMessageAsync(string phoneNumber, string message) => throw new NotSupportedException();

        public Task SendTemplateAsync(string phoneNumber, TemplateMessage template)
        {
            if (FailFor.Contains(phoneNumber)) throw new HttpRequestException("Meta says no for " + phoneNumber);
            if (FailForMedicines.Contains(template.BodyParameters[1])) throw new HttpRequestException("Meta says no for a medicine");
            lock (Sent) Sent.Add((phoneNumber, template)); // parallel scheduler runs share this sender
            return Task.CompletedTask;
        }
    }

    private sealed class Harness(string connectionString, MutableClock clock, RecordingSender sender, CapturingLogger<ReminderScheduler> logger)
    {
        public MutableClock Clock => clock;
        public RecordingSender Sender => sender;
        public CapturingLogger<ReminderScheduler> Log => logger;

        /// <summary>
        /// Runs one tick and fails the test if the number of failures is not the expected one (default 0),
        /// so a swallowed error shows its real cause (the log lines) instead of a confusing later assertion.
        /// </summary>
        public async Task RunOnce(int expectedFailures = 0)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IWhatsappSender>(sender);
            services.AddSingleton(new WhatsappTemplates(Options.Create(new WhatsappOptions())));
            services.AddDbContext<ReminderDbContext>(o => o.UseNpgsql(connectionString));
            services.AddScoped<DoseEventStore>();
            using var provider = services.BuildServiceProvider();

            var linesBefore = logger.Count;
            var scheduler = new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(), clock,
                Options.Create(new ReminderSchedulerOptions()), logger);
            var result = await scheduler.RunOnceAsync(CancellationToken.None);

            // Only the lines of this run: an earlier run in the same test may have logged an expected failure.
            var newLines = logger.TextSince(linesBefore);
            result.Failed.Should().Be(expectedFailures, "the scheduler log said:\n" + newLines);
            if (expectedFailures == 0) newLines.Should().NotContain("failed for patient");
        }

        public async Task<List<DoseEventRow>> Doses()
        {
            await using var db = PostgresFixture.CreateContext(connectionString);
            return await db.DoseEvents.AsNoTracking().OrderBy(d => d.ScheduledAt).ToListAsync();
        }
    }

    private async Task<(Harness Harness, string ConnectionString)> NewHarness(DateTimeOffset? now = null)
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        return (new Harness(cs, new MutableClock(now ?? At0803), new RecordingSender(), new CapturingLogger<ReminderScheduler>()), cs);
    }

    private static async Task AddPatient(string cs, Guid id, string number = NumberA, string name = "Ammi Jaan", bool active = true,
        DateTimeOffset? optedOutAt = null, string zone = "Asia/Karachi", params (string Medicine, string? Strength, string Time)[] medicines)
    {
        await using var db = PostgresFixture.CreateContext(cs);
        db.Patients.Add(new PatientRow
        {
            Id = id, Name = name, WhatsappNumber = number, Language = "ur", TimeZone = zone,
            IsActive = active, OptedOutAt = optedOutAt, AppliedAt = T0,
        });
        foreach (var (medicine, strength, time) in medicines)
        {
            db.PatientSchedules.Add(new PatientScheduleRow
            {
                Id = Guid.NewGuid(), PatientId = id, MedicationId = Guid.NewGuid(), MedicationName = medicine, Strength = strength,
                DoseQuantity = 1, Instructions = "AfterFood", StartDate = new DateOnly(2026, 12, 1),
                TimeOfDay = TimeOnly.Parse(time), DaysOfWeek = [1, 2, 3, 4, 5, 6, 7],
            });
        }
        await db.SaveChangesAsync();
    }

    private static readonly (string, string?, string)[] PanadolAndBrufen = [("Panadol", "500mg", "08:00"), ("Brufen", null, "08:00")];

    [Fact] // RM-25
    public async Task Migrate_CreatesDoseEventsWithItsIndexesAndOptedOutColumn()
    {
        var cs = await postgres.CreateMigratedDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(cs);

        var indexes = await db.Database.SqlQueryRaw<string>(
            "SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'dose_events'").ToListAsync();
        var optedOutColumn = await db.Database.SqlQueryRaw<string>(
            "SELECT data_type AS \"Value\" FROM information_schema.columns WHERE table_name = 'patients' AND column_name = 'opted_out_at'").SingleAsync();

        indexes.Should().Contain(i => i.Contains("UNIQUE") && i.Contains("patient_id") && i.Contains("scheduled_at"));
        indexes.Should().Contain(i => i.Contains("ix_dose_events_pending_scheduled_at") && i.Contains("WHERE") && i.Contains("Pending"));
        optedOutColumn.Should().Be("timestamp with time zone");
    }

    [Fact] // DS-08, RM-26
    public async Task RunTwice_CreatesOneDoseAndSendsOnce_WithTheRightTemplateParameters()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);

        await h.RunOnce();
        await h.RunOnce();

        var dose = (await h.Doses()).Should().ContainSingle().Subject;
        dose.ScheduledAt.Should().Be(Scheduled0800);
        dose.Status.Should().Be("Pending");
        dose.RemindersSent.Should().Be(1);
        dose.LastSentAt.Should().Be(At0803);
        dose.CreatedAt.Should().Be(At0803);
        dose.Medicines.Should().Be("Brufen, Panadol 500mg");

        var (number, template) = h.Sender.Sent.Should().ContainSingle().Subject;
        number.Should().Be(NumberA);
        template.Name.Should().Be(TemplateNames.DoseReminder);
        template.BodyParameters.Should().Equal("Ammi Jaan", "Brufen, Panadol 500mg");
    }

    [Fact] // DS-08, RM-26: two runs at the very same moment
    public async Task RunInParallel_StillCreatesOneDose()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => h.RunOnce()));

        (await h.Doses()).Should().ContainSingle();
        h.Sender.Sent.Count.Should().BeGreaterThanOrEqualTo(1); // a rare double send is accepted (see ReminderScheduler); a second dose is not
    }

    [Fact] // RM-27
    public async Task SendFails_NothingMarkedSent_ThenNextTickRetries_ThenStops()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        h.Sender.FailFor.Add(NumberA);

        await h.RunOnce(expectedFailures: 1);

        var afterFailure = (await h.Doses()).Should().ContainSingle().Subject;
        afterFailure.RemindersSent.Should().Be(0);
        afterFailure.LastSentAt.Should().BeNull();

        h.Sender.FailFor.Clear();
        h.Clock.Now = At0803.AddMinutes(2);
        await h.RunOnce();
        await h.RunOnce();

        (await h.Doses()).Single().RemindersSent.Should().Be(1);
        h.Sender.Sent.Should().ContainSingle();
    }

    [Fact] // RM-27: after the grace window the failed reminder is NOT sent late
    public async Task SendFails_AfterTheGraceWindow_IsNeverSentLate()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        h.Sender.FailFor.Add(NumberA);
        await h.RunOnce(expectedFailures: 1);

        h.Sender.FailFor.Clear();
        h.Clock.Now = Scheduled0800.AddMinutes(11);
        await h.RunOnce();

        h.Sender.Sent.Should().BeEmpty();
        (await h.Doses()).Single().RemindersSent.Should().Be(0);
    }

    [Fact] // DS-11, RM-28
    public async Task InactiveAndOptedOutPatients_GetNothing_AndNoDoseRow()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, NumberA, active: false, medicines: PanadolAndBrufen);
        await AddPatient(cs, PatientB, NumberB, optedOutAt: At0803.AddDays(-1), medicines: PanadolAndBrufen);

        await h.RunOnce();

        h.Sender.Sent.Should().BeEmpty();
        (await h.Doses()).Should().BeEmpty();
    }

    [Fact] // RM-28: a patient event from Care must not undo STOP
    public async Task PatientEventFromCare_DoesNotClearOptedOutAt()
    {
        var (_, cs) = await NewHarness();
        await AddPatient(cs, PatientA, optedOutAt: At0803);

        await using (var db = PostgresFixture.CreateContext(cs))
        {
            await new ScheduleEventHandler(db, TimeProvider.System, NullLogger<ScheduleEventHandler>.Instance)
                .HandleAsync(Topics.Patients, Serialize(Patient(PatientA, T0.AddMinutes(5), name: "New Name")), CancellationToken.None);
        }

        await using var check = PostgresFixture.CreateContext(cs);
        var row = await check.Patients.AsNoTracking().SingleAsync();
        row.Name.Should().Be("New Name");
        row.OptedOutAt.Should().Be(At0803);
    }

    [Fact] // RM-29
    public async Task OneFailingPatient_DoesNotBlockTheOthers_AndTheLogHasNoPrivateData()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, NumberA, "Ammi Jaan", medicines: PanadolAndBrufen);
        await AddPatient(cs, PatientB, NumberB, "Abba Jee", medicines: [("Disprin", null, "08:00")]);
        h.Sender.FailFor.Add(NumberA);

        await h.RunOnce(expectedFailures: 1);

        var sent = h.Sender.Sent.Should().ContainSingle().Subject;
        sent.Number.Should().Be(NumberB);
        var doses = await h.Doses();
        doses.Should().HaveCount(2);
        doses.Single(d => d.PatientId == PatientB).RemindersSent.Should().Be(1);
        doses.Single(d => d.PatientId == PatientA).RemindersSent.Should().Be(0);

        h.Log.AllText.Should().Contain(PatientA.ToString());
        h.Log.AllText.Should().NotContain(NumberA).And.NotContain(NumberB)
            .And.NotContain("Ammi").And.NotContain("Abba").And.NotContain("Panadol").And.NotContain("Disprin");
    }

    [Fact] // RM-30
    public async Task UnknownTimeZone_SkipsThatPatient_LogsOnlyTheId_AndOthersGoOn()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, NumberA, zone: "Mars/Olympus_Mons", medicines: PanadolAndBrufen);
        await AddPatient(cs, PatientB, NumberB, medicines: PanadolAndBrufen);

        await h.RunOnce(expectedFailures: 1);

        h.Sender.Sent.Should().ContainSingle().Which.Number.Should().Be(NumberB);
        (await h.Doses()).Should().ContainSingle().Which.PatientId.Should().Be(PatientB);
        h.Log.AllText.Should().Contain(PatientA.ToString()).And.NotContain("Mars").And.NotContain(NumberA);
    }

    [Fact] // RM-30
    public async Task EmptyPatientName_IsSkipped_AndOthersGoOn()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, NumberA, name: "   ", medicines: PanadolAndBrufen);
        await AddPatient(cs, PatientB, NumberB, medicines: PanadolAndBrufen);

        await h.RunOnce(expectedFailures: 1);

        h.Sender.Sent.Should().ContainSingle().Which.Number.Should().Be(NumberB);
    }

    [Fact] // RM-29: one failing dose must not skip the same patient's other doses
    public async Task OneFailingDose_DoesNotSkipTheSamePatientsOtherDose()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: [("Panadol", null, "08:00"), ("Brufen", null, "08:02")]);
        h.Sender.FailForMedicines.Add("Panadol");

        await h.RunOnce(expectedFailures: 1);

        var sent = h.Sender.Sent.Should().ContainSingle().Subject;
        sent.Template.BodyParameters[1].Should().Be("Brufen");
        var doses = await h.Doses();
        doses.Should().HaveCount(2);
        doses.Single(d => d.Medicines == "Panadol").RemindersSent.Should().Be(0);
        doses.Single(d => d.Medicines == "Brufen").RemindersSent.Should().Be(1);
        h.Log.AllText.Should().Contain(PatientA.ToString()).And.NotContain("Panadol").And.NotContain("Brufen");
    }

    [Fact] // RM-31
    public async Task NotYetDue_AndTooLate_CreateNoDoseAndSendNothing()
    {
        var (h, cs) = await NewHarness(Scheduled0800.AddMinutes(-1));
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);

        await h.RunOnce();
        h.Clock.Now = Scheduled0800.AddMinutes(11);
        await h.RunOnce();

        h.Sender.Sent.Should().BeEmpty();
        (await h.Doses()).Should().BeEmpty();
    }

    [Fact] // RM-31
    public async Task TheNextDay_IsANewDose()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();

        h.Clock.Now = At0803.AddDays(1);
        await h.RunOnce();

        (await h.Doses()).Should().HaveCount(2);
        h.Sender.Sent.Should().HaveCount(2);
    }
}
