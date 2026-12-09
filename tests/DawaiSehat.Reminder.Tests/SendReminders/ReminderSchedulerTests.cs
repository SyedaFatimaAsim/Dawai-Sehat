using DawaiSehat.Contracts;
using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Data.Outbox;
using System.Text.Json;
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

// Test plan: DS-08, DS-11, RM-25 to RM-31, RM-48 to RM-55, RM-68 to RM-70. Real PostgreSQL (Docker must be running); fixed clock, fake sender, no real waiting.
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

        /// <summary>Numbers whose send times out (TaskCanceledException, like an HttpClient timeout).</summary>
        public HashSet<string> TimeoutFor { get; } = [];

        public Task SendMessageAsync(string phoneNumber, string message) => throw new NotSupportedException();

        public Task SendTemplateAsync(string phoneNumber, TemplateMessage template)
        {
            if (TimeoutFor.Contains(phoneNumber)) throw new TaskCanceledException("The request timed out");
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
        public ReminderSchedulerOptions SchedulerOptions { get; set; } = new();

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
                Microsoft.Extensions.Options.Options.Create(SchedulerOptions), logger);
            var result = await scheduler.RunOnceAsync(CancellationToken.None);

            // Only the lines of this run: an earlier run in the same test may have logged an expected failure.
            var newLines = logger.TextSince(linesBefore);
            result.Failed.Should().Be(expectedFailures, "the scheduler log said:\n" + newLines);
            if (expectedFailures == 0) newLines.Should().NotContain("failed for patient");
        }

        public async Task<List<OutboxMessage>> Outbox()
        {
            await using var db = PostgresFixture.CreateContext(connectionString);
            return await db.OutboxMessages.AsNoTracking().OrderBy(m => m.CreatedAt).ToListAsync();
        }

        public async Task SetPatient(Guid id, bool? active = null, DateTimeOffset? optedOutAt = null)
        {
            await using var db = PostgresFixture.CreateContext(connectionString);
            var patient = await db.Patients.SingleAsync(p => p.Id == id);
            if (active is not null) patient.IsActive = active.Value;
            if (optedOutAt is not null) patient.OptedOutAt = optedOutAt;
            await db.SaveChangesAsync();
        }

        public async Task SetDoseStatus(string status)
        {
            await using var db = PostgresFixture.CreateContext(connectionString);
            await db.DoseEvents.ExecuteUpdateAsync(set => set.SetProperty(d => d.Status, status));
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
        await h.SetDoseStatus(DoseStatus.Taken); // answered, so the follow-up does not touch it

        h.Clock.Now = At0803.AddDays(1);
        await h.RunOnce();

        (await h.Doses()).Should().HaveCount(2);
        h.Sender.Sent.Should().HaveCount(2);
    }

    // ---- follow-up: second reminder, Missed and the DoseMissed event (RM-48 to RM-54) ----------------
    // Timeline with the default timers: first reminder 08:03 (the clock is UTC; the dose is 03:00 UTC), second 30 minutes
    // later, Missed 30 minutes after the second.

    private static readonly DateTimeOffset SecondDue = At0803.AddMinutes(30);
    private static readonly DateTimeOffset MissedDue = SecondDue.AddMinutes(30);

    [Fact] // RM-48
    public async Task SecondReminder_NotBeforeThirtyMinutes_ThenExactlyOnce_WithTheDoseRowMedicines()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();

        h.Clock.Now = SecondDue.AddSeconds(-1);
        await h.RunOnce();
        h.Sender.Sent.Should().ContainSingle("29 minutes 59 seconds after the first reminder is too early");

        h.Clock.Now = SecondDue;
        await h.RunOnce();
        h.Clock.Now = SecondDue.AddMinutes(5);
        await h.RunOnce();
        await h.RunOnce();

        h.Sender.Sent.Should().HaveCount(2);
        h.Sender.Sent[1].Number.Should().Be(NumberA);
        h.Sender.Sent[1].Template.Name.Should().Be(TemplateNames.DoseReminder);
        h.Sender.Sent[1].Template.BodyParameters.Should().Equal("Ammi Jaan", "Brufen, Panadol 500mg");
        var dose = (await h.Doses()).Single();
        dose.RemindersSent.Should().Be(2);
        dose.LastSentAt.Should().Be(SecondDue);
        dose.Status.Should().Be(DoseStatus.Pending);
        (await h.Outbox()).Should().BeEmpty("the dose is not missed yet");
    }

    [Fact] // RM-49
    public async Task Missed_AfterTheSecondTimer_SetsStatusAndWritesExactlyOneDoseMissedRow()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();
        h.Clock.Now = SecondDue;
        await h.RunOnce();

        h.Clock.Now = MissedDue.AddSeconds(-1);
        await h.RunOnce();
        (await h.Doses()).Single().Status.Should().Be(DoseStatus.Pending);
        (await h.Outbox()).Should().BeEmpty();

        h.Clock.Now = MissedDue;
        await h.RunOnce();
        h.Clock.Now = MissedDue.AddHours(1);
        await h.RunOnce();

        var dose = (await h.Doses()).Single();
        dose.Status.Should().Be(DoseStatus.Missed);
        var row = (await h.Outbox()).Should().ContainSingle().Subject;
        row.Topic.Should().Be(Topics.Doses);
        row.Key.Should().Be(PatientA.ToString());
        row.Type.Should().Be(nameof(DoseMissed));
        row.SentAt.Should().BeNull();
        row.CreatedAt.Should().Be(MissedDue);
        var evt = JsonSerializer.Deserialize<DoseMissed>(row.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        evt.EventId.Should().Be(row.Id);
        evt.OccurredAt.Should().Be(MissedDue);
        evt.PatientId.Should().Be(PatientA);
        evt.DoseId.Should().Be(dose.Id);
        evt.ScheduledAt.Should().Be(Scheduled0800);
        evt.Medicines.Should().Be("Brufen, Panadol 500mg");
        h.Sender.Sent.Should().HaveCount(2, "Missed sends nothing to the patient");
    }

    [Fact] // RM-50
    public async Task TicksRacing_ForTheSameDose_WriteOneDoseMissedEvent()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();
        h.Clock.Now = SecondDue;
        await h.RunOnce();

        h.Clock.Now = MissedDue;
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => h.RunOnce()));

        (await h.Doses()).Single().Status.Should().Be(DoseStatus.Missed);
        (await h.Outbox()).Should().ContainSingle();
    }

    [Theory] // RM-51
    [InlineData("Taken")]
    [InlineData("Unwell")]
    [InlineData("Late")]
    public async Task ADoseThatIsNoLongerPending_IsNeverEscalated(string status)
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();
        await h.SetDoseStatus(status);

        foreach (var at in new[] { SecondDue, MissedDue, MissedDue.AddHours(3) })
        {
            h.Clock.Now = at;
            await h.RunOnce();
        }

        h.Sender.Sent.Should().ContainSingle();
        (await h.Doses()).Single().Status.Should().Be(status);
        (await h.Outbox()).Should().BeEmpty();
    }

    [Theory] // RM-52
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptedOutOrInactivePatient_IsNeverEscalated(bool optedOut)
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();
        if (optedOut) await h.SetPatient(PatientA, optedOutAt: At0803.AddMinutes(1));
        else await h.SetPatient(PatientA, active: false);

        foreach (var at in new[] { SecondDue, MissedDue, MissedDue.AddHours(3) })
        {
            h.Clock.Now = at;
            await h.RunOnce();
        }

        h.Sender.Sent.Should().ContainSingle();
        var dose = (await h.Doses()).Single();
        dose.Status.Should().Be(DoseStatus.Pending);
        dose.RemindersSent.Should().Be(1);
        (await h.Outbox()).Should().BeEmpty();
    }

    [Fact] // RM-53
    public async Task SecondSendFails_KeepsRemindersSentAtOne_AndTheNextTickRetriesOnce()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();
        h.Sender.FailFor.Add(NumberA);

        h.Clock.Now = SecondDue;
        await h.RunOnce(expectedFailures: 1);
        var afterFailure = (await h.Doses()).Single();
        afterFailure.RemindersSent.Should().Be(1);
        afterFailure.LastSentAt.Should().Be(At0803);

        h.Sender.FailFor.Clear();
        h.Clock.Now = SecondDue.AddSeconds(30);
        await h.RunOnce();
        await h.RunOnce();

        h.Sender.Sent.Should().HaveCount(2);
        var retried = (await h.Doses()).Single();
        retried.RemindersSent.Should().Be(2);
        retried.LastSentAt.Should().Be(SecondDue.AddSeconds(30));
    }

    [Fact] // RM-53
    public async Task OneFailingSecondReminder_DoesNotBlockTheOtherDoseOrPatient()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, NumberA, "Ammi Jaan", medicines: [("Panadol", null, "08:00"), ("Brufen", null, "08:02")]);
        await AddPatient(cs, PatientB, NumberB, "Abba Jee", medicines: [("Disprin", null, "08:00")]);
        await h.RunOnce();
        h.Sender.Sent.Should().HaveCount(3);
        h.Sender.FailForMedicines.Add("Panadol");

        h.Clock.Now = SecondDue;
        await h.RunOnce(expectedFailures: 1);

        h.Sender.Sent.Skip(3).Select(s => s.Template.BodyParameters[1]).Should().BeEquivalentTo("Brufen", "Disprin");
        var doses = await h.Doses();
        doses.Single(d => d.Medicines == "Panadol").RemindersSent.Should().Be(1);
        doses.Single(d => d.Medicines == "Brufen").RemindersSent.Should().Be(2);
        doses.Single(d => d.Medicines == "Disprin").RemindersSent.Should().Be(2);
    }

    [Fact] // RM-54
    public async Task ShortTimers_FromOptions_MoveTheFollowUpForward()
    {
        var (h, cs) = await NewHarness();
        h.SchedulerOptions = new ReminderSchedulerOptions { SecondReminderAfterMinutes = 2, MissedAfterSecondMinutes = 3 };
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();

        h.Clock.Now = At0803.AddMinutes(2);
        await h.RunOnce();
        h.Sender.Sent.Should().HaveCount(2);
        h.Clock.Now = At0803.AddMinutes(5);
        await h.RunOnce();

        (await h.Doses()).Single().Status.Should().Be(DoseStatus.Missed);
        (await h.Outbox()).Should().ContainSingle();
    }

    [Fact] // RM-55
    public async Task TheFollowUp_LogsNoNumberNameOrMedicine_ButTheDoseId()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, NumberA, "Ammi Jaan", medicines: PanadolAndBrufen);
        await h.RunOnce();
        h.Clock.Now = SecondDue;
        await h.RunOnce();
        h.Clock.Now = MissedDue;
        await h.RunOnce();
        h.Clock.Now = At0803.AddDays(1);
        await h.RunOnce();
        h.Sender.FailFor.Add(NumberA); // a failing second reminder is logged too
        h.Clock.Now = SecondDue.AddDays(1);
        await h.RunOnce(expectedFailures: 1);

        var doseId = (await h.Doses()).First().Id;
        h.Log.AllText.Should().Contain("Second dose reminder sent").And.Contain("Dose marked missed").And.Contain(doseId.ToString());
        h.Log.AllText.Should().NotContain(NumberA).And.NotContain("Ammi").And.NotContain("Panadol").And.NotContain("Brufen");
    }

    [Fact] // RM-68: a timeout is not a shutdown; the tick goes on with the next patient
    public async Task SecondReminderTimesOut_CountsAsFailure_AndTheNextPatientStillGetsHers()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, NumberA, "Ammi Jaan", medicines: PanadolAndBrufen);
        await AddPatient(cs, PatientB, NumberB, "Abba Jee", medicines: [("Disprin", null, "08:00")]);
        await h.RunOnce();
        h.Sender.TimeoutFor.Add(NumberA);

        h.Clock.Now = SecondDue;
        await h.RunOnce(expectedFailures: 1);

        h.Sender.Sent.Skip(2).Should().ContainSingle().Which.Number.Should().Be(NumberB);
        var doses = await h.Doses();
        doses.Single(d => d.PatientId == PatientA).RemindersSent.Should().Be(1, "the timed-out send is retried at the next tick");
        doses.Single(d => d.PatientId == PatientB).RemindersSent.Should().Be(2);
    }

    [Fact] // RM-68: the first reminder timing out is handled the same way
    public async Task FirstReminderTimesOut_CountsAsFailure_AndTheNextPatientStillGetsHers()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, NumberA, medicines: PanadolAndBrufen);
        await AddPatient(cs, PatientB, NumberB, medicines: [("Disprin", null, "08:00")]);
        h.Sender.TimeoutFor.Add(NumberA);

        await h.RunOnce(expectedFailures: 1);

        h.Sender.Sent.Should().ContainSingle().Which.Number.Should().Be(NumberB);
    }

    [Fact] // RM-69: after downtime a second reminder that is too late is not sent; the dose goes to Missed quietly
    public async Task SecondReminder_MoreThanTheGraceLate_IsSkipped_AndTheDoseIsMissedWithoutAMessage()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();

        h.Clock.Now = SecondDue.AddMinutes(DoseEventStore.EscalationGraceMinutes); // 40 minutes after the first reminder
        await h.RunOnce();

        h.Sender.Sent.Should().ContainSingle("no second reminder, no message about Missed");
        var dose = (await h.Doses()).Single();
        dose.Status.Should().Be(DoseStatus.Missed);
        dose.RemindersSent.Should().Be(1);
        var row = (await h.Outbox()).Should().ContainSingle().Subject;
        row.Type.Should().Be(nameof(DoseMissed));
    }

    [Fact] // RM-69: just inside the grace the second reminder is still sent
    public async Task SecondReminder_JustInsideTheGrace_IsStillSent()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();

        h.Clock.Now = SecondDue.AddMinutes(DoseEventStore.EscalationGraceMinutes).AddSeconds(-1);
        await h.RunOnce();

        h.Sender.Sent.Should().HaveCount(2);
        (await h.Doses()).Single().Status.Should().Be(DoseStatus.Pending);
        (await h.Outbox()).Should().BeEmpty();
    }

    [Fact] // RM-70: a reply that lands between "find" and "mark missed" wins
    public async Task ReplyBetweenFindAndMarkMissed_BeatsMissed_AndWritesNoEvent()
    {
        var (h, cs) = await NewHarness();
        await AddPatient(cs, PatientA, medicines: PanadolAndBrufen);
        await h.RunOnce();
        h.Clock.Now = SecondDue;
        await h.RunOnce();
        h.Clock.Now = MissedDue;

        await using var db = PostgresFixture.CreateContext(cs);
        var store = new DoseEventStore(db, h.Clock);
        var found = await store.FindDosesToMarkMissedAsync(PatientA, 30, 30, CancellationToken.None);
        await h.SetDoseStatus(DoseStatus.Taken); // the patient answers right now

        var marked = await store.MarkMissedAsync(found.Should().ContainSingle().Subject, CancellationToken.None);

        marked.Should().BeFalse();
        (await h.Doses()).Single().Status.Should().Be(DoseStatus.Taken);
        (await h.Outbox()).Should().BeEmpty();
    }
}
