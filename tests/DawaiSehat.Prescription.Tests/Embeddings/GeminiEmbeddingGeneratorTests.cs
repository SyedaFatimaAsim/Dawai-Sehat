using System.Net;
using System.Text;
using System.Text.Json;
using DawaiSehat.Prescription.Features.Embeddings;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Prescription.Tests.Embeddings;

// The real Gemini is never called: a fake HttpMessageHandler plays the server.
public class GeminiEmbeddingGeneratorTests
{
    private const string FakeKey = "fake-key-for-tests-123";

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

    private static GeminiEmbeddingGenerator Create(StubHandler handler) =>
        new(new HttpClient(handler), Options.Create(new GeminiOptions { ApiKey = FakeKey }), NullLogger<GeminiEmbeddingGenerator>.Instance);

    private static HttpResponseMessage Ok(int count, int dims = 768)
    {
        var vectors = Enumerable.Range(0, count).Select(_ => new { values = Enumerable.Repeat(0.5f, dims) });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { embeddings = vectors }), Encoding.UTF8, "application/json"),
        };
    }

    [Fact] // PX-63
    public async Task GenerateAsync_SendsKeyInHeaderOnly_AndAsks768Dimensions()
    {
        var handler = new StubHandler(_ => Ok(2));

        await Create(handler).GenerateAsync(["panadol", "brufen"]);

        handler.Request!.RequestUri!.ToString().Should().Be("https://generativelanguage.googleapis.com/v1beta/models/gemini-embedding-001:batchEmbedContents");
        handler.Request.RequestUri.ToString().Should().NotContain(FakeKey);
        handler.Request.Headers.GetValues("x-goog-api-key").Should().ContainSingle().Which.Should().Be(FakeKey);
        using var body = JsonDocument.Parse(handler.Body!);
        var requests = body.RootElement.GetProperty("requests");
        requests.GetArrayLength().Should().Be(2);
        requests[0].GetProperty("outputDimensionality").GetInt32().Should().Be(768);
        requests[0].GetProperty("model").GetString().Should().Be("models/gemini-embedding-001");
        requests[1].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString().Should().Be("brufen");
    }

    [Fact] // PX-64
    public async Task GenerateAsync_ValidAnswer_ReturnsOne768VectorPerText()
    {
        var result = await Create(new StubHandler(_ => Ok(2))).GenerateAsync(["a", "b"]);

        result.Should().HaveCount(2);
        result[0].Vector.Length.Should().Be(768);
    }

    [Fact] // PX-65
    public async Task GenerateAsync_ErrorStatus_ThrowsTypedExceptionWithoutTheKey()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent($"{{\"error\":\"bad key {FakeKey}\"}}"), // even if the server echoes the key
        });

        var act = () => Create(handler).GenerateAsync(["a"]);

        var ex = (await act.Should().ThrowAsync<GeminiEmbeddingException>()).Which;
        ex.Message.Should().Contain("403").And.NotContain(FakeKey);
    }

    [Fact] // PX-66
    public async Task GenerateAsync_WrongNumberOfDimensions_Throws()
    {
        var act = () => Create(new StubHandler(_ => Ok(1, dims: 10))).GenerateAsync(["a"]);

        await act.Should().ThrowAsync<GeminiEmbeddingException>();
    }

    [Fact] // PX-67
    public async Task GenerateAsync_MoreThan100Texts_IsSentInSeveralRequests()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            return Ok(calls == 1 ? 100 : 20);
        });

        var result = await Create(handler).GenerateAsync(Enumerable.Range(0, 120).Select(i => $"text {i}"));

        result.Should().HaveCount(120);
        calls.Should().Be(2);
    }
}
