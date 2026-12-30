using DawaiSehat.Care.Domain;
using FluentAssertions;

namespace DawaiSehat.Care.Tests.Adherence;

// Test plan: CA-183 to CA-189, CA-199 to CA-201. Pure code: no database, no clock. "Now" is Monday 7 Dec 2026, 12:00 in Karachi (07:00 UTC).
public class AdherenceCalculatorTests
{
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private static readonly short[] EveryDay = [1, 2, 3, 4, 5, 6, 7];
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 7, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 7);
    private static readonly IReadOnlyDictionary<DateTimeOffset, string> NoRows = new Dictionary<DateTimeOffset, string>();

    private static ScheduleEntry Entry(string name, string time, DateOnly? start = null, DateOnly? end = null, short[]? days = null) =>
        new(name, null, start ?? new DateOnly(2026, 1, 1), end, TimeOnly.Parse(time), days ?? EveryDay);

    private static DateTimeOffset At(DateOnly date, int karachiHour) => DayPlan.ToUtc(date, new TimeOnly(karachiHour, 0), Karachi);

    private static AdherenceResult Run(ScheduleEntry[] entries, IReadOnlyDictionary<DateTimeOffset, string>? rows = null, int days = 7) =>
        AdherenceCalculator.Calculate(entries, Karachi, Today, days, Now, rows ?? NoRows);

    [Fact] // CA-183
    public void Days_AreNewestFirst_AndAsManyAsAsked()
    {
        var result = Run([Entry("Panadol", "08:00")], days: 3);

        result.Days.Select(d => d.Date).Should().Equal(Today, Today.AddDays(-1), Today.AddDays(-2));
    }

    [Fact] // CA-184
    public void EachDose_GetsTheSameStatusAsTheTodayScreen()
    {
        // Today at 12:00 local: 08:00 Taken, 09:00 Missed, 11:30 (30 minutes ago) Waiting, 14:00 Upcoming, 06:00 no row, long past.
        var entries = new[]
        {
            Entry("A", "06:00"), Entry("B", "08:00"), Entry("C", "09:00"), Entry("D", "14:00"),
            new ScheduleEntry("E", null, new DateOnly(2026, 1, 1), null, new TimeOnly(11, 30), EveryDay),
        };
        var rows = new Dictionary<DateTimeOffset, string>
        {
            [At(Today, 8)] = DoseOutcome.Taken, [At(Today, 9)] = DoseOutcome.Missed,
        };

        var day = Run(entries, rows, days: 1).Days.Should().ContainSingle().Subject;

        day.Doses.Select(d => d.Status).Should().Equal("NoRecord", "Taken", "Missed", "Waiting", "Upcoming");
        (day.Taken, day.Missed, day.NoRecord, day.Waiting, day.Upcoming).Should().Be((1, 1, 1, 1, 1));
    }

    [Fact] // CA-185
    public void NoRecord_IsNotInThePercentage_AndIsCountedSeparately()
    {
        // Today 08:00 and yesterday 08:00 Taken, yesterday 14:00 Missed; the two days before have 4 doses without any row.
        var entries = new[] { Entry("A", "08:00"), Entry("B", "14:00") };
        var rows = new Dictionary<DateTimeOffset, string>
        {
            [At(Today.AddDays(-1), 8)] = DoseOutcome.Taken,
            [At(Today.AddDays(-1), 14)] = DoseOutcome.Missed,
            [At(Today, 8)] = DoseOutcome.Taken,
        };

        var result = Run(entries, rows, days: 4);

        result.TakenCount.Should().Be(2);
        result.MissedCount.Should().Be(1);
        result.NoRecordCount.Should().Be(4);
        result.AnsweredCount.Should().Be(3);
        result.AdherencePercent.Should().Be(66); // 2 / (2 + 1) = 66.7, rounded DOWN; the NoRecord doses are not in it
    }

    [Fact] // CA-186
    public void WithoutAnyOutcome_ThePercentageIsNull_NeverZero()
    {
        var result = Run([Entry("A", "08:00")]);

        result.TakenCount.Should().Be(0);
        result.MissedCount.Should().Be(0);
        result.AnsweredCount.Should().Be(0);
        result.NoRecordCount.Should().BeGreaterThan(0);
        result.AdherencePercent.Should().BeNull();
    }

    [Fact] // CA-187
    public void AMedicineStartingInTheRange_CreatesNoDosesBeforeItsStartDate()
    {
        var result = Run([Entry("A", "08:00", start: Today.AddDays(-2))]);

        result.Days.Where(d => d.Doses.Count > 0).Select(d => d.Date).Should().Equal(Today, Today.AddDays(-1), Today.AddDays(-2));
    }

    [Fact] // CA-188
    public void OnlyTheChosenWeekdays_AndTheEndDate_AreUsed()
    {
        // Mondays and Wednesdays only (1 and 3): 7 Dec is a Monday, so the 7 days (1 to 7 Dec) hold Mon 7 and Wed 2.
        var result = Run([Entry("A", "08:00", days: [1, 3])]);
        result.Days.Where(d => d.Doses.Count > 0).Select(d => d.Date).Should().Equal(Today, new DateOnly(2026, 12, 2));

        var ended = Run([Entry("A", "08:00", end: Today.AddDays(-5))]);
        ended.Days.Where(d => d.Doses.Count > 0).Select(d => d.Date).Should().Equal(Today.AddDays(-5), Today.AddDays(-6));
    }

    [Fact] // CA-189
    public void SeveralMedicinesAtOneTime_AreOneDose_WithOneStatus()
    {
        var rows = new Dictionary<DateTimeOffset, string> { [At(Today, 8)] = DoseOutcome.Taken };

        var day = Run([Entry("A", "08:00"), Entry("B", "08:00")], rows, days: 1).Days[0];

        day.Doses.Should().ContainSingle().Which.Medicines.Should().Be("A, B");
        day.Taken.Should().Be(1);
    }

    [Theory] // CA-199
    [InlineData(1, 0, null)]  // 1 of 1 would say 100% from one answer
    [InlineData(2, 0, null)]  // 2 of 2 as well
    [InlineData(0, 3, 0)]     // 3 answers are enough, even when all are Missed
    [InlineData(3, 0, 100)]
    [InlineData(2, 1, 66)]    // 66.7 is rounded down, never up
    public void ThePercentage_NeedsThreeAnsweredDoses_AndIsRoundedDown(int taken, int missed, int? expected)
    {
        // One medicine a day: the 7 days (all but today are past) hold up to 6 answers.
        var rows = new Dictionary<DateTimeOffset, string>();
        for (var i = 0; i < taken + missed; i++)
            rows[At(Today.AddDays(-1 - i), 8)] = i < taken ? DoseOutcome.Taken : DoseOutcome.Missed;

        var result = Run([Entry("A", "08:00")], rows);

        result.AnsweredCount.Should().Be(taken + missed);
        result.AdherencePercent.Should().Be(expected);
    }

    [Fact] // CA-199
    public void OneMissedDoseInTwoHundred_DoesNotShow100()
    {
        // 20 doses a day for 10 days, "now" is the next day: 200 past doses, 199 Taken and 1 Missed.
        var entries = Enumerable.Range(0, 20).Select(h => Entry("M" + h, $"{h:00}:00")).ToArray();
        var rows = new Dictionary<DateTimeOffset, string>();
        for (var d = 0; d < 10; d++)
            for (var h = 0; h < 20; h++)
                rows[At(Today.AddDays(-d), h)] = DoseOutcome.Taken;
        rows[At(Today, 0)] = DoseOutcome.Missed;

        var result = AdherenceCalculator.Calculate(entries, Karachi, Today, 10, Now.AddDays(1), rows);

        result.AnsweredCount.Should().Be(200);
        result.AdherencePercent.Should().Be(99);
    }

    [Fact] // CA-200
    public void AClockChange_InLondon_KeepsEveryDoseOnItsOwnUtcMoment()
    {
        // London clocks go forward on Sunday 29 Mar 2026 (01:00 UTC). 08:00 local is 08:00 UTC on the 28th (GMT) but
        // 07:00 UTC on the 29th and 30th (BST). A row at the wrong UTC moment would not match.
        var london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        var today = new DateOnly(2026, 3, 30);
        var rows = new Dictionary<DateTimeOffset, string>
        {
            [new DateTimeOffset(2026, 3, 28, 8, 0, 0, TimeSpan.Zero)] = DoseOutcome.Taken,
            [new DateTimeOffset(2026, 3, 29, 7, 0, 0, TimeSpan.Zero)] = DoseOutcome.Missed,
            [new DateTimeOffset(2026, 3, 30, 7, 0, 0, TimeSpan.Zero)] = DoseOutcome.Taken,
        };

        var result = AdherenceCalculator.Calculate([Entry("A", "08:00")], london, today, 3,
            new DateTimeOffset(2026, 3, 30, 12, 0, 0, TimeSpan.Zero), rows);

        result.Days.Select(d => d.Doses.Single().Status).Should().Equal("Taken", "Missed", "Taken");
        result.Days.Select(d => d.Doses.Single().ScheduledAt.Hour).Should().Equal(7, 7, 8);
    }

    [Fact] // CA-201
    public void ADoseAtANonExistentLondonTime_StillGetsOneDoseOnThatDay()
    {
        // 01:30 on 29 Mar 2026 does not exist in London (01:00 became 02:00). The rule is the same as in Reminder:
        // the zone's standard offset is used, so the dose is at 01:30 UTC and appears once.
        var london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

        var result = AdherenceCalculator.Calculate([Entry("A", "01:30")], london, new DateOnly(2026, 3, 29), 1,
            new DateTimeOffset(2026, 3, 29, 12, 0, 0, TimeSpan.Zero), NoRows);

        result.Days[0].Doses.Should().ContainSingle().Which.ScheduledAt.Should().Be(new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero));
    }
}
