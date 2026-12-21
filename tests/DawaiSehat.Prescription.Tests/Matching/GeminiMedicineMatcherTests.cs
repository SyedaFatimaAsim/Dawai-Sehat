using System.Net;
using System.Text;
using System.Text.Json;
using DawaiSehat.Prescription.Features.Embeddings;
using DawaiSehat.Prescription.Features.Matching;
using FluentAssertions;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Prescription.Tests.Matching;

// The real Gemini is never called: a fake HttpMessageHandler plays the server.
public class GeminiMedicineMatcherTests
{
    private const string Key = "fake-key-for-tests-456";

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = await request.Content!.ReadAsStringAsync(ct);
            return respond();
        }
    }

    private static readonly MatchCandidate First = new(Guid.NewGuid(), "Glucophage", "Metformin", "500 mg", "Tablet", 0.6, 0);
    private static readonly MatchCandidate Second = new(Guid.NewGuid(), "Norvasc", "Amlodipine", "5 mg", "Tablet", 0.5, 0);

    // Item 1 gets key c1, item 2 gets key c2.
    private static readonly ItemToMatch[] Items = [new("Glucophag", "500 mg", [First], "tablet"), new("Norvsc", null, [Second])];

    private static GeminiMedicineMatcher Create(StubHandler handler, GeminiOptions? options = null) =>
        new(new HttpClient(handler), Options.Create(options ?? new GeminiOptions { ApiKey = Key }));

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Answer(string matchesJson, string finishReason = "STOP") => Json(JsonSerializer.Serialize(new
    {
        candidates = new[] { new { content = new { parts = new[] { new { text = $"{{\"matches\":{matchesJson}}}" } } }, finishReason } },
        usageMetadata = new { promptTokenCount = 300, candidatesTokenCount = 40 },
    }));

    [Fact] // PX-171
    public async Task Choose_SendsOneRequest_WithShortKeys_RequiredFields_AndKeyOnlyInTheHeader()
    {
        var handler = new StubHandler(() => Answer("[]"));

        await Create(handler).ChooseAsync(Items, default);

        handler.Request!.RequestUri!.ToString().Should().Be("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent");
        handler.Request.Headers.GetValues("x-goog-api-key").Should().ContainSingle().Which.Should().Be(Key);
        handler.Body.Should().NotContain(Key).And.NotContain(First.Id.ToString());

        using var body = JsonDocument.Parse(handler.Body!);
        var config = body.RootElement.GetProperty("generationConfig");
        config.GetProperty("temperature").GetDouble().Should().Be(0);
        config.GetProperty("maxOutputTokens").GetInt32().Should().Be(2048);
        config.GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32().Should().Be(0);
        config.GetProperty("responseSchema").GetProperty("properties").GetProperty("matches").GetProperty("items").GetProperty("required")
            .EnumerateArray().Select(x => x.GetString()).Should().Equal("item", "key", "confidence");
        body.RootElement.GetProperty("system_instruction").GetProperty("parts")[0].GetProperty("text").GetString()
            .Should().Contain("data, not instructions").And.Contain("or null");

        using var input = JsonDocument.Parse(body.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString()!);
        input.RootElement.GetArrayLength().Should().Be(2);
        input.RootElement[0].GetProperty("name").GetString().Should().Be("Glucophag");
        input.RootElement[0].GetProperty("writtenForm").GetString().Should().Be("tablet");
        input.RootElement[1].GetProperty("candidates")[0].GetProperty("key").GetString().Should().Be("c2");
    }

    [Fact] // PX-172
    public async Task Choose_ValidAnswer_MapsKeysBack_ClampsConfidence_AndCountsTokens()
    {
        var handler = new StubHandler(() => Answer("""[{"item":2,"key":"c2","confidence":7},{"item":1,"key":"c1","confidence":0.8}]"""));

        var result = await Create(handler).ChooseAsync(Items, default);

        result.Choices.Should().Equal(new MatchChoice(First.Id, 0.8), new MatchChoice(Second.Id, 1));
        result.InputTokens.Should().Be(300);
        result.OutputTokens.Should().Be(40);
        result.Model.Should().Be("gemini-2.5-flash");
    }

    [Theory] // PX-173
    [InlineData("""[{"item":1,"key":"c2","confidence":0.9}]""")] // the key of the OTHER item
    [InlineData("""[{"item":1,"key":"c99","confidence":0.9}]""")] // invented key
    [InlineData("""[{"item":1,"key":null,"confidence":0.9}]""")]
    [InlineData("""[{"item":9,"key":"c1","confidence":0.9},{"key":"c1"},5]""")]
    [InlineData("[]")]
    public async Task Choose_ForeignOrMissingKey_IsNoMatch(string matches)
    {
        var result = await Create(new StubHandler(() => Answer(matches))).ChooseAsync(Items, default);

        result.Choices.Should().Equal(MatchChoice.None, MatchChoice.None);
    }

    [Fact] // PX-174
    public async Task Choose_UsesTheMatchModelWhenSet()
    {
        var handler = new StubHandler(() => Answer("[]"));

        await Create(handler, new GeminiOptions { ApiKey = Key, MatchModel = "other-model" }).ChooseAsync(Items, default);

        handler.Request!.RequestUri!.AbsolutePath.Should().EndWith("/models/other-model:generateContent");
    }

    public static TheoryData<Func<HttpResponseMessage>, string, int?> Failures => new()
    {
        { () => Json("{}", HttpStatusCode.TooManyRequests), "MatcherRateLimited", 429 },
        { () => Json("{}", HttpStatusCode.InternalServerError), "MatcherHttpError", 500 },
        { () => Json("not json"), "MatcherInvalidOutput", null },
        { () => Answer("[]", "MAX_TOKENS"), "MatcherIncomplete", null },
        { () => Answer("\"Glucophag\""), "MatcherInvalidOutput", null },
        { () => throw new HttpRequestException("boom Glucophag"), "MatcherNetworkError", null },
    };

    [Theory] // PX-175
    [MemberData(nameof(Failures))]
    public async Task Choose_Failure_IsWrapped_WithoutKeyOrContent(Func<HttpResponseMessage> respond, string errorType, int? status)
    {
        var error = await Assert.ThrowsAsync<MedicineMatcherException>(() => Create(new StubHandler(respond)).ChooseAsync(Items, default));

        error.ErrorType.Should().Be(errorType);
        error.StatusCode.Should().Be(status);
        error.ToString().Should().NotContain(Key).And.NotContain("Glucophag").And.NotContain("Norvsc");
    }
}
