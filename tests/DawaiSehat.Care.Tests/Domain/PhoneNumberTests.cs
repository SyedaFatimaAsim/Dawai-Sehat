using DawaiSehat.Care.Domain;
using FluentAssertions;

namespace DawaiSehat.Care.Tests.Domain;

// Test plan: CA-13, CA-32.
public class PhoneNumberTests
{
    [Theory] // CA-13
    [InlineData("920000000001")]
    [InlineData("923001234567")]
    public void IsValid_NinetyTwoAndTenDigits_ReturnsTrue(string number) =>
        PhoneNumber.IsValid(number).Should().BeTrue();

    [Theory] // CA-13
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0300-123")]
    [InlineData("03001234567")]
    [InlineData("+920000000001")]
    [InlineData("92000000000")]      // one digit short
    [InlineData("9200000000012")]    // one digit too long
    [InlineData("92000000000a")]
    [InlineData("920000000001\n")]   // trailing newline must not slip through
    [InlineData(" 920000000001")]
    [InlineData("92۳۳۳۳۳۳۳۳۳۳")] // Urdu-script digits
    [InlineData("92٣٣٣٣٣٣٣٣٣٣")] // Arabic-Indic digits
    [InlineData("92００００００００００")] // full-width digits
    public void IsValid_WrongShape_ReturnsFalse(string? number) =>
        PhoneNumber.IsValid(number).Should().BeFalse();
}
