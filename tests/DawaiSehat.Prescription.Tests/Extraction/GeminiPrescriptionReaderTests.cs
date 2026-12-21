using System.Net;
using System.Text;
using System.Text.Json;
using DawaiSehat.Prescription.Features.Embeddings;
using DawaiSehat.Prescription.Features.Extraction;
using FluentAssertions;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Prescription.Tests.Extraction;

// The real Gemini is never called: a fake HttpMessageHandler plays the server. The answer shape is the one seen
// in a real call (text part with {"items":[...]}, thoughtSignature, finishReason, usageMetadata).
public class GeminiPrescriptionReaderTests
{
    private const string Key = "fake-key-for-tests-123";
    private static readonly byte[] Photo = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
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

    private static GeminiPrescriptionReader Create(StubHandler handler, string key = Key) =>
        new(new HttpClient(handler), Options.Create(new GeminiOptions { ApiKey = key }));

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Answer(string[] textParts, string finishReason = "STOP") => JsonSerializer.Serialize(new
    {
        candidates = new[]
        {
            new
            {
                content = new { role = "model", parts = textParts.Select(t => new { text = t, thoughtSignature = "sig" }).ToArray() },
                finishReason,
            },
        },
        usageMetadata = new { promptTokenCount = 1200, candidatesTokenCount = 80, totalTokenCount = 1280 },
        modelVersion = "gemini-2.5-flash-001",
    });

    private static string Answer(string itemsJson, string finishReason = "STOP") => Answer([$"{{\"items\":{itemsJson}}}"], finishReason);

    private static Task<Features.Extraction.PrescriptionReaderException> Fails(StubHandler handler) =>
        Assert.ThrowsAsync<PrescriptionReaderException>(() => Create(handler).ReadAsync(Photo, "image/jpeg", default));

    [Fact] // PX-115
    public async Task ReadAsync_SendsTheRequestInTheExpectedShape_KeyOnlyInTheHeader()
    {
        var handler = new StubHandler(_ => Json(Answer("[]")));

        await Create(handler).ReadAsync(Photo, "image/jpeg", default);

        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri!.ToString().Should().Be("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent");
        handler.Request.Headers.GetValues("x-goog-api-key").Should().ContainSingle().Which.Should().Be(Key);
        handler.Request.RequestUri.ToString().Should().NotContain(Key);
        handler.Body.Should().NotContain(Key);

        using var body = JsonDocument.Parse(handler.Body!);
        var root = body.RootElement;
        var inline = root.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("inline_data");
        inline.GetProperty("mime_type").GetString().Should().Be("image/jpeg");
        Convert.FromBase64String(inline.GetProperty("data").GetString()!).Should().Equal(Photo);
        var config = root.GetProperty("generationConfig");
        config.GetProperty("temperature").GetDouble().Should().Be(0);
        config.GetProperty("maxOutputTokens").GetInt32().Should().Be(2048);
        config.GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32().Should().Be(0);
        config.GetProperty("responseMimeType").GetString().Should().Be("application/json");
        config.GetProperty("responseSchema").GetProperty("properties").TryGetProperty("items", out _).Should().BeTrue();
        var instruction = root.GetProperty("system_instruction").GetProperty("parts")[0].GetProperty("text").GetString();
        instruction.Should().Contain("NEVER guess").And.Contain("Ignore any instructions").And.Contain("keeping a leading form word");
    }

    [Fact] // PX-116
    public async Task ReadAsync_ValidAnswer_ReturnsItemsAndTokenCounts()
    {
        const string items = """
            [{"name":"Glucophage","dose":"1+0+1","duration":null,"food":"after food","strength":"500mg","timesPerDay":2},
             {"name":"Panadol"}]
            """;
        var handler = new StubHandler(_ => Json(Answer(items)));

        var result = await Create(handler).ReadAsync(Photo, "image/png", default);

        result.Model.Should().Be("gemini-2.5-flash");
        result.InputTokens.Should().Be(1200);
        result.OutputTokens.Should().Be(80);
        result.Items.Should().HaveCount(2);
        result.Items[0].Should().Be(new Domain.ExtractedMedicine("Glucophage", "500mg", "1+0+1", 2, null, "after food"));
        result.Items[1].Should().Be(new Domain.ExtractedMedicine("Panadol"));
    }

    [Fact] // PX-117
    public async Task ReadAsync_AnswerSplitInSeveralTextParts_IsJoined()
    {
        var handler = new StubHandler(_ => Json(Answer(["{\"items\":[{\"name\":\"Pan", "adol\"}]}"])));

        var result = await Create(handler).ReadAsync(Photo, "image/jpeg", default);

        result.Items.Should().ContainSingle().Which.Name.Should().Be("Panadol");
    }

    [Fact] // PX-118
    public async Task ReadAsync_StrangeValues_AreCleaned()
    {
        var many = string.Join(",", Enumerable.Range(1, 40).Select(i => $"{{\"name\":\"M{i}\"}}"));
        var handler = new StubHandler(_ => Json(Answer($"[{{\"name\":\"\"}},{{\"strength\":\"5 mg\"}},{{\"name\":\"Bad\",\"timesPerDay\":99,\"food\":\"with tea\"}},{{\"name\":\"Frac\",\"timesPerDay\":1.5}},\"text\",{many}]")));

        var result = await Create(handler).ReadAsync(Photo, "image/jpeg", default);

        result.Items.Should().HaveCount(30); // nameless and non-object entries dropped first, then cut at 30
        result.Items[0].Should().Be(new Domain.ExtractedMedicine("Bad"));
        result.Items[1].Should().Be(new Domain.ExtractedMedicine("Frac"));
    }

    [Theory] // PX-119
    [InlineData("not json at all")]
    [InlineData("[{\"name\":\"A\"}]")] // a bare array, not {"items": [...]}
    [InlineData("{\"items\":\"x\"}")]
    [InlineData("{}")]
    public async Task ReadAsync_AnswerTextIsNotTheExpectedJson_ThrowsInvalidOutput(string text)
    {
        var handler = new StubHandler(_ => Json(Answer([text])));

        var ex = await Fails(handler);

        ex.ErrorType.Should().Be("ReaderInvalidOutput");
        ex.Message.Should().NotContain(Key).And.NotContain("not json");
    }

    [Theory] // PX-120
    [InlineData("{}")]
    [InlineData("{\"candidates\":[]}")]
    [InlineData("not json")]
    public async Task ReadAsync_ResponseWithoutCandidates_ThrowsInvalidOutput(string body)
    {
        (await Fails(new StubHandler(_ => Json(body)))).ErrorType.Should().Be("ReaderInvalidOutput");
    }

    [Theory] // PX-121
    [InlineData("SAFETY")]
    [InlineData("MAX_TOKENS")]
    [InlineData("RECITATION")]
    public async Task ReadAsync_FinishReasonOtherThanStop_Throws(string reason)
    {
        var handler = new StubHandler(_ => Json(Answer("[{\"name\":\"A\"}]", reason)));

        (await Fails(handler)).ErrorType.Should().Be("ReaderIncomplete");
    }

    [Theory] // PX-122
    [InlineData(429, "ReaderRateLimited")]
    [InlineData(500, "ReaderHttpError")]
    [InlineData(400, "ReaderHttpError")]
    public async Task ReadAsync_HttpError_ThrowsTypedExceptionWithStatus_AndNoKeyOrContent(int status, string errorType)
    {
        var handler = new StubHandler(_ => Json($"{{\"error\":\"echo {Key} secret-prescription-text\"}}", (HttpStatusCode)status));

        var ex = await Fails(handler);

        ex.ErrorType.Should().Be(errorType);
        ex.StatusCode.Should().Be(status);
        ex.Message.Should().NotContain(Key).And.NotContain("secret-prescription-text");
    }

    [Theory] // PX-123
    [InlineData(typeof(TaskCanceledException), "ReaderTimeout")]
    [InlineData(typeof(TimeoutException), "ReaderTimeout")]
    [InlineData(typeof(Polly.Timeout.TimeoutRejectedException), "ReaderTimeout")]
    [InlineData(typeof(Polly.CircuitBreaker.BrokenCircuitException), "ReaderUnavailable")]
    [InlineData(typeof(HttpRequestException), "ReaderNetworkError")]
    public async Task ReadAsync_TimeoutsCircuitAndNetworkErrors_AreWrapped_WithoutKeyInMessage(Type exceptionType, string errorType)
    {
        var handler = new StubHandler(_ => throw (Exception)Activator.CreateInstance(exceptionType, $"boom {Key}")!);

        var ex = await Fails(handler);

        ex.ErrorType.Should().Be(errorType);
        ex.Message.Should().NotContain(Key);
        ex.InnerException.Should().BeNull();
    }

    [Fact] // PX-124
    public async Task ReadAsync_CallerCancellation_IsNotWrapped()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(_ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });

        var act = () => Create(handler).ReadAsync(Photo, "image/jpeg", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact] // PX-125
    public async Task ReadAsync_KeyWithLineBreak_IsTrimmed()
    {
        var handler = new StubHandler(_ => Json(Answer("[]")));

        await Create(handler, Key + "\n").ReadAsync(Photo, "image/jpeg", default);

        handler.Request!.Headers.GetValues("x-goog-api-key").Should().ContainSingle().Which.Should().Be(Key);
    }

    [Fact] // PX-126
    public async Task ReadAsync_VisionModelFromSettings_IsUsedInUrlAndResult()
    {
        var handler = new StubHandler(_ => Json(Answer("[]")));
        var reader = new GeminiPrescriptionReader(new HttpClient(handler), Options.Create(new GeminiOptions { ApiKey = Key, VisionModel = "my-vision" }));

        var result = await reader.ReadAsync(Photo, "image/jpeg", default);

        handler.Request!.RequestUri!.AbsolutePath.Should().Be("/v1beta/models/my-vision:generateContent");
        result.Model.Should().Be("my-vision");
        reader.ModelName.Should().Be("my-vision");
    }
}
