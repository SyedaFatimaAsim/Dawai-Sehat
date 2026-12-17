using System.Net;
using System.Text;
using System.Text.Json;
using DawaiSehat.Prescription.Features.Embeddings;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace DawaiSehat.Prescription.Tests.Embeddings;

// Errors, key handling and taskType of the Gemini generator. A fake HTTP handler plays the server; the real Gemini is never called.
public class GeminiRobustnessTests
{
    private const string FakeKey = "fake-key-for-tests-123";

    private sealed class CollectingLogger : ILogger<GeminiEmbeddingGenerator>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + " | " + exception);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return respond(request);
        }
    }

    private static HttpResponseMessage Ok(int count) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(new { embeddings = Enumerable.Range(0, count).Select(_ => new { values = Enumerable.Repeat(0.5f, 768) }) }),
            Encoding.UTF8, "application/json"),
    };

    private static GeminiEmbeddingGenerator Create(HttpMessageHandler handler, CollectingLogger logger, string key = FakeKey) =>
        new(new HttpClient(handler), Options.Create(new GeminiOptions { ApiKey = key }), logger);

    private static Handler Throwing(Exception ex) => new(_ => throw ex);

    [Fact] // PX-87
    public async Task ApiKeyWithLineBreak_IsTrimmedInTheHeader()
    {
        var handler = new Handler(_ => Ok(1));

        await Create(handler, new CollectingLogger(), FakeKey + "\n").GenerateAsync(["a"]);

        handler.Request!.Headers.GetValues("x-goog-api-key").Should().ContainSingle().Which.Should().Be(FakeKey);
    }

    [Fact] // PX-88
    public async Task InvalidKeyFormat_NeverPutsTheKeyInAnExceptionMessageOrLog()
    {
        // Simulates the HTTP stack refusing the header value: such errors (FormatException) quote the value.
        var badKey = "bad key \u0001 with control char";
        var logger = new CollectingLogger();
        var handler = Throwing(new FormatException($"The format of value '{badKey}' is invalid."));

        var act = () => Create(handler, logger, badKey).GenerateAsync(["a"]);

        var ex = (await act.Should().ThrowAsync<GeminiEmbeddingException>()).Which;
        ex.ToString().Should().NotContain("control char");
        ex.InnerException.Should().BeNull(); // not kept: it could hold the key
        logger.Lines.Should().NotBeEmpty().And.OnlyContain(l => !l.Contains("control char"));
    }

    [Fact] // PX-89
    public async Task Status429_ThrowsTypedExceptionWithTheStatus_AndLogsIt()
    {
        var logger = new CollectingLogger();
        var handler = new Handler(_ => new HttpResponseMessage((HttpStatusCode)429));

        var act = () => Create(handler, logger).GenerateAsync(["a"]);

        var ex = (await act.Should().ThrowAsync<GeminiEmbeddingException>()).Which;
        ex.StatusCode.Should().Be(429);
        logger.Lines.Should().ContainSingle().Which.Should().Contain("429").And.NotContain(FakeKey);
    }

    [Fact] // PX-90
    public async Task NetworkError_IsWrappedWithTheInnerException()
    {
        var act = () => Create(Throwing(new HttpRequestException("connection refused")), new CollectingLogger()).GenerateAsync(["a"]);

        (await act.Should().ThrowAsync<GeminiEmbeddingException>()).Which.InnerException.Should().BeOfType<HttpRequestException>();
    }

    [Fact] // PX-91
    public async Task Timeouts_AndOpenCircuit_AreWrappedInOurTypedException()
    {
        var timeout = () => Create(Throwing(new TimeoutRejectedException("timeout")), new CollectingLogger()).GenerateAsync(["a"]);
        var canceledByTimeout = () => Create(Throwing(new TaskCanceledException("t", new TimeoutException())), new CollectingLogger()).GenerateAsync(["a"]);
        var circuit = () => Create(Throwing(new BrokenCircuitException("open")), new CollectingLogger()).GenerateAsync(["a"]);

        (await timeout.Should().ThrowAsync<GeminiEmbeddingException>()).Which.InnerException.Should().BeOfType<TimeoutRejectedException>();
        (await canceledByTimeout.Should().ThrowAsync<GeminiEmbeddingException>()).Which.InnerException.Should().BeOfType<TaskCanceledException>();
        (await circuit.Should().ThrowAsync<GeminiEmbeddingException>()).Which.InnerException.Should().BeOfType<BrokenCircuitException>();
    }

    [Fact] // PX-92
    public async Task CallerCancellation_IsNotWrapped()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new Handler(_ => throw new OperationCanceledException(cts.Token));

        var act = () => Create(handler, new CollectingLogger()).GenerateAsync(["a"], cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact] // PX-93
    public async Task WrongNumberOfVectors_Throws()
    {
        var act = () => Create(new Handler(_ => Ok(1)), new CollectingLogger()).GenerateAsync(["a", "b"]);

        await act.Should().ThrowAsync<GeminiEmbeddingException>().WithMessage("*unexpected answer*");
    }

    [Fact] // PX-94
    public async Task TaskType_FromOptions_IsSentPerRequest_AndOmittedWhenNotGiven()
    {
        var withType = new Handler(_ => Ok(2));
        var without = new Handler(_ => Ok(1));
        var options = new EmbeddingGenerationOptions { AdditionalProperties = new() { ["taskType"] = "RETRIEVAL_DOCUMENT" } };

        await Create(withType, new CollectingLogger()).GenerateAsync(["a", "b"], options);
        await Create(without, new CollectingLogger()).GenerateAsync(["a"]);

        using var body = JsonDocument.Parse(withType.Body!);
        body.RootElement.GetProperty("requests").EnumerateArray().Should().OnlyContain(r => r.GetProperty("taskType").GetString() == "RETRIEVAL_DOCUMENT");
        without.Body.Should().NotContain("taskType");
    }
}
