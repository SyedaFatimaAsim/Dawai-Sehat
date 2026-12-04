using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Patients;
using FluentAssertions;

namespace DawaiSehat.Care.Tests.Patients;

// Test plan: CA-04, CA-05, CA-26. Fast tests, no Docker.
public class CreatePatientRequestTests
{
    private static CreatePatientRequest Valid(
        string? name = "Test Patient", string? number = "920000000000", string? language = "ur", string? timeZone = null) =>
        new(name, number, language, timeZone);

    [Fact] // CA-04
    public void Validate_ValidRequest_HasNoErrors()
    {
        Valid().Validate().Should().BeEmpty();
    }

    [Fact] // CA-04
    public void EffectiveTimeZone_NoneSent_IsAsiaKarachi()
    {
        Valid(timeZone: null).EffectiveTimeZone.Should().Be("Asia/Karachi");
        Valid(timeZone: "  ").EffectiveTimeZone.Should().Be("Asia/Karachi");
    }

    [Theory] // CA-05
    [InlineData("0300-123")]
    [InlineData("+923001234567")]
    [InlineData("92300123456")]     // 11 digits
    [InlineData("9230012345678")]   // 13 digits
    [InlineData("923001234567\n")]  // trailing newline
    [InlineData("")]
    [InlineData(null)]
    public void Validate_BadNumber_HasWhatsappNumberError(string? number)
    {
        Valid(number: number).Validate().Should().ContainKey("whatsappNumber");
    }

    [Theory] // CA-26
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_EmptyName_HasNameError(string? name)
    {
        Valid(name: name).Validate().Should().ContainKey("name");
    }

    [Fact] // CA-26
    public void Validate_NameAtAndOverTheLimit()
    {
        Valid(name: new string('n', 100)).Validate().Should().BeEmpty();
        Valid(name: new string('n', 101)).Validate().Should().ContainKey("name");
    }

    [Theory] // CA-26
    [InlineData("fr")]
    [InlineData("UR")]
    [InlineData("")]
    [InlineData(null)]
    public void Validate_BadLanguage_HasLanguageError(string? language)
    {
        Valid(language: language).Validate().Should().ContainKey("language");
    }

    [Theory] // CA-26
    [InlineData("ur")]
    [InlineData("en")]
    public void Validate_AllowedLanguage_IsAccepted(string language)
    {
        Valid(language: language).Validate().Should().BeEmpty();
    }

    [Theory] // CA-26
    [InlineData("Not/AZone")]
    [InlineData("../etc/passwd")]
    public void Validate_UnknownTimeZone_HasTimeZoneError(string timeZone)
    {
        Valid(timeZone: timeZone).Validate().Should().ContainKey("timeZone");
    }

    [Fact] // CA-26
    public void Validate_TimeZoneTooLong_HasTimeZoneError()
    {
        Valid(timeZone: new string('a', 65)).Validate().Should().ContainKey("timeZone");
    }

    [Theory] // CA-26
    [InlineData("Europe/London")]
    [InlineData("UTC")]
    public void Validate_KnownTimeZone_IsAccepted(string timeZone)
    {
        Valid(timeZone: timeZone).Validate().Should().BeEmpty();
    }

    [Theory] // CA-33
    [InlineData("Pakistan Standard Time")]
    [InlineData("PKT")]
    [InlineData("utc")]
    public void Validate_NonIanaTimeZoneId_HasTimeZoneError(string timeZone)
    {
        Valid(timeZone: timeZone).Validate().Should().ContainKey("timeZone");
    }

    [Theory] // CA-34
    [InlineData("Test\nPatient")]
    [InlineData("Test\tPatient")]
    [InlineData("Test\r\nPatient")]
    [InlineData("Test\u0000Patient")]
    public void Validate_NameWithControlCharacter_HasNameError(string name)
    {
        Valid(name: name).Validate().Should().ContainKey("name");
    }

    [Theory] // CA-34
    [InlineData("​")]
    [InlineData("​‍﻿")]
    [InlineData(" ​ ")]
    public void Validate_NameOfOnlyInvisibleCharacters_HasNameError(string name)
    {
        Valid(name: name).Validate().Should().ContainKey("name");
    }

    [Fact] // CA-34
    public void Validate_UrduName_IsAccepted()
    {
        Valid(name: "امی").Validate().Should().BeEmpty();
    }

    [Theory] // CA-32
    [InlineData("92۳۳۳۳۳۳۳۳۳۳")]
    [InlineData("92٣٣٣٣٣٣٣٣٣٣")]
    public void Validate_NumberWithNonAsciiDigits_HasWhatsappNumberError(string number)
    {
        Valid(number: number).Validate().Should().ContainKey("whatsappNumber");
    }

    [Fact] // CA-33
    public void TimeZones_CheckResolves_NamesTheMissingZone()
    {
        TimeZones.CheckResolves("Asia/Karachi").Should().BeNull();
        TimeZones.CheckResolves("Not/AZone").Should().Contain("Not/AZone").And.Contain("tzdata");
        TimeZones.CheckDefaultResolves().Should().BeNull();
    }
}
