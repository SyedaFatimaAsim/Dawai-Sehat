using DawaiSehat.Care.Domain;
using FluentAssertions;

namespace DawaiSehat.Care.Tests.Domain;

// Test plan: CA-53. The one set of text rules used by patient names, medicine names and strengths.
public class TextRulesTests
{
    [Theory]
    [InlineData("​")] // zero-width space
    [InlineData("‌‍")]
    [InlineData("⁠﻿")]
    [InlineData(" \t ")]
    [InlineData("")]
    public void IsInvisibleOnly_NothingVisible_IsTrue(string text) => TextRules.IsInvisibleOnly(text).Should().BeTrue();

    [Theory]
    [InlineData("a")]
    [InlineData("​a")]
    public void IsInvisibleOnly_AnyVisibleCharacter_IsFalse(string text) => TextRules.IsInvisibleOnly(text).Should().BeFalse();

    [Theory]
    [InlineData("a\nb", true)]
    [InlineData("a\tb", true)]
    [InlineData("a b", false)]
    public void HasControlCharacter_FindsLineBreaksAndTabs(string text, bool expected) =>
        TextRules.HasControlCharacter(text).Should().Be(expected);
}
