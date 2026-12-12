using DawaiSehat.Care.Domain;
using FluentAssertions;

namespace DawaiSehat.Care.Tests.Today;

// Test plan: CA-111. The merge rules of the "today" screen.
public class TodayStatusTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 7, 0, 0, TimeSpan.Zero);

    [Theory] // CA-111
    [InlineData(-60, null, "Waiting")]
    [InlineData(0, null, "Waiting")]        // due exactly now: the time has come
    [InlineData(-75, null, "Waiting")]      // the last minute of the waiting window (75 minutes after the dose time)
    [InlineData(-76, null, "NoRecord")]     // Reminder has decided or never will: not "Waiting" any more
    [InlineData(-600, null, "NoRecord")]
    [InlineData(-600, "Taken", "Taken")]    // a recorded outcome wins at any age
    [InlineData(-600, "Missed", "Missed")]
    [InlineData(1, null, "Upcoming")]
    [InlineData(120, null, "Upcoming")]
    [InlineData(-60, "Taken", "Taken")]
    [InlineData(-60, "Missed", "Missed")]
    [InlineData(60, "Taken", "Taken")]      // a recorded outcome wins over the clock
    [InlineData(60, "Missed", "Missed")]
    public void Resolve_UsesTheRecordedOutcome_ElseTheClock(int minutesFromNow, string? recorded, string expected)
    {
        TodayStatus.Resolve(Now.AddMinutes(minutesFromNow), recorded, Now).Should().Be(expected);
    }
}
