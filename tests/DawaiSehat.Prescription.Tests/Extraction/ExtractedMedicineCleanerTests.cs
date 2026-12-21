using DawaiSehat.Prescription.Domain;
using FluentAssertions;

namespace DawaiSehat.Prescription.Tests.Extraction;

public class ExtractedMedicineCleanerTests
{
    [Fact] // PX-110
    public void Clean_MoreThan30Items_KeepsTheFirst30()
    {
        var items = Enumerable.Range(1, 100).Select(i => new ExtractedMedicine("Med" + i));

        var result = ExtractedMedicineCleaner.Clean(items);

        result.Should().HaveCount(30);
        result[0].Name.Should().Be("Med1");
    }

    [Fact] // PX-111
    public void Clean_DropsItemsWithoutAUsableName()
    {
        var result = ExtractedMedicineCleaner.Clean([new("  "), new(""), new("\u0001\u0002"), new(new string('x', 101)), null, new("Panadol")]);

        result.Should().ContainSingle().Which.Name.Should().Be("Panadol");
    }

    [Fact] // PX-112
    public void Clean_TrimsAndRemovesControlCharacters_AndNullsLongOrEmptyFields()
    {
        var result = ExtractedMedicineCleaner.Clean([new("  Met\u0000for\nmin\t ", Strength: " 500 mg\r", Dose: new string('d', 101), Duration: "   ")]);

        var item = result.Single();
        item.Name.Should().Be("Met for min"); // control characters became spaces, not nothing
        item.Strength.Should().Be("500 mg");
        item.Dose.Should().BeNull();
        item.Duration.Should().BeNull();
    }

    [Fact] // PX-154
    public void Clean_RemovesFormatCharacters_LikeRightToLeftOverrideAndZeroWidth()
    {
        var result = ExtractedMedicineCleaner.Clean([new("\u202EMet​for‍min﻿", Strength: "5\u202E00 mg")]);

        result.Single().Name.Should().Be("Metformin");
        result.Single().Strength.Should().Be("500 mg");
    }

    [Fact] // PX-155
    public void Clean_ControlCharactersBecomeSpaces_AndSpaceRunsAreCollapsed()
    {
        var result = ExtractedMedicineCleaner.Clean([new("Panadol\r\n\u0000  Extra", Dose: "1\t\ttablet")]);

        result.Single().Name.Should().Be("Panadol Extra");
        result.Single().Dose.Should().Be("1 tablet");
    }

    [Theory] // PX-113
    [InlineData(0, null)]
    [InlineData(1, 1)]
    [InlineData(12, 12)]
    [InlineData(13, null)]
    [InlineData(-3, null)]
    public void Clean_TimesPerDay_MustBeBetween1And12(int input, int? expected)
    {
        ExtractedMedicineCleaner.Clean([new("A", TimesPerDay: input)]).Single().TimesPerDay.Should().Be(expected);
    }

    [Theory] // PX-114
    [InlineData("before food", "before food")]
    [InlineData(" After Food ", "after food")]
    [InlineData("with meals", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Clean_Food_OnlyTheTwoAllowedValues(string? input, string? expected)
    {
        ExtractedMedicineCleaner.Clean([new("A", Food: input)]).Single().Food.Should().Be(expected);
    }
}
