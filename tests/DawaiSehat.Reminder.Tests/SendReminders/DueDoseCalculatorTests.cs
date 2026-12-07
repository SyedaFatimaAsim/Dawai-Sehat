using DawaiSehat.Reminder.Domain;
using FluentAssertions;

namespace DawaiSehat.Reminder.Tests.SendReminders;

// Test plan: DS-06, DS-07, DS-10, RM-20 to RM-23. Fast tests: fixed "now", no database, no real clock.
public class DueDoseCalculatorTests
{
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
    private static readonly short[] EveryDay = [1, 2, 3, 4, 5, 6, 7];

    // 7 Dec 2026 is a Monday.
    private static readonly DateOnly Monday = new(2026, 12, 7);

    private static DateTimeOffset Utc(int y, int m, int d, int h, int min, int sec = 0) => new(y, m, d, h, min, sec, TimeSpan.Zero);

    private static ScheduleEntry Entry(string time, string name = "Panadol", string? strength = "500mg",
        short[]? days = null, DateOnly? start = null, DateOnly? end = null) =>
        new(name, strength, start ?? new DateOnly(2026, 1, 1), end, TimeOnly.Parse(time), days ?? EveryDay);

    private static IReadOnlyList<DueDose> Calc(DateTimeOffset now, TimeZoneInfo zone, params ScheduleEntry[] entries) =>
        DueDoseCalculator.Calculate(now, zone, entries);

    [Fact] // DS-06
    public void Karachi_0800_IsDueAt0300Utc()
    {
        var due = Calc(Utc(2026, 12, 7, 3, 0), Karachi, Entry("08:00"));

        due.Should().ContainSingle().Which.ScheduledAt.Should().Be(Utc(2026, 12, 7, 3, 0));
    }

    [Fact] // RM-20: local date is already the next day while UTC is still the previous day
    public void Karachi_ShortlyAfterLocalMidnight_UsesTheLocalDate()
    {
        // 00:05 on Monday in Karachi = 19:05 UTC on Sunday.
        var due = Calc(Utc(2026, 12, 6, 19, 7), Karachi, Entry("00:05", days: [1]));

        due.Should().ContainSingle().Which.ScheduledAt.Should().Be(Utc(2026, 12, 6, 19, 5));
    }

    [Fact] // RM-20: a dose just before midnight is still in its grace window after midnight
    public void Karachi_DoseBeforeMidnight_IsStillDueJustAfterMidnight()
    {
        // 23:58 on Sunday in Karachi = 18:58 UTC; now is 19:03 UTC = 00:03 Monday local.
        var due = Calc(Utc(2026, 12, 6, 19, 3), Karachi, Entry("23:58", days: [7]));

        due.Should().ContainSingle().Which.ScheduledAt.Should().Be(Utc(2026, 12, 6, 18, 58));
    }

    [Fact] // DS-07
    public void WrongWeekday_NothingIsDue()
    {
        // Tuesday 8 Dec, schedule is Monday, Wednesday, Friday only.
        Calc(Utc(2026, 12, 8, 3, 0), Karachi, Entry("08:00", days: [1, 3, 5])).Should().BeEmpty();
    }

    [Theory] // RM-21: 1 = Monday ... 7 = Sunday
    [InlineData(7, 1)]   // Monday
    [InlineData(6, 7)]   // Sunday
    [InlineData(12, 6)]  // Saturday
    public void Weekday_MatchesOnTheChosenDayOnly(int dayOfDecember, short isoDay)
    {
        var now = Utc(2026, 12, dayOfDecember, 3, 0);

        Calc(now, Karachi, Entry("08:00", days: [isoDay])).Should().HaveCount(1);
        Calc(now, Karachi, Entry("08:00", days: [(short)(isoDay % 7 + 1)])).Should().BeEmpty();
    }

    [Fact] // RM-21
    public void StartDate_DoseBeforeStartDate_IsNotDue_AndOnStartDateIsDue()
    {
        var now = Utc(2026, 12, 7, 3, 0);

        Calc(now, Karachi, Entry("08:00", start: Monday.AddDays(1))).Should().BeEmpty();
        Calc(now, Karachi, Entry("08:00", start: Monday)).Should().HaveCount(1);
    }

    [Fact] // RM-21
    public void EndDate_IsInclusive_AndNothingIsDueAfterIt()
    {
        var now = Utc(2026, 12, 7, 3, 0);

        Calc(now, Karachi, Entry("08:00", end: Monday)).Should().HaveCount(1);
        Calc(now, Karachi, Entry("08:00", end: Monday.AddDays(-1))).Should().BeEmpty();
    }

    [Theory] // RM-22: grace window edges
    [InlineData(0, true)]      // exactly on time
    [InlineData(599, true)]    // 9:59
    [InlineData(600, true)]    // exactly 10:00 is still inside
    [InlineData(601, false)]   // 10:01 is too late
    [InlineData(-1, false)]    // one second before the time: not yet
    public void GraceWindow_EdgesAreExact(int secondsAfterScheduledTime, bool expectedDue)
    {
        var now = Utc(2026, 12, 7, 3, 0).AddSeconds(secondsAfterScheduledTime);

        Calc(now, Karachi, Entry("08:00")).Any().Should().Be(expectedDue);
    }

    [Fact] // RM-22: no late catch-up
    public void ThreeHoursLate_IsNotDue()
    {
        Calc(Utc(2026, 12, 7, 6, 0), Karachi, Entry("08:00")).Should().BeEmpty();
    }

    [Fact] // DS-10
    public void TwoMedicinesAtTheSameTime_AreOneDose()
    {
        var due = Calc(Utc(2026, 12, 7, 3, 1), Karachi,
            Entry("08:00", "Panadol", "500mg"), Entry("08:00", "Brufen", null));

        due.Should().ContainSingle().Which.Medicines.Should().Be("Brufen, Panadol 500mg");
    }

    [Fact] // DS-10
    public void MedicinesAtDifferentTimes_AreSeparateDoses()
    {
        var due = Calc(Utc(2026, 12, 7, 3, 7), Karachi, Entry("08:00", "Panadol"), Entry("08:05", "Brufen"));

        due.Select(d => d.Medicines).Should().Equal("Panadol 500mg", "Brufen 500mg");
    }

    [Fact]
    public void BlankStrength_IsLeftOut_AndExtraSpacesAreCollapsed()
    {
        var due = Calc(Utc(2026, 12, 7, 3, 0), Karachi, Entry("08:00", "  Pan   adol ", "  "));

        due.Single().Medicines.Should().Be("Pan adol");
    }

    [Fact] // RM-23: clocks jump forward 01:00 -> 02:00 on 29 Mar 2026 in London; 01:30 does not exist
    public void NonexistentLocalTime_DoesNotCrash_AndIsDueOnce()
    {
        var entry = Entry("01:30");

        // Standard offset is used: 01:30 becomes 01:30 UTC = 02:30 British Summer Time.
        var due = Calc(Utc(2026, 3, 29, 1, 35), London, entry);

        due.Should().ContainSingle().Which.ScheduledAt.Should().Be(Utc(2026, 3, 29, 1, 30));
    }

    [Fact] // RM-23: clocks go back 02:00 -> 01:00 on 25 Oct 2026; 01:30 happens twice
    public void AmbiguousLocalTime_IsDueOnlyAtTheFirstOccurrence()
    {
        var entry = Entry("01:30");

        // First 01:30 is British Summer Time = 00:30 UTC. The second 01:30 (01:30 UTC) must not remind again.
        Calc(Utc(2026, 10, 25, 0, 35), London, entry).Should().ContainSingle()
            .Which.ScheduledAt.Should().Be(Utc(2026, 10, 25, 0, 30));
        Calc(Utc(2026, 10, 25, 1, 35), London, entry).Should().BeEmpty();
    }

    [Fact] // RM-23
    public void NormalDayInDaylightSavingZone_UsesTheSummerOffset()
    {
        // 08:00 in London in July is 07:00 UTC.
        Calc(Utc(2026, 7, 1, 7, 0), London, Entry("08:00")).Should().ContainSingle()
            .Which.ScheduledAt.Should().Be(Utc(2026, 7, 1, 7, 0));
    }

    [Fact] // RM-24: the parameter limit is 1024 (WhatsappTemplates); a long list is cut between medicines
    public void VeryLongMedicineList_IsShortenedBelowTheWhatsappLimit()
    {
        var entries = Enumerable.Range(0, 30).Select(i => Entry("08:00", $"Medicine-{i:00}-" + new string('x', 150), null)).ToArray();

        var medicines = Calc(Utc(2026, 12, 7, 3, 0), Karachi, entries).Single().Medicines;

        medicines.Length.Should().BeLessThanOrEqualTo(1000);
        medicines.Should().EndWith(", ...").And.StartWith("Medicine-00-");
        medicines.Split(", ").Where(p => p != "...").Should().OnlyContain(p => p.Length == 162); // no name cut in the middle
    }
}
