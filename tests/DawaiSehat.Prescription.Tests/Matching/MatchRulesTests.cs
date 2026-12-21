using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Matching;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DawaiSehat.Prescription.Tests.Matching;

// Pure rules: no database, no HTTP.
public class MatchRulesTests
{
    [Theory] // PX-164
    [InlineData("500mg", "500 mg")]
    [InlineData("500 MG", "500 mg")]
    [InlineData("500", "500 mg")]
    [InlineData("1g", "1000 mg")]
    [InlineData("1,000 mg", "1000 mg")]
    [InlineData("0.05 mg", "50 mcg")]
    [InlineData("50µg", "50 mcg")]
    [InlineData("50/500mg", "50 mg/500 mg")]
    [InlineData("120mg/5ml", "120 mg/5 ml")]
    [InlineData("100 units/ml", "100 IU/ml")]
    [InlineData(null, "500 mg")]
    [InlineData("  ", "500 mg")]
    public void Strength_WrittenDifferently_IsTheSame(string? read, string catalog) =>
        StrengthText.Differs(read, catalog).Should().BeFalse();

    [Theory] // PX-165
    [InlineData("850 mg", "500 mg")]
    [InlineData("500 mcg", "500 mg")]
    [InlineData("50 mg", "50 mg/500 mg")]
    [InlineData("50/850 mg", "50 mg/500 mg")]
    [InlineData("250mg/5ml", "120 mg/5 ml")]
    [InlineData("1", "1 g")]
    [InlineData("two spoons", "500 mg")]
    public void Strength_DifferentOrNotUnderstood_CountsAsDifferent(string read, string catalog) =>
        StrengthText.Differs(read, catalog).Should().BeTrue();

    [Theory] // PX-166
    [InlineData("500 mg", 0.9, 0.9, false)]
    [InlineData("850 mg", 0.9, 0.5, true)]
    [InlineData("850 mg", 0.3, 0.3, true)]
    [InlineData("500 mg", 1.7, 1.0, false)]
    [InlineData("500 mg", -1.0, 0.0, false)]
    [InlineData("500 mg", double.NaN, 0.0, false)]
    public void Safety_CapsAndClampsTheConfidence(string read, double confidence, double expected, bool mismatch) =>
        MatchSafety.Apply(new ReadMedicine("glucophage", read, null), Chosen(), confidence).Should().Be(new SafeMatch(expected, mismatch));

    [Theory] // PX-167
    [InlineData("Tab. Glucophage", "500mg", "glucophage", "glucophage 500mg", "tablet")]
    [InlineData("Tab.Glucophage", null, "glucophage", "glucophage", "tablet")]
    [InlineData("Syp Calpol", null, "calpol", "calpol", "syrup")]
    [InlineData("Timolol drops", null, "timolol", "timolol", "drops")]
    [InlineData("Cap", null, "cap", "cap", "capsule")]
    [InlineData("Panadol", null, "panadol", "panadol", null)]
    public void Query_KeepsTheFormWordApart(string name, string? strength, string expectedName, string expectedText, string? form) =>
        MatchQuery.From(name, strength).Should().Be(new MatchQuery(expectedName, expectedText, form));

    private static ChosenMedicine Chosen(string strength = "500 mg", string form = "Tablet", double nameScore = 0.9, params string[] strengths) =>
        new("Glucophage", strength, form, nameScore, strengths);

    [Theory] // PX-186
    [InlineData("0,125 mg", "0.125 mg", false)]
    [InlineData("0,125 mg", "125 mg", true)]
    [InlineData("1,5 g", "1500 mg", false)]
    [InlineData("50,000 IU", "50000 IU", false)]
    [InlineData("99999999999999999999999999999 g", "500 mg", true)]
    [InlineData("999999999 g", "500 mg", true)]
    [InlineData("50", "50 mcg", true)]
    public void Strength_CommasAndVeryLongNumbers(string read, string catalog, bool differs) =>
        StrengthText.Differs(read, catalog).Should().Be(differs);

    [Theory] // PX-187
    [InlineData("glucophage 850", "Glucophage", "850")]
    [InlineData("loprin 75mg", "Loprin", "75mg")]
    [InlineData("glucophage 850 mg", "Glucophage", "850mg")]
    [InlineData("mixtard 30", "Mixtard 30", null)]
    [InlineData("vitamin d3", "Vitamin D3", null)]
    [InlineData("panadol", "Panadol", null)]
    public void Strength_InsideTheName_IsFound(string name, string brand, string? expected) =>
        StrengthText.FindInName(name, brand).Should().Be(expected);

    [Fact] // PX-188
    public void Safety_NoStrengthRead_AndSeveralStrengths_IsNeverConfident()
    {
        var read = new ReadMedicine("glucophage", null, null);

        var several = MatchSafety.Apply(read, Chosen(strengths: ["500mg", "850mg"]), 1);
        several.Should().Be(new SafeMatch(0.5, false, StrengthUnverified: true));
        MatchSafety.IsLowConfidence(several, 0.2).Should().BeTrue(); // flagged stays low whatever the threshold

        MatchSafety.Apply(read, Chosen(strengths: ["500mg"]), 1).Should().Be(new SafeMatch(1, false));
        MatchSafety.Apply(read with { Name = "glucophage 850" }, Chosen(strengths: ["500mg", "850mg"]), 1)
            .Should().Be(new SafeMatch(0.5, true));
    }

    [Theory] // PX-189
    [InlineData("syrup", "Tablet", true)]
    [InlineData("tablet", "Extended-release tablet", false)]
    [InlineData("drops", "Drops", false)]
    [InlineData("injection", "Capsule", true)]
    [InlineData(null, "Tablet", false)]
    public void Safety_WrittenFormAgainstCatalogForm(string? written, string catalogForm, bool conflict)
    {
        var safe = MatchSafety.Apply(new ReadMedicine("x", "500 mg", written), Chosen(form: catalogForm), 0.9);

        safe.Should().Be(new SafeMatch(conflict ? 0.5 : 0.9, false, FormMismatch: conflict));
    }

    [Theory] // PX-190
    [InlineData(0.29, 0.5)]
    [InlineData(0.3, 0.95)]
    public void Safety_LowNameSimilarity_CapsTheConfidence(double nameScore, double expected) =>
        MatchSafety.Apply(new ReadMedicine("x", "500 mg", null), Chosen(nameScore: nameScore), 0.95).Confidence.Should().Be(expected);

    [Fact] // PX-191
    public async Task ScoreMatcher_PrefersTheWrittenForm()
    {
        var tablet = new MatchCandidate(Guid.NewGuid(), "Calpol", "Paracetamol", "120 mg", "Tablet", 1, 0);
        var syrup = new MatchCandidate(Guid.NewGuid(), "Calpol", "Paracetamol", "120 mg", "Syrup", 1, 0);

        var result = await new ScoreMatcher().ChooseAsync([new ItemToMatch("calpol", null, [tablet, syrup], "syrup")], default);

        result.Choices.Single().CandidateId.Should().Be(syrup.Id);
    }

    [Theory] // PX-192
    [InlineData("1.5")]
    [InlineData("-0.1")]
    [InlineData("NaN")]
    [InlineData("0,7")]
    [InlineData("high")]
    public void Setup_BadThreshold_FailsAtStartWithAClearError(string threshold)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Prescriptions:LowConfidenceThreshold"] = threshold })
            .Build();

        var act = () => new ServiceCollection().AddMedicineMatching(configuration);

        act.Should().Throw<InvalidOperationException>().WithMessage("*LowConfidenceThreshold*from 0 to 1*");
    }

    private static MatchCandidate Candidate(string brand, string strength, double brandScore, double genericScore = 0) =>
        new(Guid.NewGuid(), brand, "Metformin", strength, "Tablet", brandScore, genericScore);

    private static async Task<MatchChoice> Choose(string? strength, params MatchCandidate[] candidates) =>
        (await new ScoreMatcher().ChooseAsync([new ItemToMatch("x", strength, candidates)], default)).Choices.Single();

    [Fact] // PX-168
    public async Task ScoreMatcher_TakesTheBestName_ThenTheSameStrength_ThenTheCloserBrand()
    {
        var far = Candidate("A", "500 mg", 0.4);
        var best = Candidate("B", "850 mg", 0.9);
        (await Choose("500 mg", far, best)).Should().Be(new MatchChoice(best.Id, 0.9));

        var brand850 = Candidate("Metformin", "850 mg", 1, 1);
        var other500 = Candidate("Glucophage", "500 mg", 0, 1);
        var brand500 = Candidate("Metformin", "500 mg", 1, 1);
        (await Choose("500mg", brand850, other500, brand500)).CandidateId.Should().Be(brand500.Id);
    }

    [Fact] // PX-169
    public async Task ScoreMatcher_NoCandidateOrOnlyWeakOnes_GivesNoMatch()
    {
        (await Choose("500 mg")).Should().Be(MatchChoice.None);
        (await Choose("500 mg", Candidate("A", "500 mg", 0.1))).Should().Be(MatchChoice.None);
    }

    [Theory] // PX-170
    [InlineData("some-key", null, "GeminiMedicineMatcher")]
    [InlineData("some-key", "true", "ScoreMatcher")]
    [InlineData("", null, "ScoreMatcher")]
    public void Setup_UsesGeminiOnlyWithAKeyAndARealReader(string key, string? fakeReader, string expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Gemini:ApiKey"] = key, ["PrescriptionReader:UseFake"] = fakeReader })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMedicineMatching(configuration);

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IMedicineMatcher>().GetType().Name.Should().Be(expected);
    }
}
