using DawaiSehat.Care.Domain;
using FluentAssertions;

namespace DawaiSehat.Care.Tests.Today;

// Test plan: CA-105 to CA-110. Pure code: no database, no clock.
public class DayPlanTests
{
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private static readonly short[] EveryDay = [1, 2, 3, 4, 5, 6, 7];
    private static readonly DateOnly Monday = new(2026, 12, 7);

    private static ScheduleEntry Entry(string name, string time, string? strength = null, DateOnly? start = null,
        DateOnly? end = null, short[]? days = null) =>
        new(name, strength, start ?? new DateOnly(2026, 1, 1), end, TimeOnly.Parse(time), days ?? EveryDay);

    [Fact] // CA-105
    public void LocalTime_BecomesTheRightUtcMoment_InOrder()
    {
        var doses = DayPlan.ForDate(Monday, Karachi, [Entry("Evening", "20:00"), Entry("Morning", "08:00")]);

        doses.Select(d => d.ScheduledAt).Should().Equal(
            new DateTimeOffset(2026, 12, 7, 3, 0, 0, TimeSpan.Zero),  // 08:00 in Karachi (UTC+5)
            new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero));
        doses.Select(d => d.LocalTime).Should().Equal(new TimeOnly(8, 0), new TimeOnly(20, 0));
    }

    [Fact] // CA-106
    public void SeveralMedicinesAtTheSameTime_AreOneDose_WithTheMedicinesJoined()
    {
        var doses = DayPlan.ForDate(Monday, Karachi,
            [Entry("Panadol", "08:00", "500mg"), Entry("Brufen", "08:00"), Entry("Panadol", "08:00", "500mg")]);

        var dose = doses.Should().ContainSingle().Subject;
        dose.Medicines.Should().Be("Brufen, Panadol 500mg");
    }

    [Fact] // CA-107
    public void StartDateEndDateAndWeekdays_AreRespected()
    {
        var saturday = new DateOnly(2026, 12, 12);
        var sunday = new DateOnly(2026, 12, 13);
        short[] weekdaysOnly = [1, 2, 3, 4, 5];

        DayPlan.ForDate(Monday, Karachi, [Entry("A", "08:00", start: Monday.AddDays(1))]).Should().BeEmpty();   // starts tomorrow
        DayPlan.ForDate(Monday, Karachi, [Entry("A", "08:00", end: Monday.AddDays(-1))]).Should().BeEmpty();    // ended yesterday
        DayPlan.ForDate(Monday, Karachi, [Entry("A", "08:00", start: Monday, end: Monday)]).Should().HaveCount(1); // both ends inclusive
        DayPlan.ForDate(saturday, Karachi, [Entry("A", "08:00", days: weekdaysOnly)]).Should().BeEmpty();
        DayPlan.ForDate(sunday, Karachi, [Entry("A", "08:00", days: [7])]).Should().HaveCount(1);              // 7 = Sunday
        DayPlan.ForDate(Monday, Karachi, [Entry("A", "08:00", days: [7])]).Should().BeEmpty();
    }

    [Fact] // CA-108
    public void ClocksJumpingForward_UseTheStandardOffset_LikeTheReminderService()
    {
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var springForward = new DateOnly(2026, 3, 8); // 02:30 does not exist

        var dose = DayPlan.ForDate(springForward, newYork, [Entry("A", "02:30")]).Should().ContainSingle().Subject;

        dose.ScheduledAt.Should().Be(new DateTimeOffset(2026, 3, 8, 7, 30, 0, TimeSpan.Zero)); // standard offset UTC-5
    }

    [Fact] // CA-109
    public void ClocksGoingBack_UseTheFirstMoment()
    {
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var fallBack = new DateOnly(2026, 11, 1); // 01:30 happens twice

        var dose = DayPlan.ForDate(fallBack, newYork, [Entry("A", "01:30")]).Should().ContainSingle().Subject;

        dose.ScheduledAt.Should().Be(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero)); // first 01:30 = UTC-4
    }

    [Fact] // CA-110
    public void NoSchedules_GiveNoDoses()
    {
        DayPlan.ForDate(Monday, Karachi, []).Should().BeEmpty();
    }
}
