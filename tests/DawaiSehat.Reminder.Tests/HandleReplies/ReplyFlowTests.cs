using System.Collections.Concurrent;
using System.Net;
using System.Text;
using DawaiSehat.Contracts;
using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Data.Outbox;
using DawaiSehat.Reminder.Features.HandleReplies;
using DawaiSehat.Reminder.Features.ReceiveReplies;
using DawaiSehat.Reminder.Features.SendReminders;
using DawaiSehat.Reminder.Messaging;
using DawaiSehat.Reminder.Messaging.Interfaces;
using DawaiSehat.Reminder.Tests.Integration;
using DawaiSehat.Reminder.Tests.Webhook;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static DawaiSehat.Reminder.Tests.SyncSchedules.Events;

namespace DawaiSehat.Reminder.Tests.HandleReplies;

// Test plan: RM-33 to RM-46, RM-62 to RM-67, RM-72 to RM-79. The whole path: signed POST /webhook -> real PostgreSQL (Docker must be running)
// -> reply handler -> dose row. Fixed clock and a recording sender: no real WhatsApp, no real waiting.
[Collection("postgres")]
[Trait("Category", "Integration")]
public class ReplyFlowTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string AppSecret = "test-app-secret";
    private const string Number = MetaPayloads.Sender; // 920000000001, a placeholder

    // 10:30 in Karachi on Monday 7 Dec 2026. The 10:00 dose (05:00 UTC) is 30 minutes old.
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 5, 30, 0, TimeSpan.Zero);

    private readonly FixedClock _clock = new(Now);
    private readonly RecordingSender _sender = new();
    private readonly CapturingLoggerProvider _logs = new();
    private WebApplicationFactory<Program> _factory = null!;
    private string _cs = null!;

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingSender : IWhatsappSender
    {
        public ConcurrentQueue<(string Number, string Text)> Messages { get; } = new();
        public bool Fail { get; set; }

        /// <summary>The next this-many sends fail, then sends work again.</summary>
        public int FailNext { get; set; }

        /// <summary>The next this-many sends time out (TaskCanceledException, like an HttpClient timeout), then sends work again.</summary>
        public int TimeoutNext { get; set; }

        /// <summary>Runs when a send succeeds (a test can cancel the request here).</summary>
        public Action? AfterSuccessfulSend { get; set; }

        /// <summary>Every call to SendMessageAsync, failed or not.</summary>
        public int SendCalls;

        public Task SendMessageAsync(string phoneNumber, string message)
        {
            Interlocked.Increment(ref SendCalls);
            if (TimeoutNext-- > 0) throw new TaskCanceledException("The request timed out");
            if (Fail || FailNext-- > 0) throw new HttpRequestException("Meta says no for " + phoneNumber);
            Messages.Enqueue((phoneNumber, message));
            AfterSuccessfulSend?.Invoke();
            return Task.CompletedTask;
        }

        public ConcurrentQueue<string> TemplateNumbers { get; } = new();

        // The scheduler sends reminders as templates (used by the STOP test).
        public Task SendTemplateAsync(string phoneNumber, TemplateMessage template)
        {
            TemplateNumbers.Enqueue(phoneNumber);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _lines = new();
        public string AllText => string.Join("\n", _lines);
        public ILogger CreateLogger(string categoryName) => new Capture(_lines);
        public void Dispose() { }

        private sealed class Capture(ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue(formatter(state, exception));
        }
    }

    public async Task InitializeAsync()
    {
        // Pooling off: this class opens many short connections to its own database, and pooled ones would
        // pile up (one pool per database) until PostgreSQL says "too many clients" to the other test classes.
        _cs = await postgres.CreateMigratedDatabaseAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("WhatsApp:UseFake", "true");
            b.UseSetting("WhatsApp:AppSecret", AppSecret);
            b.UseSetting("ConnectionStrings:reminder-db", _cs);
            b.UseSetting("Reminder:TickSeconds", "3600"); // the scheduler must not interfere
            b.ConfigureServices(s =>
            {
                // Removes ALL hosted services of the Reminder app (the ReminderScheduler, which would run a tick at start-up
                // with the fixed clock and change the doses these tests prepare, and also the Kafka consumer and the outbox
                // publisher if they were registered; they are off here without ConnectionStrings:kafka anyway).
                // Tests call RunSchedulerOnce themselves.
                s.RemoveAll<IHostedService>();
                s.AddLogging(l => l.AddProvider(_logs));
                s.AddSingleton<TimeProvider>(_clock);
                s.AddSingleton<IWhatsappSender>(_sender);
            });
        });
        _ = _factory.Server;
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private async Task AddPatient(Guid id, string number = Number, bool active = true, DateTimeOffset? optedOutAt = null)
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        db.Patients.Add(new PatientRow
        {
            Id = id, Name = "Ammi Jaan", WhatsappNumber = number, Language = "ur", TimeZone = "Asia/Karachi",
            IsActive = active, OptedOutAt = optedOutAt, AppliedAt = T0, WelcomedAt = T0, // already welcomed: these tests are not about the welcome
        });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> AddDose(Guid patientId, DateTimeOffset scheduledAt, string status = DoseStatus.Pending)
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        var dose = new DoseEventRow
        {
            Id = Guid.NewGuid(), PatientId = patientId, ScheduledAt = scheduledAt, Medicines = "Panadol 500mg",
            Status = status, RemindersSent = 1, LastSentAt = scheduledAt, CreatedAt = scheduledAt,
        };
        db.DoseEvents.Add(dose);
        await db.SaveChangesAsync();
        return dose.Id;
    }

    private async Task<DoseEventRow> Dose(Guid id)
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        return await db.DoseEvents.AsNoTracking().SingleAsync(d => d.Id == id);
    }

    private async Task<PatientRow> Patient(Guid id)
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        return await db.Patients.AsNoTracking().SingleAsync(p => p.Id == id);
    }

    private async Task<List<OutboxMessage>> Outbox()
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        return await db.OutboxMessages.AsNoTracking().OrderBy(m => m.CreatedAt).ToListAsync();
    }

    private async Task<int> StoredMessages()
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        return await db.InboundMessages.CountAsync();
    }

    private Task<HttpResponseMessage> Post(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhook") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Hub-Signature-256", WebhookSignature.Compute(bytes, AppSecret));
        return _factory.CreateClient().SendAsync(request);
    }

    // Meta's timestamp: by default "just now" (the fixed clock), so the message is not stale.
    private static string TextPayload(string id, string text, DateTimeOffset? sentAt = null) =>
        MetaPayloads.Text(id, text, timestamp: (sentAt ?? Now).ToUnixTimeSeconds());

    private async Task Say(string text, string id = "wamid.R1", DateTimeOffset? sentAt = null)
    {
        var response = await Post(TextPayload(id, text, sentAt));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            $"the webhook answered {(int)response.StatusCode} {response.StatusCode} with body '{body}'; app log:\n{_logs.AllText}");
    }

    private static readonly DateTimeOffset Dose1000 = Now.AddMinutes(-30);

    // ---- tests ------------------------------------------------------------------------------------

    [Fact] // RM-33
    public async Task Taken_UpdatesTheDose_AndThanksThePatient()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("le li");

        var dose = await Dose(doseId);
        dose.Status.Should().Be(DoseStatus.Taken);
        dose.ResponseIntent.Should().Be("Taken");
        dose.RespondedAt.Should().Be(Now);
        _sender.Messages.Should().ContainSingle().Which.Should().Be((Number, ReplyTexts.Taken));
    }

    [Fact] // RM-34
    public async Task SameMessageDeliveredTwice_ChangesTheDoseOnce_AndAnswersOnce()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("le li", "wamid.DUP");
        await Say("le li", "wamid.DUP");

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Taken);
        _sender.Messages.Should().ContainSingle();
        (await StoredMessages()).Should().Be(1);
    }

    [Fact] // RM-35
    public async Task TwoParallelLeLi_ChangeTheDoseOnce_AndAnswerOnce()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        var responses = await Task.WhenAll(
            Post(TextPayload("wamid.P1", "le li")),
            Post(TextPayload("wamid.P2", "le li")),
            Post(TextPayload("wamid.P3", "le li")));

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Taken);
        _sender.Messages.Should().ContainSingle();
        (await StoredMessages()).Should().Be(3);
    }

    [Theory] // RM-36
    [InlineData("baad mein", "Later", ReplyTextKind.Later)]
    [InlineData("abhi nahi", "Later", ReplyTextKind.Later)]
    [InlineData("nahi", "NotTaken", ReplyTextKind.NotTaken)]
    public async Task LaterAndNotTaken_KeepTheDosePending_StoreTheIntent_AndAcknowledge(string text, string intent, ReplyTextKind kind)
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say(text);

        var dose = await Dose(doseId);
        dose.Status.Should().Be(DoseStatus.Pending);
        dose.ResponseIntent.Should().Be(intent);
        dose.RespondedAt.Should().Be(Now);
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(kind == ReplyTextKind.Later ? ReplyTexts.Later : ReplyTexts.NotTaken);
    }

    public enum ReplyTextKind { Later, NotTaken }

    [Fact] // RM-36: after "baad mein" the patient can still say "le li"
    public async Task Later_ThenTaken_StillClosesTheDose()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("baad mein", "wamid.L1");
        await Say("le li", "wamid.L2");

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Taken);
    }

    [Fact] // RM-37
    public async Task UnknownReply_AsksYesNo_AndChangesNothing()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("mausam acha hai");

        var dose = await Dose(doseId);
        dose.Status.Should().Be(DoseStatus.Pending);
        dose.ResponseIntent.Should().BeNull();
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unknown);
    }

    [Fact] // RM-38
    public async Task Unwell_SetsStatus_AndSendsTheFixedSafetyMessage_WithoutPromisingAnAlert()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("seene mein dard hai");

        var dose = await Dose(doseId);
        dose.Status.Should().Be(DoseStatus.Unwell);
        dose.ResponseIntent.Should().Be("Unwell");
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
        ReplyTexts.Unwell.Should().Contain("1122").And.NotContain("caregiver").And.NotContain("alert");
    }

    [Fact] // RM-38: no pending dose at all
    public async Task Unwell_WithNoDose_StillSendsTheSafetyMessage()
    {
        await AddPatient(PatientA);

        await Say("seene mein dard hai");

        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
    }

    [Fact] // RM-38: the dose is already Taken
    public async Task Unwell_AfterTheDoseIsTaken_StillSendsTheSafetyMessage()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("le li", "wamid.U1");
        await Say("seene mein dard hai", "wamid.U2");

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Taken);
        _sender.Messages.Select(m => m.Text).Should().Equal(ReplyTexts.Taken, ReplyTexts.Unwell);
    }

    [Fact] // RM-38: the second unwell message must not be swallowed because the dose is already Unwell
    public async Task TwoUnwellMessagesInARow_BothGetTheSafetyMessage()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("seene mein dard hai", "wamid.W1");
        await Say("seene mein dard hai", "wamid.W2");

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Unwell);
        _sender.Messages.Select(m => m.Text).Should().Equal(ReplyTexts.Unwell, ReplyTexts.Unwell);
    }

    [Fact] // RM-38: inactive patient, dose untouched
    public async Task Unwell_FromAnInactivePatient_StillSendsTheSafetyMessage_AndDoesNotTouchTheDose()
    {
        await AddPatient(PatientA, active: false);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("seene mein dard hai");

        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending);
    }

    [Fact] // RM-38: an inactive record does not hide an active one with the same number
    public async Task InactiveAndActiveWithTheSameNumber_TheActiveOneIsUsed()
    {
        await AddPatient(PatientB, active: false);
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("le li");

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Taken);
    }

    [Fact] // RM-38: the dose update fails (table gone), the safety message is still sent
    public async Task Unwell_WhenTheDoseUpdateFails_StillSendsTheSafetyMessage()
    {
        await AddPatient(PatientA);
        await using (var db = PostgresFixture.CreateContext(_cs))
            await db.Database.ExecuteSqlRawAsync("DROP TABLE dose_events");

        await Say("seene mein dard hai");

        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
        _logs.AllText.Should().Contain("Marking dose unwell failed");
    }

    [Fact] // RM-38: an old redelivery of an unwell message is still answered
    public async Task Unwell_WithOldSentAt_StillSendsTheSafetyMessage()
    {
        await AddPatient(PatientA);

        await Say("seene mein dard hai", sentAt: Now.AddHours(-5));

        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
    }

    [Fact] // RM-38: one failed send is tried once more
    public async Task Unwell_WhenTheFirstSendFails_IsSentAgain()
    {
        await AddPatient(PatientA);
        _sender.FailNext = 1;

        await Say("seene mein dard hai");

        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
        _logs.AllText.Should().Contain("Send failed, trying once more");
    }

    [Fact] // RM-38: after two failures we give up, but the webhook still answers 200
    public async Task Unwell_WhenBothSendsFail_StillReturns200()
    {
        await AddPatient(PatientA);
        _sender.FailNext = 2;

        await Say("seene mein dard hai");

        _sender.Messages.Should().BeEmpty();
        _logs.AllText.Should().Contain("Reply handling failed: HttpRequestException");
    }

    [Fact] // RM-47: Meta's SentAt decides the window and responded_at
    public async Task SentAt_IsUsedForTheWindowAndForRespondedAt()
    {
        await AddPatient(PatientA);
        var sentAt = Now.AddMinutes(-5);
        var inWindowOfSentAt = await AddDose(PatientA, sentAt.AddMinutes(-119));

        await Say("le li", sentAt: sentAt);

        var dose = await Dose(inWindowOfSentAt);
        dose.Status.Should().Be(DoseStatus.Taken);
        dose.RespondedAt.Should().Be(sentAt);
    }

    [Fact] // RM-47: a SentAt far in the future is not believed
    public async Task SentAtInTheFuture_IsClampedToNow()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("le li", sentAt: Now.AddHours(1));

        (await Dose(doseId)).RespondedAt.Should().Be(Now);
    }

    [Theory] // RM-47: a stale redelivery must not touch a newer pending dose
    [InlineData("le li")]
    [InlineData("baad mein")]
    [InlineData("mausam acha hai")]
    public async Task OldSentAt_WithANewerPendingDose_ChangesNothingAndSendsNothing(string text)
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say(text, sentAt: Now.AddHours(-3));

        var dose = await Dose(doseId);
        dose.Status.Should().Be(DoseStatus.Pending);
        dose.ResponseIntent.Should().BeNull();
        _sender.Messages.Should().BeEmpty();
    }

    [Fact] // RM-47: even if the old reply fits the old dose, 10+ minutes old means ignored
    public async Task SentAtOlderThanTenMinutes_IsIgnoredEvenForAMatchingDose()
    {
        await AddPatient(PatientA);
        var sentAt = Now.AddMinutes(-11);
        var doseId = await AddDose(PatientA, sentAt.AddMinutes(-20));

        await Say("le li", sentAt: sentAt);

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending);
        _sender.Messages.Should().BeEmpty();
    }

    [Theory] // RM-39
    [InlineData("STOP")]
    [InlineData("  Stop  ")]
    [InlineData("stop")]
    [InlineData("Stop.")]
    [InlineData("STOP!")]
    [InlineData("stop 🙏")]
    [InlineData("...stop?!  ")]
    public async Task Stop_OptsOutOnce_SendsConfirmation_AndTheSchedulerSendsNothingAfterwards(string text)
    {
        await AddPatient(PatientA);
        await AddPatient(PatientB, number: "920000000002"); // positive control: not opted out
        var doseId = await AddDose(PatientA, Dose1000);

        await Say(text, "wamid.S1");

        (await Patient(PatientA)).OptedOutAt.Should().Be(Now);
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending, "STOP does nothing else");
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.StopConfirmation);

        // The scheduler, ticking at the 10:00 dose time of the next day, must skip the opted-out patient.
        await AddScheduleAt1000(PatientA);
        await AddScheduleAt1000(PatientB);
        var tomorrow = new FixedClock(Now.AddDays(1).AddMinutes(-27)); // 10:03 Karachi
        await RunSchedulerOnce(tomorrow);
        await using var db = PostgresFixture.CreateContext(_cs);
        (await db.DoseEvents.CountAsync(d => d.PatientId == PatientA)).Should().Be(1, "no new dose row for an opted-out patient");
        (await db.DoseEvents.CountAsync(d => d.PatientId == PatientB)).Should().Be(1, "the scheduler works: a patient who did not opt out gets a dose");
        _sender.TemplateNumbers.Should().Equal("920000000002");
    }

    [Fact] // RM-40: STOP from an inactive patient does nothing
    public async Task Stop_FromAnInactivePatient_DoesNothing()
    {
        await AddPatient(PatientA, active: false);

        await Say("stop");

        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
        _sender.Messages.Should().BeEmpty();
    }

    [Fact] // RM-39: a failed confirmation is sent once more
    public async Task Stop_WhenTheFirstConfirmationFails_IsSentAgain()
    {
        await AddPatient(PatientA);
        _sender.FailNext = 1;

        await Say("stop");

        (await Patient(PatientA)).OptedOutAt.Should().Be(Now);
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.StopConfirmation);
    }

    [Fact] // RM-39
    public async Task StopTwice_IsFine_FirstDateIsKept_AndBothAreConfirmed()
    {
        await AddPatient(PatientA);

        await Say("stop", "wamid.S1");
        await Say("STOP", "wamid.S2");

        (await Patient(PatientA)).OptedOutAt.Should().Be(Now);
        _sender.Messages.Select(m => m.Text).Should().Equal(ReplyTexts.StopConfirmation, ReplyTexts.StopConfirmation);
    }

    [Fact] // RM-40: STOP is a whole-message match, a sentence containing the word is not STOP
    public async Task StopInsideASentence_IsNotStop()
    {
        await AddPatient(PatientA);

        await Say("please stop the pain");
        await Say("stop. please", "wamid.R2");
        await Say("s.t.o.p", "wamid.R3");

        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
    }

    [Fact] // RM-41
    public async Task OptedOutPatient_GetsNoAnswerAndNoChange_ExceptTheSafetyMessageWhenUnwell()
    {
        await AddPatient(PatientA, optedOutAt: Now.AddDays(-1));
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("le li", "wamid.O1");
        _sender.Messages.Should().BeEmpty();
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending);

        await Say("seene mein dard hai", "wamid.O2");
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending, "an opted-out patient's doses are not changed");
    }

    [Fact] // RM-42
    public async Task UnknownSender_ChangesNothing_AndSendsNothing()
    {
        await AddPatient(PatientA, number: "920000000002");
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("le li"); // from 920000000001, nobody we know

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending);
        _sender.Messages.Should().BeEmpty();
        (await StoredMessages()).Should().Be(1, "the message is still stored");
    }

    [Theory] // RM-43
    [InlineData(-121)] // older than 2 hours
    [InlineData(5)]    // in the future
    public async Task DoseOlderThanTwoHours_OrInTheFuture_IsIgnored(int minutesFromNow)
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Now.AddMinutes(minutesFromNow));

        await Say("le li");

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending);
        _sender.Messages.Should().BeEmpty();
    }

    [Fact] // RM-43: the edge is inclusive and the NEWEST pending dose wins
    public async Task NewestPendingDoseInTheWindow_IsTheOneThatChanges()
    {
        await AddPatient(PatientA);
        var oldest = await AddDose(PatientA, Now.AddMinutes(-120));
        var newest = await AddDose(PatientA, Now.AddMinutes(-10));

        await Say("le li");

        (await Dose(newest)).Status.Should().Be(DoseStatus.Taken);
        (await Dose(oldest)).Status.Should().Be(DoseStatus.Pending);
    }

    [Fact] // RM-44
    public async Task AudioMessage_IsStoredButIgnoredByTheHandler()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        var response = await Post(MetaPayloads.Audio("wamid.A1", "media-1"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending);
        _sender.Messages.Should().BeEmpty();
        (await StoredMessages()).Should().Be(1);
    }

    [Fact] // RM-45
    public async Task SendingTheAnswerFails_StillReturns200_AndTheMessageIsKept()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);
        _sender.Fail = true;

        var response = await Post(TextPayload("wamid.F1", "le li"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredMessages()).Should().Be(1);
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Taken, "the update happened before the send");
        _logs.AllText.Should().Contain("Reply handling failed: HttpRequestException");
    }

    [Fact] // RM-46
    public async Task Logs_ContainNoNumberAndNoMessageText()
    {
        await AddPatient(PatientA);
        await AddDose(PatientA, Dose1000);

        await Say("le li secretword", "wamid.G1");
        await Say("seene mein dard hai", "wamid.G2");
        await Say("stop", "wamid.G3");
        _sender.Fail = true;
        await Say("stop", "wamid.G4");

        _logs.AllText.Should().Contain(PatientA.ToString());
        _logs.AllText.Should().NotContain(Number).And.NotContain("secretword")
            .And.NotContain("seene").And.NotContain("Ammi").And.NotContain("Panadol");
    }

    // ---- STOP words and the restart path (START) ----------------------------------------------------

    [Theory] // RM-135
    [InlineData("  Band Karo  ")]
    [InlineData("band   karo")]
    [InlineData("band karo!")]
    [InlineData("BAND KAREIN")]
    [InlineData("band kar do")]
    [InlineData("band kar   do 🙏")]
    [InlineData("بند کرو")]
    [InlineData("اسٹاپ")]
    [InlineData("روکیں")]
    [InlineData("بند کریں۔")]
    [InlineData("بند   کرو")]
    [InlineData("روكيں")]         // روكيں with Arabic kaf and Arabic yeh
    [InlineData("روکىں")]         // alef maksura instead of Urdu yeh
    [InlineData("اس‌ٹاپ")]   // اس‌ٹاپ with a ZWNJ inside
    [InlineData("اس‍ٹاپ")]   // with a ZWJ inside
    [InlineData("بَنْد کرو")]     // with fatha and sukun
    [InlineData("روکُیں۔")] // روکُیں with damma, then the Urdu full stop
    public async Task UrduAndRomanStopWords_OptOut(string text)
    {
        await AddPatient(PatientA);

        await Say(text);

        (await Patient(PatientA)).OptedOutAt.Should().Be(Now);
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.StopConfirmation);
    }

    [Theory] // RM-136: whole-message match only
    [InlineData("dawai band hai")]
    [InlineData("band karo ye sab")]
    [InlineData("mere bachon ne dawai band kar di")]
    [InlineData("بند کریں دوا")]
    [InlineData("band")]    // a bare "band" is deliberately not a STOP word ("the medicine is finished")
    [InlineData("بند")]     // the bare Urdu word means the same as bare "band"
    [InlineData("بند ہے")]
    [InlineData("BAND.")]
    [InlineData("band hai")]
    public async Task StopWordInsideASentence_DoesNotOptOut(string text)
    {
        await AddPatient(PatientA);

        await Say(text);

        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
        _sender.Messages.Should().NotContain(m => m.Text == ReplyTexts.StopConfirmation);
    }

    [Theory] // RM-137
    [InlineData("start")]
    [InlineData("START")]
    [InlineData("  Start  ")]
    [InlineData("Start!")]
    [InlineData("...start?!  ")]
    [InlineData("start 🙏")]
    [InlineData("shuru")]
    [InlineData("SHURU.")]
    [InlineData("dobara shuru")]
    [InlineData("Dobara   Shuru")]
    [InlineData("shuru karo")]
    [InlineData("Shuru Karo!")]
    [InlineData("شروع")]
    [InlineData("شروع۔")]
    [InlineData("شُروع")]         // شُروع with a damma
    [InlineData("شر‌وع")]         // ZWNJ inside
    public async Task StartWords_AfterStop_ClearOptOut_AndConfirm(string text)
    {
        await AddPatient(PatientA, optedOutAt: Now.AddDays(-1));

        await Say(text);

        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
        _sender.Messages.Should().ContainSingle().Which.Should().Be((Number, ReplyTexts.StartConfirmation));
    }

    [Fact] // RM-137: STOP, then START, through the real handler
    public async Task StopThenStart_OptsOutAndBackIn()
    {
        await AddPatient(PatientA);

        await Say("stop", "wamid.S1");
        (await Patient(PatientA)).OptedOutAt.Should().Be(Now);
        await Say("START", "wamid.S2");

        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
        _sender.Messages.Select(m => m.Text).Should().Equal(ReplyTexts.StopConfirmation, ReplyTexts.StartConfirmation);
        ReplyTexts.StopConfirmation.Should().Contain("START");
    }

    [Theory] // RM-138: START inside a sentence is not START
    [InlineData("please start the medicine")]
    [InlineData("shuru kar do")]
    [InlineData("kab shuru")]
    public async Task StartInsideASentence_DoesNotOptIn(string text)
    {
        await AddPatient(PatientA, optedOutAt: Now.AddDays(-1));

        await Say(text);

        (await Patient(PatientA)).OptedOutAt.Should().Be(Now.AddDays(-1));
        _sender.Messages.Should().BeEmpty();
    }

    [Theory] // RM-139: not opted out: "start" is NOT swallowed, it is read like any other reply
    [InlineData("start")]
    [InlineData("shuru")]
    public async Task Start_WhenNotOptedOut_IsTreatedLikeAnyOtherReply(string text)
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say(text, "wamid.N1");

        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending);
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unknown, "not understood: the normal question");
        _sender.Messages.Should().NotContain(m => m.Text == ReplyTexts.StartConfirmation);

        await Say("le li", "wamid.N2"); // the dose answer still works
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Taken);
    }

    [Theory] // RM-140: an archived patient gets no answer and no change
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_FromAnInactivePatient_DoesNothing(bool optedOut)
    {
        var optedOutAt = optedOut ? Now.AddDays(-1) : (DateTimeOffset?)null;
        await AddPatient(PatientA, active: false, optedOutAt: optedOutAt);

        await Say("start");

        (await Patient(PatientA)).OptedOutAt.Should().Be(optedOutAt);
        _sender.Messages.Should().BeEmpty();
    }

    [Fact] // RM-141: Meta delivers the same START twice
    public async Task Start_DeliveredTwice_ConfirmsOnce()
    {
        await AddPatient(PatientA, optedOutAt: Now.AddDays(-1));

        await Say("start", "wamid.DUP");
        await Say("start", "wamid.DUP");

        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.StartConfirmation);
        (await StoredMessages()).Should().Be(1);
    }

    [Fact] // RM-141: two different START messages at the same time: one confirmation, the others send nothing
    public async Task TwoParallelStarts_ClearOnce_AndConfirmOnce()
    {
        await AddPatient(PatientA, optedOutAt: Now.AddDays(-1));

        var responses = await Task.WhenAll(
            Post(TextPayload("wamid.P1", "start")),
            Post(TextPayload("wamid.P2", "shuru")),
            Post(TextPayload("wamid.P3", "START")));

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
        _sender.Messages.Select(m => m.Text).Should().ContainSingle()
            .Which.Should().Be(ReplyTexts.StartConfirmation, "only the update that changed the row confirms; the losers send nothing");
    }

    [Fact] // RM-142: a restart never triggers a second welcome
    public async Task StopThenStart_DoesNotResetWelcome_AndNoWelcomeIsSent()
    {
        await AddPatient(PatientA);
        await AddScheduleAt1000(PatientA);

        await Say("stop", "wamid.S1");
        await Say("start", "wamid.S2");

        var patient = await Patient(PatientA);
        patient.WelcomedAt.Should().Be(T0);
        patient.WelcomeAttempts.Should().Be(0);
        await RunSchedulerOnce(_clock); // 10:30, no dose due (the 10:00 dose is past its grace window)
        _sender.TemplateNumbers.Should().BeEmpty("no welcome and no catch-up reminder");
        (await Patient(PatientA)).WelcomedAt.Should().Be(T0);
    }

    [Fact] // RM-143: the scheduler resumes after START, with no catch-up for the opted-out period
    public async Task AfterStart_TheSchedulerRemindsAgain_ButNeverCatchesUpTheStoppedPeriod()
    {
        await AddPatient(PatientA, optedOutAt: Now.AddDays(-2));
        await AddScheduleAt1000(PatientA);
        await RunSchedulerOnce(_clock);
        await using (var before = PostgresFixture.CreateContext(_cs))
            (await before.DoseEvents.CountAsync()).Should().Be(0, "opted out: nothing is created");

        await Say("start");

        await RunSchedulerOnce(_clock); // 10:30: the 10:00 dose of "the stopped period" is not created late
        await using (var db = PostgresFixture.CreateContext(_cs))
            (await db.DoseEvents.CountAsync()).Should().Be(0, "no dose rows for the past period");
        _sender.TemplateNumbers.Should().BeEmpty();

        await RunSchedulerOnce(new FixedClock(Now.AddDays(1).AddMinutes(-27))); // 10:03 next day
        await using var after = PostgresFixture.CreateContext(_cs);
        (await after.DoseEvents.CountAsync(d => d.PatientId == PatientA)).Should().Be(1);
        _sender.TemplateNumbers.Should().Equal(Number);
    }

    [Fact] // RM-144: a START confirmation that fails once is sent again; the opt-in is already saved
    public async Task Start_WhenTheFirstConfirmationFails_IsSentAgain()
    {
        await AddPatient(PatientA, optedOutAt: Now.AddDays(-1));
        _sender.FailNext = 1;

        await Say("start");

        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.StartConfirmation);
    }

    [Fact] // RM-144: both tries fail: still 200, the opt-in stays saved, error type logged
    public async Task Start_WhenBothConfirmationsFail_Returns200_AndStaysOptedIn()
    {
        await AddPatient(PatientA, optedOutAt: Now.AddDays(-1));
        _sender.Fail = true;

        await Say("start");

        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
        _sender.SendCalls.Should().Be(2, "the confirmation is tried exactly twice");
        _sender.Messages.Should().BeEmpty();
    }

    [Fact] // RM-145: an opted-out patient who is unwell still gets the safety message; START afterwards works
    public async Task OptedOutPatient_UnwellStillAnswered_AndStartStillWorks()
    {
        await AddPatient(PatientA, optedOutAt: Now.AddDays(-1));
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("seene mein dard hai", "wamid.U1");
        await Say("le li", "wamid.U2");
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending, "still opted out: doses are not changed");
        await Say("start", "wamid.U3");

        _sender.Messages.Select(m => m.Text).Should().Equal(ReplyTexts.Unwell, ReplyTexts.StartConfirmation);
        (await Patient(PatientA)).OptedOutAt.Should().BeNull();
    }

    [Theory] // RM-145: an opted-out patient writing a bare STOP-like word changes nothing and gets no answer
    [InlineData("band")]
    [InlineData("hmm")]
    public async Task OptedOutPatient_WritingBareBand_ChangesNothing_AndGetsNoAnswer(string text)
    {
        var optedOutAt = Now.AddDays(-1);
        await AddPatient(PatientA, optedOutAt: optedOutAt);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say(text);

        (await Patient(PatientA)).OptedOutAt.Should().Be(optedOutAt);
        (await Dose(doseId)).Status.Should().Be(DoseStatus.Pending);
        _sender.Messages.Should().BeEmpty();
    }

    [Fact] // RM-146: logs hold ids only
    public async Task StartAndStopWords_LogNoNumberAndNoText()
    {
        await AddPatient(PatientA);

        await Say("band karo", "wamid.L1");
        await Say("dobara shuru", "wamid.L2");
        await Say("start", "wamid.L3");

        _logs.AllText.Should().Contain(PatientA.ToString());
        _logs.AllText.Should().NotContain(Number).And.NotContain("dobara").And.NotContain("Ammi");
    }

    // ---- scheduler helper for the STOP test --------------------------------------------------------

    private async Task AddScheduleAt1000(Guid patientId)
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        db.PatientSchedules.Add(new PatientScheduleRow
        {
            Id = Guid.NewGuid(), PatientId = patientId, MedicationId = Guid.NewGuid(), MedicationName = "Panadol",
            DoseQuantity = 1, Instructions = "AfterFood", StartDate = new DateOnly(2026, 12, 1),
            TimeOfDay = new TimeOnly(10, 0), DaysOfWeek = [1, 2, 3, 4, 5, 6, 7],
        });
        await db.SaveChangesAsync();
    }

    private async Task RunSchedulerOnce(TimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddSingleton<IWhatsappSender>(_sender);
        services.AddSingleton(new WhatsappTemplates(Options.Create(new WhatsappOptions())));
        services.AddDbContext<ReminderDbContext>(o => o.UseNpgsql(_cs));
        services.AddScoped<DoseEventStore>();
        using var provider = services.BuildServiceProvider();

        var scheduler = new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(), clock,
            Options.Create(new ReminderSchedulerOptions()), new NoSchedulerLock(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ReminderScheduler>.Instance);
        var result = await scheduler.RunOnceAsync(CancellationToken.None);
        result.Failed.Should().Be(0);
    }

    [Fact] // RM-62
    public async Task Unwell_WritesOnePatientUnwellEvent_EvenWithNoPendingDose()
    {
        await AddPatient(PatientA);

        await Say("seene mein dard hai");

        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
        var row = (await Outbox()).Should().ContainSingle().Subject;
        row.Topic.Should().Be(Topics.Doses);
        row.Key.Should().Be(PatientA.ToString());
        row.Type.Should().Be(nameof(PatientUnwell));
        row.SentAt.Should().BeNull();
        row.CreatedAt.Should().Be(Now);
        var evt = System.Text.Json.JsonSerializer.Deserialize<PatientUnwell>(row.Payload,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        evt.Should().Be(new PatientUnwell(row.Id, Now, PatientA));
        row.Payload.Should().NotContain("seene").And.NotContain(Number);
    }

    [Fact] // RM-62: one event per processed message; the same Meta message delivered twice is processed once
    public async Task Unwell_TwoMessages_TwoEvents_ButTheSameMessageDeliveredTwice_OneEvent()
    {
        await AddPatient(PatientA);

        await Say("seene mein dard hai", id: "wamid.U1");
        await Say("seene mein dard hai", id: "wamid.U1");
        (await Outbox()).Should().ContainSingle();

        await Say("tabiyat kharab hai", id: "wamid.U2");
        (await Outbox()).Should().HaveCount(2);
    }

    [Fact] // RM-62: no event for other intents, and none for an unknown sender
    public async Task OtherReplies_AndUnknownSenders_WriteNoEvent()
    {
        await AddPatient(PatientA);
        await AddDose(PatientA, Dose1000);

        await Say("baad mein", id: "wamid.O1");
        await Post(MetaPayloads.Text("wamid.O2", "seene mein dard hai", from: "920000000099", timestamp: Now.ToUnixTimeSeconds()));

        (await Outbox()).Should().BeEmpty();
    }

    [Fact] // RM-63: the safety message never depends on the outbox
    public async Task Unwell_WhenTheOutboxWriteFails_StillSendsTheSafetyMessage_AndLogsOnlyTheErrorType()
    {
        await AddPatient(PatientA);
        await using (var db = PostgresFixture.CreateContext(_cs))
            await db.Database.ExecuteSqlRawAsync("DROP TABLE outbox_messages");

        await Say("seene mein dard hai");

        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
        _logs.AllText.Should().Contain("Writing the unwell event failed").And.Contain(PatientA.ToString());
        _logs.AllText.Should().NotContain(Number).And.NotContain("Ammi").And.NotContain("seene");
    }

    [Fact] // RM-64: the event is also written for an opted-out patient (safety first)
    public async Task Unwell_FromAnOptedOutPatient_StillWritesTheEvent()
    {
        await AddPatient(PatientA, optedOutAt: Now.AddDays(-1));

        await Say("seene mein dard hai");

        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
        (await Outbox()).Should().ContainSingle();
    }

    [Fact] // RM-65: both safety sends fail, the caregiver is still told
    public async Task Unwell_WhenBothSafetySendsFail_StillWritesTheEvent()
    {
        await AddPatient(PatientA);
        _sender.Fail = true;

        await Say("seene mein dard hai");

        (await Outbox()).Should().ContainSingle();
    }

    // ---- timeouts and cancellation (RM-66, RM-67) --------------------------------------------------

    private static InboundMessage Unwell(string id = "wamid.T1") =>
        new(id, Number, InboundMessageType.Text, "seene mein dard hai", null, Now, Now);

    [Fact] // RM-66: an HttpClient timeout is a TaskCanceledException while our token is NOT cancelled
    public async Task Unwell_WhenTheFirstSafetySendTimesOut_TheSecondAttemptStillHappens()
    {
        await AddPatient(PatientA);
        _sender.TimeoutNext = 1;
        await using var db = PostgresFixture.CreateContext(_cs);
        var handler = new ReplyHandler(db, _sender, _clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReplyHandler>.Instance);

        await handler.HandleAsync(Unwell(), CancellationToken.None);

        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Unwell);
        (await Outbox()).Should().ContainSingle();
    }

    [Fact] // RM-67: the alert row is written even when the request is cancelled after the safety message
    public async Task Unwell_WhenTheRequestIsCancelledAfterTheSafetyMessage_TheEventIsStillWritten()
    {
        await AddPatient(PatientA);
        using var cts = new CancellationTokenSource();
        _sender.AfterSuccessfulSend = cts.Cancel;
        await using var db = PostgresFixture.CreateContext(_cs);
        var handler = new ReplyHandler(db, _sender, _clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReplyHandler>.Instance);

        await handler.HandleAsync(Unwell(), cts.Token);

        _sender.Messages.Should().ContainSingle();
        (await Outbox()).Should().ContainSingle();
    }

    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    [Fact] // RM-72
    public async Task Taken_WritesOneDoseTakenEvent_InTheSameStep_WithTheDoseDetails()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);

        await Say("le li");

        var row = (await Outbox()).Should().ContainSingle().Subject;
        row.Topic.Should().Be(Topics.Doses);
        row.Key.Should().Be(PatientA.ToString());
        row.Type.Should().Be(nameof(DoseTaken));
        row.SentAt.Should().BeNull();
        var evt = System.Text.Json.JsonSerializer.Deserialize<DoseTaken>(row.Payload, WebJson)!;
        evt.Should().Be(new DoseTaken(row.Id, Now, PatientA, doseId, Dose1000, Now));
        row.Payload.Should().NotContain("le li").And.NotContain(Number).And.NotContain("Panadol");
    }

    [Fact] // RM-73
    public async Task Taken_TwoParallelReplies_WriteOneEvent()
    {
        await AddPatient(PatientA);
        await AddDose(PatientA, Dose1000);

        await Task.WhenAll(
            Post(TextPayload("wamid.T1", "le li")),
            Post(TextPayload("wamid.T2", "le li")),
            Post(TextPayload("wamid.T3", "le li")));

        (await Outbox()).Should().ContainSingle().Which.Type.Should().Be(nameof(DoseTaken));
        _sender.Messages.Should().ContainSingle();
    }

    [Fact] // RM-73: the same Meta message delivered twice
    public async Task Taken_SameMessageTwice_WritesOneEvent()
    {
        await AddPatient(PatientA);
        await AddDose(PatientA, Dose1000);

        await Say("le li", "wamid.T1");
        await Say("le li", "wamid.T1");

        (await Outbox()).Should().ContainSingle();
    }

    [Fact] // RM-74
    public async Task TakenReply_WithNoPendingDose_OrAStaleReply_WritesNoEvent()
    {
        await AddPatient(PatientA);

        await Say("le li", "wamid.N1"); // no dose at all
        await AddDose(PatientA, Dose1000);
        await Say("le li", "wamid.N2", sentAt: Now.AddMinutes(-11)); // older than 10 minutes: ignored

        (await Outbox()).Should().BeEmpty();
    }

    [Fact] // RM-74: unwell marks the dose Unwell and writes only the unwell event
    public async Task Unwell_WithAPendingDose_WritesNoDoseTakenEvent()
    {
        await AddPatient(PatientA);
        await AddDose(PatientA, Dose1000);

        await Say("seene mein dard hai");

        (await Outbox()).Should().ContainSingle().Which.Type.Should().Be(nameof(PatientUnwell));
    }

    [Fact] // RM-75: the thank-you never depends on the outbox
    public async Task Taken_WhenTheOutboxWriteFails_StillMarksTheDoseTaken_AndThanksThePatient()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);
        await using (var db = PostgresFixture.CreateContext(_cs))
            await db.Database.ExecuteSqlRawAsync("DROP TABLE outbox_messages");

        await Say("le li");

        var dose = await Dose(doseId);
        dose.Status.Should().Be(DoseStatus.Taken);
        dose.ResponseIntent.Should().Be("Taken");
        _sender.Messages.Should().ContainSingle().Which.Should().Be((Number, ReplyTexts.Taken));
        _logs.AllText.Should().Contain("Writing the taken event failed").And.Contain(PatientA.ToString());
        _logs.AllText.Should().NotContain(Number).And.NotContain("Ammi").And.NotContain("Panadol");
    }

    [Fact] // RM-76: a dose that is no longer Pending is not changed and writes no event
    public async Task Taken_WhenAnotherReplyAlreadyChangedTheDose_WritesNoEvent_AndSendsNoSecondAnswer()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000, status: DoseStatus.Missed);

        await Say("le li");

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Missed); // not Pending: not linked
        (await Outbox()).Should().BeEmpty();
        _sender.Messages.Should().BeEmpty();
    }

    // Makes the next "failures" inserts into outbox_messages fail, then lets them through. A sequence is not rolled back
    // with the transaction, so the counter survives the failed tries.
    private async Task FailNextOutboxInserts(int failures)
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        await db.Database.ExecuteSqlRawAsync("CREATE SEQUENCE fail_seq");
        await db.Database.ExecuteSqlRawAsync(
            "CREATE FUNCTION fail_first() RETURNS trigger AS $$ BEGIN IF nextval('fail_seq') <= " + failures +
            " THEN RAISE EXCEPTION 'simulated failure'; END IF; RETURN NEW; END $$ LANGUAGE plpgsql");
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_first BEFORE INSERT ON outbox_messages FOR EACH ROW EXECUTE FUNCTION fail_first()");
    }

    [Fact] // RM-77: one failed try does not lose the event
    public async Task Taken_WhenTheFirstTryFails_TheSecondTryWritesTheEvent_AndThePatientIsThankedOnce()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);
        await FailNextOutboxInserts(1);

        await Say("le li");

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Taken);
        (await Outbox()).Should().ContainSingle().Which.Type.Should().Be(nameof(DoseTaken));
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Taken);
    }

    [Fact] // RM-77: both tries fail, so the dose is marked without the event and the patient is thanked
    public async Task Taken_WhenBothTriesFail_MarksTheDoseWithoutTheEvent_AndThanksThePatientOnce()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);
        await FailNextOutboxInserts(2);

        await Say("le li");

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Taken);
        (await Outbox()).Should().BeEmpty();
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Taken);
        _logs.AllText.Should().Contain("try 1").And.Contain("try 2");
    }

    // Throws on the FIRST commit, AFTER the database has committed: the same as a connection that breaks while the
    // answer "committed" travels back. The code cannot tell this from a failed commit, except by looking at the dose.
    private sealed class FailAfterFirstCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        private int _commits;

        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _commits) == 1) throw new InvalidOperationException("connection lost after commit");
            return Task.CompletedTask;
        }
    }

    [Fact] // RM-78: the commit succeeded but the answer was lost
    public async Task Taken_WhenTheCommitSucceededButAnErrorFollows_StillThanksThePatient_AndKeepsTheEvent()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);
        await using var db = new ReminderDbContext(new DbContextOptionsBuilder<ReminderDbContext>()
            .UseNpgsql(_cs).AddInterceptors(new FailAfterFirstCommit()).Options);
        var handler = new ReplyHandler(db, _sender, _clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReplyHandler>.Instance);

        await handler.HandleAsync(new InboundMessage("wamid.C1", Number, InboundMessageType.Text, "le li", null, Now, Now), CancellationToken.None);

        (await Dose(doseId)).Status.Should().Be(DoseStatus.Taken);
        (await Outbox()).Should().ContainSingle().Which.Type.Should().Be(nameof(DoseTaken)); // one event, not two
        _sender.Messages.Should().ContainSingle().Which.Text.Should().Be(ReplyTexts.Taken);
    }

    [Fact] // RM-79: a dose made Taken earlier by another reply is not answered again
    public async Task Taken_WhenAnotherReplyAlreadyMadeTheDoseTaken_IsNotAnsweredAgain()
    {
        await AddPatient(PatientA);
        var doseId = await AddDose(PatientA, Dose1000);
        await using (var db = PostgresFixture.CreateContext(_cs))
            await db.DoseEvents.Where(d => d.Id == doseId).ExecuteUpdateAsync(set => set
                .SetProperty(d => d.Status, DoseStatus.Taken).SetProperty(d => d.ResponseIntent, "Taken")
                .SetProperty(d => d.RespondedAt, Now.AddSeconds(-5)));

        await Say("le li");

        _sender.Messages.Should().BeEmpty(); // not Pending any more: not linked at all
        (await Outbox()).Should().BeEmpty();
    }
}
