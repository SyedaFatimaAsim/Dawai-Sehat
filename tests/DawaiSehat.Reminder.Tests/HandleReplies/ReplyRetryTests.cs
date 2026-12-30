using System.Net;
using System.Text;
using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Features.HandleReplies;
using DawaiSehat.Reminder.Features.ReceiveReplies;
using DawaiSehat.Reminder.Messaging;
using DawaiSehat.Reminder.Messaging.Interfaces;
using DawaiSehat.Reminder.Tests.Integration;
using DawaiSehat.Reminder.Tests.Webhook;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Reminder.Tests.HandleReplies;

// Test plan: RM-148 to RM-160, RM-166 and RM-168 (and RM-164 in RetentionServiceTests). A failed reply handler is retried by ReplyRetryService. Real PostgreSQL (Docker must be running),
// a clock the test moves forward, a recording WhatsApp sender, and a handler that wraps the real one and fails on demand.
[Collection("postgres")]
[Trait("Category", "Integration")]
public class ReplyRetryTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string AppSecret = "test-app-secret";
    private const string Number = MetaPayloads.Sender;
    private const string UnknownNumber = "920000000009";
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 5, 30, 0, TimeSpan.Zero);
    private static readonly Guid PatientA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private readonly MovableClock _clock = new(Start);
    private readonly Recorder _sender = new();
    private readonly FailureSwitch _switch = new();
    private readonly ListLoggerProvider _appLogs = new();
    private WebApplicationFactory<Program> _factory = null!;
    private string _cs = null!;

    private sealed class MovableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Recorder : IWhatsappSender
    {
        private readonly List<string> _texts = [];
        public List<string> Texts { get { lock (_texts) return [.. _texts]; } }

        public Task SendMessageAsync(string phoneNumber, string message)
        {
            lock (_texts) _texts.Add(message);
            return Task.CompletedTask;
        }

        public Task SendTemplateAsync(string phoneNumber, TemplateMessage template) => Task.CompletedTask;
    }

    /// <summary>Decides which messages the wrapped handler fails on, and counts its calls.</summary>
    private sealed class FailureSwitch
    {
        public Func<InboundMessage, bool> ShouldFail { get; set; } = _ => false;
        public TimeSpan Delay { get; set; }
        public int Calls;
    }

    private sealed class FlakyHandler(ReplyHandler inner, FailureSwitch control) : IReplyHandler
    {
        public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref control.Calls);
            if (control.Delay > TimeSpan.Zero) await Task.Delay(control.Delay, cancellationToken);
            // The exception text holds a number and the message text on purpose: the logs must show the type only.
            if (control.ShouldFail(message)) throw new InvalidOperationException($"boom {message.From} {message.Body}");
            await inner.HandleAsync(message, cancellationToken);
        }
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];
        public List<(LogLevel Level, string Text)> Lines { get { lock (_lines) return [.. _lines]; } }
        public string AllText => string.Join("\n", Lines.Select(l => l.Text));
        public ILogger CreateLogger(string categoryName) => new Capture(_lines);
        public void Dispose() { }

        private sealed class Capture(List<(LogLevel, string)> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (lines) lines.Add((logLevel, formatter(state, exception) + exception?.Message));
            }
        }
    }

    public async Task InitializeAsync()
    {
        _cs = await postgres.CreateMigratedDatabaseAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("WhatsApp:UseFake", "true");
            b.UseSetting("WhatsApp:AppSecret", AppSecret);
            b.UseSetting("ConnectionStrings:reminder-db", _cs);
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IHostedService>(); // the tests run the sweeper themselves
                s.AddLogging(l => l.AddProvider(_appLogs));
                s.AddSingleton<TimeProvider>(_clock);
                s.AddSingleton<IWhatsappSender>(_sender);
                s.AddSingleton(_switch);
                s.AddScoped<ReplyHandler>();
                s.AddScoped<IReplyHandler, FlakyHandler>();
            });
        });
        _ = _factory.Server;

        await using var db = PostgresFixture.CreateContext(_cs);
        db.Patients.Add(new PatientRow
        {
            Id = PatientA, Name = "Ammi Jaan", WhatsappNumber = Number, Language = "ur", TimeZone = "Asia/Karachi",
            IsActive = true, AppliedAt = Start, WelcomedAt = Start,
        });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private async Task<HttpResponseMessage> Post(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhook") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Hub-Signature-256", WebhookSignature.Compute(bytes, AppSecret));
        return await _factory.CreateClient().SendAsync(request);
    }

    private async Task Say(string text, string id, string from = Number)
    {
        var response = await Post(MetaPayloads.Text(id, text, from, _clock.Now.ToUnixTimeSeconds()));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<InboundMessageRow> Row(string id)
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        return await db.InboundMessages.AsNoTracking().SingleAsync(m => m.WhatsappMessageId == id);
    }

    private async Task AddDose(DateTimeOffset scheduledAt)
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        db.DoseEvents.Add(new DoseEventRow
        {
            Id = Guid.NewGuid(), PatientId = PatientA, ScheduledAt = scheduledAt, Medicines = "Panadol 500mg",
            Status = DoseStatus.Pending, RemindersSent = 1, LastSentAt = scheduledAt, CreatedAt = scheduledAt,
        });
        await db.SaveChangesAsync();
    }

    private async Task<string> DoseStatusNow()
    {
        await using var db = PostgresFixture.CreateContext(_cs);
        return await db.DoseEvents.AsNoTracking().Select(d => d.Status).SingleAsync();
    }

    private ReplyRetryService Sweeper(ReplyRetryOptions? options = null, ILogger<ReplyRetryService>? logger = null) =>
        new(_factory.Services.GetRequiredService<IServiceScopeFactory>(), _clock, Options.Create(options ?? new ReplyRetryOptions()),
            logger ?? new ListLogger());

    private sealed class ListLogger : ILogger<ReplyRetryService>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];
        public List<(LogLevel Level, string Text)> Lines { get { lock (_lines) return [.. _lines]; } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((logLevel, formatter(state, exception) + exception?.Message));
        }
    }

    private void HandlerFailsForEverything() => _switch.ShouldFail = _ => true;
    private void HandlerWorks() => _switch.ShouldFail = _ => false;

    // ---- tests ------------------------------------------------------------------------------------

    [Fact] // RM-148
    public async Task HandledMessage_GetsHandledAt_AndNoFailureIsCounted()
    {
        await AddDose(Start.AddMinutes(-30));

        await Say("le li", "wamid.OK");

        var row = await Row("wamid.OK");
        row.HandledAt.Should().Be(Start);
        row.HandleAttempts.Should().Be(0);
        row.LastAttemptAt.Should().BeNull();
        (await DoseStatusNow()).Should().Be(DoseStatus.Taken);
    }

    [Fact] // RM-149
    public async Task HandlerThrows_WebhookStill200_MessageStaysUnhandled_AndOneAttemptIsCounted()
    {
        HandlerFailsForEverything();

        await Say("le li", "wamid.FAIL"); // Say() asserts the 200

        var row = await Row("wamid.FAIL");
        row.HandledAt.Should().BeNull();
        row.HandleAttempts.Should().Be(1);
        row.LastAttemptAt.Should().Be(Start);
        _sender.Texts.Should().BeEmpty();
    }

    [Fact] // RM-150
    public async Task Sweeper_RetriesAFailedMessage_Succeeds_SetsHandledAt_AndAnswers()
    {
        await AddDose(Start.AddMinutes(-30));
        HandlerFailsForEverything();
        await Say("le li", "wamid.R1");
        HandlerWorks();
        _clock.Now = Start.AddMinutes(3);

        var handled = await Sweeper().RunOnceAsync(CancellationToken.None);

        handled.Should().Be(1);
        var row = await Row("wamid.R1");
        row.HandledAt.Should().Be(Start.AddMinutes(3));
        row.HandleAttempts.Should().Be(2);
        (await DoseStatusNow()).Should().Be(DoseStatus.Taken);
        _sender.Texts.Should().ContainSingle().Which.Should().Be(ReplyTexts.Taken);
        (await Sweeper().RunOnceAsync(CancellationToken.None)).Should().Be(0); // handled: never taken again
    }

    [Fact] // RM-151
    public async Task Sweeper_DoesNotTouchAFreshMessage_AndWaitsBetweenTries()
    {
        HandlerFailsForEverything();
        await Say("le li", "wamid.FRESH");
        HandlerWorks();

        _clock.Now = Start.AddSeconds(60); // younger than MinAge (120 s)
        (await Sweeper().RunOnceAsync(CancellationToken.None)).Should().Be(0);
        (await Row("wamid.FRESH")).HandleAttempts.Should().Be(1);

        HandlerFailsForEverything();
        _clock.Now = Start.AddSeconds(130); // old enough: tried once, fails
        await Sweeper().RunOnceAsync(CancellationToken.None);
        (await Row("wamid.FRESH")).HandleAttempts.Should().Be(2);

        _clock.Now = Start.AddSeconds(200); // only 70 s after the last try: not again yet
        await Sweeper().RunOnceAsync(CancellationToken.None);
        (await Row("wamid.FRESH")).HandleAttempts.Should().Be(2);
    }

    [Fact] // RM-152
    public async Task Sweeper_DoesNotTouchAMessageOlderThanMaxAge()
    {
        HandlerFailsForEverything();
        await Say("le li", "wamid.OLD");
        HandlerWorks();
        _clock.Now = Start.AddMinutes(61);

        (await Sweeper().RunOnceAsync(CancellationToken.None)).Should().Be(0);

        var row = await Row("wamid.OLD");
        row.HandledAt.Should().BeNull();
        row.HandleAttempts.Should().Be(1);
        _sender.Texts.Should().BeEmpty();
    }

    [Fact] // RM-153
    public async Task Sweeper_StopsAtMaxAttempts_AndWarnsOnce()
    {
        HandlerFailsForEverything();
        await Say("le li", "wamid.CAP");
        var logger = new ListLogger();

        for (var i = 1; i <= 8; i++)
        {
            _clock.Now = Start.AddMinutes(3 * i);
            await Sweeper(logger: logger).RunOnceAsync(CancellationToken.None);
        }

        var row = await Row("wamid.CAP");
        row.HandleAttempts.Should().Be(5); // the webhook's try plus four of the sweeper
        row.HandledAt.Should().BeNull();
        _switch.Calls.Should().Be(5);
        logger.Lines.Count(l => l.Level == LogLevel.Warning).Should().Be(1);
    }

    [Fact] // RM-154
    public async Task Messages_StoredBeforeTheMigration_AreMarkedHandled_AndNeverReplayed()
    {
        var cs = await postgres.CreateEmptyDatabaseAsync();
        await using (var db = PostgresFixture.CreateContext(cs))
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261229095142_AddRetentionIndexes");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inbound_messages (id, whatsapp_message_id, from_number, type, body, received_at)
                VALUES ({Guid.NewGuid()}, 'wamid.HISTORY', {Number}, 'text', 'le li', {Start.AddMinutes(-5)})
                """);
            await migrator.MigrateAsync();
        }

        await using var check = PostgresFixture.CreateContext(cs);
        var row = await check.InboundMessages.AsNoTracking().SingleAsync();
        row.HandledAt.Should().Be(Start.AddMinutes(-5));
        row.HandleAttempts.Should().Be(0);
        var claimed = await new PostgresInboundMessageStore(check, new MovableClock(Start))
            .ClaimForRetryAsync(new ReplyRetryOptions(), CancellationToken.None);
        claimed.Should().BeNull();
    }

    // The claim is protected twice: by FOR UPDATE SKIP LOCKED and by last_attempt_at (a claimed row is no longer due). This test shows the
    // result (one handler call for four sweepers); RM-168 proves SKIP LOCKED on its own with a row lock held by another connection.
    [Fact] // RM-155
    public async Task ParallelSweepers_HandleAMessageOnlyOnce()
    {
        await AddDose(Start.AddMinutes(-30));
        HandlerFailsForEverything();
        await Say("le li", "wamid.PAR");
        HandlerWorks();
        _switch.Delay = TimeSpan.FromMilliseconds(300); // the first sweeper is still busy while the others look
        _switch.Calls = 0;
        _clock.Now = Start.AddMinutes(3);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Sweeper().RunOnceAsync(CancellationToken.None)));

        results.Sum().Should().Be(1);
        _switch.Calls.Should().Be(1);
        (await Row("wamid.PAR")).HandleAttempts.Should().Be(2);
        _sender.Texts.Should().ContainSingle().Which.Should().Be(ReplyTexts.Taken); // one answer only
    }

    [Fact] // RM-156
    public async Task AFailingMessage_DoesNotBlockTheNextOne()
    {
        await AddDose(Start.AddMinutes(-30));
        HandlerFailsForEverything();
        await Say("nahi", "wamid.BAD");
        _clock.Now = Start.AddSeconds(5);
        await Say("le li", "wamid.GOOD");
        _switch.ShouldFail = m => m.WhatsappMessageId == "wamid.BAD"; // the first one keeps failing
        _clock.Now = Start.AddMinutes(3);

        var handled = await Sweeper().RunOnceAsync(CancellationToken.None);

        handled.Should().Be(1);
        (await Row("wamid.BAD")).HandledAt.Should().BeNull();
        (await Row("wamid.BAD")).HandleAttempts.Should().Be(2);
        (await Row("wamid.GOOD")).HandledAt.Should().NotBeNull();
        (await DoseStatusNow()).Should().Be(DoseStatus.Taken);
    }

    [Fact] // RM-157
    public async Task AnUnwellMessage_IsAnsweredOnRetry()
    {
        HandlerFailsForEverything();
        await Say("seene mein dard hai", "wamid.UNWELL");
        _sender.Texts.Should().BeEmpty();
        HandlerWorks();
        _clock.Now = Start.AddMinutes(3);

        await Sweeper().RunOnceAsync(CancellationToken.None);

        _sender.Texts.Should().ContainSingle().Which.Should().Be(ReplyTexts.Unwell);
        (await Row("wamid.UNWELL")).HandledAt.Should().NotBeNull();
    }

    [Fact] // RM-158
    public async Task IgnoredMessages_AreMarkedHandledAtOnce_AndNeverRetried()
    {
        await Post(MetaPayloads.Audio("wamid.AUDIO", "media-1"));
        await Say("le li", "wamid.STRANGER", from: UnknownNumber);

        (await Row("wamid.AUDIO")).HandledAt.Should().Be(Start);
        (await Row("wamid.STRANGER")).HandledAt.Should().Be(Start);
        _clock.Now = Start.AddMinutes(3);
        _switch.Calls = 0;
        (await Sweeper().RunOnceAsync(CancellationToken.None)).Should().Be(0);
        _switch.Calls.Should().Be(0);
    }

    [Fact] // RM-159
    public async Task SameMessageDeliveredTwice_RunsTheHandlerOnce()
    {
        await AddDose(Start.AddMinutes(-30));

        await Say("le li", "wamid.DUP");
        await Say("le li", "wamid.DUP");

        _switch.Calls.Should().Be(1);
        _sender.Texts.Should().ContainSingle();
    }

    [Fact] // RM-160
    public async Task Logs_ShowIdsAndErrorTypesOnly_NeverNumbersTextOrMessageIds()
    {
        HandlerFailsForEverything();
        await Say("seene mein dard hai", "wamid.SECRET1");
        var logger = new ListLogger();
        _clock.Now = Start.AddMinutes(3);
        await Sweeper(logger: logger).RunOnceAsync(CancellationToken.None);

        var all = _appLogs.AllText + "\n" + string.Join("\n", logger.Lines.Select(l => l.Text));
        all.Should().Contain("InvalidOperationException");
        all.Should().NotContain(Number).And.NotContain("seene").And.NotContain("dard").And.NotContain("wamid.SECRET1").And.NotContain("Ammi");
    }

    [Fact] // RM-166: honest window. A dose reply (Taken/Later/NotTaken) is ignored by ReplyHandler after 10 minutes (MaxReplyAge)
    public async Task ADoseReply_RetriedAfterTenMinutes_IsMarkedHandled_WithNoChangeAndNoAnswer()
    {
        await AddDose(Start.AddMinutes(-30));
        HandlerFailsForEverything();
        await Say("le li", "wamid.LATE");
        HandlerWorks();
        _clock.Now = Start.AddMinutes(11);

        await Sweeper().RunOnceAsync(CancellationToken.None);

        (await Row("wamid.LATE")).HandledAt.Should().NotBeNull();
        (await DoseStatusNow()).Should().Be(DoseStatus.Pending);
        _sender.Texts.Should().BeEmpty();
    }

    [Fact] // RM-166: ... but an unwell reply is still really retried, up to MaxAgeMinutes
    public async Task AnUnwellReply_RetriedAfterFiftyMinutes_IsStillAnswered()
    {
        HandlerFailsForEverything();
        await Say("seene mein dard hai", "wamid.UNWELL2");
        HandlerWorks();
        _clock.Now = Start.AddMinutes(50);

        await Sweeper().RunOnceAsync(CancellationToken.None);

        _sender.Texts.Should().ContainSingle().Which.Should().Be(ReplyTexts.Unwell);
    }

    [Fact] // RM-168: SKIP LOCKED on its own: a row locked by another connection is skipped, not waited for
    public async Task Claim_SkipsARowThatAnotherConnectionHasLocked()
    {
        HandlerFailsForEverything();
        await Say("le li", "wamid.LOCKED");
        _clock.Now = Start.AddMinutes(3);

        await using var locker = new Npgsql.NpgsqlConnection(_cs);
        await locker.OpenAsync();
        await using var transaction = await locker.BeginTransactionAsync();
        await using (var lockCommand = new Npgsql.NpgsqlCommand("SELECT id FROM inbound_messages FOR UPDATE", locker, transaction))
            await lockCommand.ExecuteScalarAsync();

        await using (var db = PostgresFixture.CreateContext(_cs))
        {
            var claimed = await new PostgresInboundMessageStore(db, _clock)
                .ClaimForRetryAsync(new ReplyRetryOptions(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            claimed.Should().BeNull(); // returned at once instead of waiting for the lock
        }
        (await Row("wamid.LOCKED")).HandleAttempts.Should().Be(1); // the skipped row was not counted

        await transaction.RollbackAsync();
        await using var db2 = PostgresFixture.CreateContext(_cs);
        (await new PostgresInboundMessageStore(db2, _clock).ClaimForRetryAsync(new ReplyRetryOptions(), CancellationToken.None))
            .Should().NotBeNull();
    }
}
