using System.Globalization;
using DawaiSehat.Care.Features.Medications;
using FluentAssertions;

namespace DawaiSehat.Care.Tests.Medications;

// Test plan: CA-07, CA-08, CA-38 to CA-41. Fast tests, no Docker.
public class CreateMedicationRequestTests
{
    private static readonly DateOnly Today = new(2026, 12, 4);

    private static CreateMedicationRequest Valid(
        string? name = "Test Medicine",
        string? strength = "500mg",
        decimal? dose = 1,
        string? instructions = "after_food",
        DateOnly? start = null,
        DateOnly? end = null,
        string[]? times = null,
        int[]? days = null) =>
        new(name, strength, dose, instructions, start, end, times ?? ["08:00", "20:00"], days);

    [Fact] // CA-07
    public void Validate_ValidRequest_HasNoErrors()
    {
        Valid().Validate(Today).Should().BeEmpty();
    }

    [Fact] // CA-07
    public void Defaults_NoStartDateAndNoDays_AreTodayAndEveryDay()
    {
        var request = Valid();

        request.EffectiveStartDate(Today).Should().Be(Today);
        request.EffectiveDays().Should().Equal(1, 2, 3, 4, 5, 6, 7);
    }

    [Theory] // CA-08
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("21")]
    [InlineData("20.01")]
    [InlineData("0.001")] // more than 2 decimals: refused, not rounded
    [InlineData(null)]
    public void Validate_BadDose_HasDoseQuantityError(string? dose)
    {
        // Text, because an attribute cannot hold a decimal; parsed the same way on every machine.
        Valid(dose: dose is null ? null : decimal.Parse(dose, CultureInfo.InvariantCulture)).Validate(Today).Should().ContainKey("doseQuantity");
    }

    [Theory] // CA-08
    [InlineData("0.5")]
    [InlineData("1")]
    [InlineData("20")]
    public void Validate_GoodDose_IsAccepted(string dose)
    {
        Valid(dose: decimal.Parse(dose, CultureInfo.InvariantCulture)).Validate(Today).Should().BeEmpty();
    }

    [Theory] // CA-38
    [InlineData("with milk")]
    [InlineData("After_Food")]
    [InlineData("")]
    [InlineData(null)]
    public void Validate_InstructionsOutsideTheFixedSet_HasInstructionsError(string? instructions)
    {
        Valid(instructions: instructions).Validate(Today).Should().ContainKey("instructions");
    }

    [Theory] // CA-38
    [InlineData("before_food")]
    [InlineData("after_food")]
    [InlineData("any_time")]
    public void Validate_AllowedInstructions_AreAccepted(string instructions)
    {
        Valid(instructions: instructions).Validate(Today).Should().BeEmpty();
    }

    [Theory] // CA-39
    [InlineData("8:00")]
    [InlineData("25:00")]
    [InlineData("24:00")]
    [InlineData("08:60")]
    [InlineData("08:00:30")]
    [InlineData("0800")]
    [InlineData("08:00\n")]
    [InlineData("٠٨:٠٠")] // Arabic-Indic digits
    [InlineData("")]
    public void Validate_BadTime_HasTimesError(string time)
    {
        Valid(times: [time]).Validate(Today).Should().ContainKey("times");
    }

    [Fact] // CA-39
    public void Validate_MidnightAndLastMinute_AreAccepted()
    {
        Valid(times: ["00:00", "23:59"]).Validate(Today).Should().BeEmpty();
    }

    [Fact] // CA-39
    public void Validate_DuplicateTimes_HasTimesError()
    {
        Valid(times: ["08:00", "08:00"]).Validate(Today).Should().ContainKey("times");
    }

    [Fact] // CA-39
    public void Validate_ZeroOrTooManyTimes_HasTimesError()
    {
        Valid(times: []).Validate(Today).Should().ContainKey("times");
        Valid(times: Enumerable.Range(0, 11).Select(h => $"{h:00}:00").ToArray()).Validate(Today).Should().ContainKey("times");
        Valid(times: Enumerable.Range(0, 10).Select(h => $"{h:00}:00").ToArray()).Validate(Today).Should().BeEmpty();
    }

    [Theory] // CA-40
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(-1)]
    public void Validate_DayOutsideOneToSeven_HasDaysError(int day)
    {
        Valid(days: [1, day]).Validate(Today).Should().ContainKey("daysOfWeek");
    }

    [Fact] // CA-40
    public void Validate_DuplicateOrEmptyDays_HasDaysError()
    {
        Valid(days: [1, 1]).Validate(Today).Should().ContainKey("daysOfWeek");
        Valid(days: []).Validate(Today).Should().ContainKey("daysOfWeek");
    }

    [Fact] // CA-40
    public void Validate_WeekdaysOnly_IsAccepted()
    {
        var request = Valid(days: [1, 2, 3, 4, 5]);

        request.Validate(Today).Should().BeEmpty();
        request.EffectiveDays().Should().Equal(1, 2, 3, 4, 5);
    }

    [Fact] // CA-41
    public void Validate_EndDateBeforeStart_HasEndDateError()
    {
        Valid(start: Today, end: Today.AddDays(-1)).Validate(Today).Should().ContainKey("endDate");
        // With no start date the start is today, so an end before today is wrong too.
        Valid(end: Today.AddDays(-1)).Validate(Today).Should().ContainKey("endDate");
    }

    [Fact] // CA-41
    public void Validate_EndDateSameAsStart_IsAccepted()
    {
        Valid(start: Today, end: Today).Validate(Today).Should().BeEmpty();
    }

    [Theory] // CA-08
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("Test\nMedicine")]
    [InlineData("Test\tMedicine")]
    [InlineData("​")] // zero-width space: looks empty
    public void Validate_BadName_HasNameError(string? name)
    {
        Valid(name: name).Validate(Today).Should().ContainKey("name");
    }

    [Fact] // CA-08
    public void Validate_NameAtAndOverTheLimit()
    {
        Valid(name: new string('n', 100)).Validate(Today).Should().BeEmpty();
        Valid(name: new string('n', 101)).Validate(Today).Should().ContainKey("name");
    }

    [Fact] // CA-08
    public void Validate_StrengthIsOptionalButLimited()
    {
        Valid(strength: null).Validate(Today).Should().BeEmpty();
        Valid(strength: new string('s', 51)).Validate(Today).Should().ContainKey("strength");
        Valid(strength: "5\n0").Validate(Today).Should().ContainKey("strength");
    }

    [Theory] // CA-53
    [InlineData("​")]
    [InlineData(" ‍﻿ ")]
    [InlineData("   ")]
    public void Strength_OnlyInvisibleCharacters_IsAcceptedAndSavedAsNull(string strength)
    {
        var request = Valid(strength: strength);

        request.Validate(Today).Should().BeEmpty();
        request.EffectiveStrength.Should().BeNull();
    }

    [Fact] // CA-53
    public void Strength_RealText_IsTrimmed()
    {
        Valid(strength: "  500mg ").EffectiveStrength.Should().Be("500mg");
    }

    [Fact] // CA-52
    public void Validate_HugeDaysAndTimesLists_AreRefusedByLength()
    {
        Valid(days: new int[100_000]).Validate(Today).Should().ContainKey("daysOfWeek");
        Valid(days: [1, 2, 3, 4, 5, 6, 7, 1]).Validate(Today).Should().ContainKey("daysOfWeek");
        Valid(times: Enumerable.Repeat("08:00", 100_000).ToArray()).Validate(Today).Should().ContainKey("times");
    }

    [Fact] // CA-51
    public void Validate_NullElementInTimes_HasTimesErrorAndDoesNotThrow()
    {
        Valid(times: ["08:00", null!]).Validate(Today).Should().ContainKey("times");
    }
}
