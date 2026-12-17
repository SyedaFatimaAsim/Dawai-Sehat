using DawaiSehat.Prescription.Domain;
using Microsoft.Extensions.AI;

namespace DawaiSehat.Prescription.Features.Embeddings;

/// <summary>
/// Embeddings without any AI service, for tests and for working without a Gemini key (Embeddings:UseFake=true).
/// Idea: count the 3-letter pieces (trigrams) of the text in 768 buckets, then scale the vector to length 1.
/// Texts with similar spelling share many trigrams, so their vectors are close. Same text always gives the same vector.
/// This is NOT a language model: it knows spelling, not meaning.
/// </summary>
public sealed class FakeEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = EmbeddingDefaults.Dimensions;
    /// <summary>Stored in medicine_catalog.embedding_model, so a later switch to Gemini re-embeds the rows.</summary>
    public const string ModelId = "fake-trigram-768";

    private static readonly EmbeddingGeneratorMetadata Metadata = new("fake", null, ModelId, Dimensions);

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values) result.Add(new Embedding<float>(Embed(value)));
        return Task.FromResult(result);
    }

    public static float[] Embed(string text)
    {
        var padded = " " + text.ToLowerInvariant().Trim() + " ";
        var vector = new float[Dimensions];
        for (var i = 0; i + 3 <= padded.Length; i++)
        {
            vector[Bucket(padded.AsSpan(i, 3))] += 1f;
        }

        var length = MathF.Sqrt(vector.Sum(x => x * x));
        if (length == 0f)
        {
            vector[0] = 1f; // text shorter than 3 characters: still a valid vector of length 1
            return vector;
        }
        for (var i = 0; i < vector.Length; i++) vector[i] /= length;
        return vector;
    }

    // FNV-1a hash. string.GetHashCode is different on every run, which would break "same text, same vector".
    private static int Bucket(ReadOnlySpan<char> trigram)
    {
        var hash = 2166136261u;
        foreach (var c in trigram) hash = (hash ^ c) * 16777619u;
        return (int)(hash % Dimensions);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is not null) return null;
        if (serviceType == typeof(EmbeddingGeneratorMetadata)) return Metadata;
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose() { }
}
