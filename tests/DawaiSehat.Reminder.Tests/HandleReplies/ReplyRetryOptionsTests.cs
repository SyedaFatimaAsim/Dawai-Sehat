using System.Net;
using System.Text;
using DawaiSehat.Reminder.Features.HandleReplies;
using DawaiSehat.Reminder.Features.ReceiveReplies;
using DawaiSehat.Reminder.Tests.Webhook;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Reminder.Tests.HandleReplies;

// Test plan: RM-161 to RM-163, RM-165 and RM-167. No database needed.
public class ReplyRetryOptionsTests
{
    private static ValidateOptionsResult Validate(Action<ReplyRetryOptions> change)
    {
        var options = new ReplyRetryOptions();
        change(options);
        return new ReplyRetryOptionsValidator().Validate(null, options);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact] // RM-161
    public void Defaults_AreValid_AndAreThePlannedValues()
    {
        var o = new ReplyRetryOptions();

        new ReplyRetryOptionsValidator().Validate(null, o).Succeeded.Should().BeTrue();
        (o.Enabled, o.IntervalSeconds, o.MaxAttempts, o.MaxAgeMinutes, o.MinAgeSeconds).Should().Be((true, 30, 5, 60, 120));
    }

    [Theory] // RM-161
    [InlineData("IntervalSeconds", 0)]
    [InlineData("IntervalSeconds", -1)]
    [InlineData("MaxAttempts", 0)]
    [InlineData("MaxAgeMinutes", 0)]
    [InlineData("MinAgeSeconds", -5)]
    [InlineData("MaxAgeMinutes", 1)] // 60 s is not longer than MinAge 120 s: nothing could ever be retried
    public void ZeroOrNegativeValues_AreRefused(string setting, int value)
    {
        var result = Validate(o =>
        {
            switch (setting)
            {
                case "IntervalSeconds": o.IntervalSeconds = value; break;
                case "MaxAttempts": o.MaxAttempts = value; break;
                case "MaxAgeMinutes": o.MaxAgeMinutes = value; break;
                default: o.MinAgeSeconds = value; break;
            }
        });

        result.Failed.Should().BeTrue();
    }

    [Fact] // RM-162
    public void ABadSettingStopsTheStart_EvenWhenTheSweeperIsDisabled()
    {
        var services = new ServiceCollection();
        services.AddReplyRetry(Config(("ReplyRetry:MaxAttempts", "0"), ("ReplyRetry:Enabled", "false")));
        using var provider = services.BuildServiceProvider();

        var read = () => provider.GetRequiredService<IOptions<ReplyRetryOptions>>().Value;

        read.Should().Throw<OptionsValidationException>();
    }

    [Theory] // RM-162
    [InlineData("Host=x", null, true)]
    [InlineData("Host=x", "false", false)]
    [InlineData(null, null, false)]
    public void TheSweeperStartsOnlyWithADatabaseAndWhenNotDisabled(string? connectionString, string? enabled, bool expected)
    {
        var services = new ServiceCollection();

        var added = services.AddReplyRetry(Config(("ConnectionStrings:reminder-db", connectionString), ("ReplyRetry:Enabled", enabled)));

        added.Should().Be(expected);
        services.Any(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType == typeof(ReplyRetryService)).Should().Be(expected);
    }

    // The store and handler of these two tests are fakes: no database. Marking the message must never change the 200.
    private sealed class BrokenMarkingStore : IInboundMessageStore
    {
        public Task<bool> TryAddAsync(InboundMessage message, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task MarkHandledAsync(string id, CancellationToken cancellationToken) => throw new InvalidOperationException("db down");
        public Task<RecordedFailure?> RecordFailureAsync(string id, CancellationToken cancellationToken) => throw new InvalidOperationException("db down");
        public Task<ClaimedInboundMessage?> ClaimForRetryAsync(ReplyRetryOptions options, CancellationToken cancellationToken) =>
            Task.FromResult<ClaimedInboundMessage?>(null);
    }

    private sealed class HandlerStub(bool fails) : IReplyHandler
    {
        public Task HandleAsync(InboundMessage message, CancellationToken cancellationToken) =>
            fails ? throw new InvalidOperationException("boom") : Task.CompletedTask;
    }

    [Theory] // RM-163
    [InlineData(false)] // handler works, marking fails
    [InlineData(true)] // handler fails, recording the failure fails too
    public async Task WhenMarkingItselfFails_TheWebhookStillAnswers200(bool handlerFails)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("WhatsApp:UseFake", "true");
            b.UseSetting("WhatsApp:AppSecret", "test-app-secret");
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IInboundMessageStore>(new BrokenMarkingStore());
                s.AddSingleton<IReplyHandler>(new HandlerStub(handlerFails));
            });
        });
        var bytes = Encoding.UTF8.GetBytes(MetaPayloads.Text("wamid.M1", "le li"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhook") { Content = new ByteArrayContent(bytes) };
        request.Headers.Add("X-Hub-Signature-256", WebhookSignature.Compute(bytes, "test-app-secret"));

        var response = await factory.CreateClient().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private sealed class WarningCapture : ILoggerProvider
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Logger(Lines);
        public void Dispose() { }

        private sealed class Logger(List<(LogLevel, string)> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (lines) lines.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private sealed class CancelingHandler(CancellationTokenSource client, bool fails) : IReplyHandler
    {
        public bool SawCancellation { get; private set; }

        public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
        {
            client.Cancel(); // the client goes away while we work
            await Task.Delay(100, CancellationToken.None);
            SawCancellation = cancellationToken.IsCancellationRequested;
            if (fails) throw new InvalidOperationException("boom");
        }
    }

    [Theory] // RM-165: the marking calls never use the request's token
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkingUsesItsOwnToken_SoAClientDisconnectCannotLeaveTheMessageUnmarked(bool handlerFails)
    {
        var store = new InMemoryInboundMessageStore();
        using var client = new CancellationTokenSource();
        var handler = new CancelingHandler(client, handlerFails);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("WhatsApp:UseFake", "true");
            b.UseSetting("WhatsApp:AppSecret", "test-app-secret");
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IInboundMessageStore>(store);
                s.AddSingleton<IReplyHandler>(handler);
            });
        });
        var bytes = Encoding.UTF8.GetBytes(MetaPayloads.Text("wamid.C1", "le li"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhook") { Content = new ByteArrayContent(bytes) };
        request.Headers.Add("X-Hub-Signature-256", WebhookSignature.Compute(bytes, "test-app-secret"));

        try { await factory.CreateClient().SendAsync(request, client.Token); }
        catch (OperationCanceledException) { /* the client gave up: fine, the server side is what we check */ }
        await Task.Delay(500);

        handler.SawCancellation.Should().BeTrue("the test must really cancel the request token");
        if (handlerFails)
        {
            store.Failed.Should().ContainSingle();
            store.FailureTokenWasCancelled.Should().BeFalse();
        }
        else
        {
            store.Handled.Should().ContainSingle();
            store.MarkTokenWasCancelled.Should().BeFalse();
        }
    }

    [Fact] // RM-167: the webhook's own failed try can be the one that reaches MaxAttempts
    public async Task WebhookFailure_ThatReachesMaxAttempts_LogsOneWarningWithTheRowIdOnly()
    {
        var logs = new WarningCapture();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("WhatsApp:UseFake", "true");
            b.UseSetting("WhatsApp:AppSecret", "test-app-secret");
            b.UseSetting("ReplyRetry:MaxAttempts", "1");
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IInboundMessageStore>(new InMemoryInboundMessageStore());
                s.AddSingleton<IReplyHandler>(new HandlerStub(true));
                s.AddLogging(l => l.AddProvider(logs));
            });
        });
        var bytes = Encoding.UTF8.GetBytes(MetaPayloads.Text("wamid.W1", "le li"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhook") { Content = new ByteArrayContent(bytes) };
        request.Headers.Add("X-Hub-Signature-256", WebhookSignature.Compute(bytes, "test-app-secret"));

        (await factory.CreateClient().SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        var warnings = logs.Lines.Where(l => l.Level == LogLevel.Warning && l.Text.Contains("reached 1 attempts")).ToList();
        warnings.Should().ContainSingle();
        warnings[0].Text.Should().NotContain("wamid").And.NotContain(MetaPayloads.Sender).And.NotContain("le li");
    }
}
