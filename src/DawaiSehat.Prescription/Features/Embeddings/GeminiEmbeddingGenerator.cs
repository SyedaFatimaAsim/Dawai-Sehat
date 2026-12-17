using System.Net.Http.Json;
using System.Text.Json.Serialization;
using DawaiSehat.Prescription.Domain;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Prescription.Features.Embeddings;

/// <summary>
/// The Gemini call failed. The message has the HTTP status or the error type only: never the key, never the texts.
/// The inner exception is kept only for error types that cannot contain the key.
/// </summary>
public sealed class GeminiEmbeddingException(string message, int? statusCode = null, Exception? inner = null) : Exception(message, inner)
{
    public int? StatusCode { get; } = statusCode;
}

/// <summary>
/// Embeddings from the Gemini REST API (batchEmbedContents), 768 numbers per text.
/// The API key goes in the header x-goog-api-key, never in the URL, so it cannot end up in a log line of the URL.
/// </summary>
public sealed class GeminiEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = EmbeddingDefaults.Dimensions;
    private const int MaxBatch = 100; // Gemini accepts at most 100 texts in one batch request

    private readonly HttpClient _http;
    private readonly GeminiOptions _options;
    private readonly string _apiKey;
    private readonly ILogger<GeminiEmbeddingGenerator> _logger;
    private readonly EmbeddingGeneratorMetadata _metadata;

    public GeminiEmbeddingGenerator(HttpClient http, IOptions<GeminiOptions> options, ILogger<GeminiEmbeddingGenerator> logger)
    {
        _http = http;
        _options = options.Value;
        _apiKey = (_options.ApiKey ?? "").Trim(); // a pasted key often ends with a line break
        _logger = logger;
        _metadata = new EmbeddingGeneratorMetadata("gemini", new Uri(_options.BaseUrl), _options.EmbeddingModel, Dimensions);
        _http.BaseAddress ??= new Uri(_options.BaseUrl);
        // The resilience handler (see EmbeddingSetup) has the real limits; this one only stops a call that hangs for good.
        _http.Timeout = TimeSpan.FromSeconds(EmbeddingSetup.TotalTimeoutSeconds + 30);
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var taskType = options?.AdditionalProperties?.TryGetValue(EmbeddingDefaults.TaskTypeKey, out var value) == true ? value as string : null;
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var chunk in values.Chunk(MaxBatch))
        {
            foreach (var vector in await EmbedBatchAsync(chunk, taskType, cancellationToken)) result.Add(new Embedding<float>(vector));
        }
        return result;
    }

    private async Task<float[][]> EmbedBatchAsync(string[] texts, string? taskType, CancellationToken ct)
    {
        try
        {
            var model = $"models/{_options.EmbeddingModel}";
            var body = new BatchRequest(texts.Select(t => new EmbedRequest(model, new Content([new Part(t)]), Dimensions, taskType)).ToList());
            using var request = new HttpRequestMessage(HttpMethod.Post, $"v1beta/{model}:batchEmbedContents") { Content = JsonContent.Create(body) };
            // Inside the try on purpose: an invalid key format must not escape with the key in the exception message.
            request.Headers.TryAddWithoutValidation("x-goog-api-key", _apiKey);

            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new GeminiEmbeddingException($"Gemini embedding request failed with status {(int)response.StatusCode}.", (int)response.StatusCode);
            }

            var parsed = await response.Content.ReadFromJsonAsync<BatchResponse>(ct);
            var vectors = parsed?.Embeddings?.Select(e => e.Values ?? []).ToArray() ?? [];
            if (vectors.Length != texts.Length || vectors.Any(v => v.Length != Dimensions))
            {
                throw new GeminiEmbeddingException($"Gemini returned an unexpected answer (expected {texts.Length} vectors of {Dimensions} numbers).");
            }
            return vectors;
        }
        catch (GeminiEmbeddingException ex)
        {
            _logger.LogError("Gemini embedding call failed: {ErrorType}, status {StatusCode}", ex.GetType().Name, ex.StatusCode);
            throw;
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // Timeouts (Polly TimeoutRejectedException, TaskCanceled by timeout), open circuit, network errors, bad key format...
            // The log has the type only. The inner exception is attached only for types known to be free of the key.
            _logger.LogError("Gemini embedding call failed: {ErrorType}", ex.GetType().Name);
            throw new GeminiEmbeddingException($"Gemini embedding call failed ({ex.GetType().Name}).", null, KeepsNoSecret(ex) ? ex : null);
        }
    }

    private static bool KeepsNoSecret(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or TimeoutException or System.Text.Json.JsonException
            or Polly.Timeout.TimeoutRejectedException or Polly.CircuitBreaker.BrokenCircuitException;

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is not null) return null;
        if (serviceType == typeof(EmbeddingGeneratorMetadata)) return _metadata;
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose() { }

    private sealed record BatchRequest([property: JsonPropertyName("requests")] List<EmbedRequest> Requests);
    private sealed record EmbedRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("content")] Content Content,
        [property: JsonPropertyName("outputDimensionality")] int OutputDimensionality,
        [property: JsonPropertyName("taskType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TaskType);
    private sealed record Content([property: JsonPropertyName("parts")] List<Part> Parts);
    private sealed record Part([property: JsonPropertyName("text")] string Text);
    private sealed record BatchResponse([property: JsonPropertyName("embeddings")] List<EmbeddingValues>? Embeddings);
    private sealed record EmbeddingValues([property: JsonPropertyName("values")] float[]? Values);
}
