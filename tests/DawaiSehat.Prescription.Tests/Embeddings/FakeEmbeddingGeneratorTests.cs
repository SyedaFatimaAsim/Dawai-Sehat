using DawaiSehat.Prescription.Features.Embeddings;
using FluentAssertions;

namespace DawaiSehat.Prescription.Tests.Embeddings;

public class FakeEmbeddingGeneratorTests
{
    private static async Task<float[]> Embed(string text)
    {
        var result = await new FakeEmbeddingGenerator().GenerateAsync([text]);
        return result[0].Vector.ToArray();
    }

    private static double Cosine(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum(); // both have length 1

    [Fact] // PX-59
    public async Task Embed_SameTextTwice_GivesTheSameVector()
    {
        (await Embed("Paracetamol 500 mg")).Should().Equal(await Embed("paracetamol 500 mg"));
    }

    [Theory] // PX-60
    [InlineData("paracetamol")]
    [InlineData("a")]
    [InlineData("")]
    public async Task Embed_AnyText_Gives768NumbersOfLengthOne(string text)
    {
        var vector = await Embed(text);

        vector.Should().HaveCount(768);
        Math.Sqrt(vector.Sum(x => (double)x * x)).Should().BeApproximately(1.0, 1e-5);
    }

    [Fact] // PX-61
    public async Task Embed_SimilarSpelling_IsCloserThanAnUnrelatedWord()
    {
        var paracetamol = await Embed("paracetamol");

        Cosine(paracetamol, await Embed("paracetmol")).Should().BeGreaterThan(Cosine(paracetamol, await Embed("metformin")));
    }

    [Fact] // PX-62
    public async Task GenerateAsync_SeveralTexts_GivesOneVectorEach()
    {
        var result = await new FakeEmbeddingGenerator().GenerateAsync(["a b c", "d e f", "g h i"]);

        result.Should().HaveCount(3);
    }
}
