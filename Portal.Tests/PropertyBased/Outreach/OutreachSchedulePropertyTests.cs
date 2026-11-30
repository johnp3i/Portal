using FsCheck;
using FsCheck.Xunit;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.PropertyBased.Outreach;

/// <summary>
/// Task 7.4: time, window, limit and backoff helpers.
/// Validates: Requirements 14.5, 14.6, 14.14, 14.15, 16.4, 22.9.
/// </summary>
public class OutreachSchedulePropertyTests
{
    private const string London = "Europe/London";

    private static DateTime Utc(int year, int month, int day, int hour, int minute = 0) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Theory]
    // Winter (GMT = UTC)
    [InlineData(2026, 1, 15, 23, 59, 2026, 1, 15)]
    [InlineData(2026, 1, 16, 0, 0, 2026, 1, 16)]
    // Summer (BST = UTC+1): local midnight is 23:00 UTC
    [InlineData(2026, 7, 15, 22, 59, 2026, 7, 15)]
    [InlineData(2026, 7, 15, 23, 0, 2026, 7, 16)]
    // Clocks go forward on 29 March 2026 at 01:00 UTC
    [InlineData(2026, 3, 28, 23, 59, 2026, 3, 28)]
    [InlineData(2026, 3, 29, 0, 0, 2026, 3, 29)]
    [InlineData(2026, 3, 29, 22, 59, 2026, 3, 29)]
    [InlineData(2026, 3, 29, 23, 0, 2026, 3, 30)]
    // Clocks go back on 25 October 2026 at 01:00 UTC
    [InlineData(2026, 10, 24, 22, 59, 2026, 10, 24)]
    [InlineData(2026, 10, 24, 23, 0, 2026, 10, 25)]
    [InlineData(2026, 10, 25, 23, 59, 2026, 10, 25)]
    [InlineData(2026, 10, 26, 0, 0, 2026, 10, 26)]
    public void LocalDate_ChangesAtLocalMidnight_IncludingDaylightSavingDays(
        int y, int mo, int d, int h, int mi, int ey, int emo, int ed)
    {
        Assert.Equal(new DateOnly(ey, emo, ed), OutreachSchedule.GetLocalDate(Utc(y, mo, d, h, mi), London));
    }

    [Fact]
    public void SendWindow_AcceptsStart_RejectsEnd_AndWeekend()
    {
        var start = new TimeOnly(9, 0);
        var end = new TimeOnly(16, 0);
        const byte weekdays = OutreachSchedule.WeekdaysMask;

        // Wednesday 14 January 2026, GMT
        Assert.True(OutreachSchedule.IsInsideSendWindow(Utc(2026, 1, 14, 9, 0), weekdays, start, end, London));
        Assert.True(OutreachSchedule.IsInsideSendWindow(Utc(2026, 1, 14, 15, 59), weekdays, start, end, London));
        Assert.False(OutreachSchedule.IsInsideSendWindow(Utc(2026, 1, 14, 16, 0), weekdays, start, end, London));
        Assert.False(OutreachSchedule.IsInsideSendWindow(Utc(2026, 1, 14, 8, 59), weekdays, start, end, London));

        // Wednesday 15 July 2026, BST: 09:00 local is 08:00 UTC
        Assert.True(OutreachSchedule.IsInsideSendWindow(Utc(2026, 7, 15, 8, 0), weekdays, start, end, London));
        Assert.False(OutreachSchedule.IsInsideSendWindow(Utc(2026, 7, 15, 15, 0), weekdays, start, end, London));

        // Saturday 17 January 2026
        Assert.False(OutreachSchedule.IsInsideSendWindow(Utc(2026, 1, 17, 10, 0), weekdays, start, end, London));
    }

    [Fact]
    public void DayBits_MapMondayToBitZero_AndSundayToBitSix()
    {
        Assert.Equal(1, OutreachSchedule.DayBit(DayOfWeek.Monday));
        Assert.Equal(16, OutreachSchedule.DayBit(DayOfWeek.Friday));
        Assert.Equal(64, OutreachSchedule.DayBit(DayOfWeek.Sunday));
    }

    [Fact]
    public void TimeZone_IsValidated()
    {
        Assert.True(OutreachSchedule.IsValidTimeZone(London));
        Assert.False(OutreachSchedule.IsValidTimeZone("Mars/Olympus"));
        Assert.False(OutreachSchedule.IsValidTimeZone(""));
    }

    [Property(MaxTest = 500)]
    public bool EffectiveDailyLimit_IsTheMinimum_NeverAboveCeiling(PositiveInt cap, PositiveInt ceiling, int campaignSeed)
    {
        int? campaign = campaignSeed % 3 == 0 ? null : Math.Abs(campaignSeed % 50) + 1;
        var limit = OutreachSchedule.EffectiveDailyLimit(cap.Get, campaign, ceiling.Get);

        var expected = Math.Min(cap.Get, ceiling.Get);
        if (campaign.HasValue)
            expected = Math.Min(expected, campaign.Value);

        return limit == expected && limit <= ceiling.Get && limit <= cap.Get && (!campaign.HasValue || limit <= campaign.Value);
    }

    [Theory]
    [InlineData(2026, 1, 16, 1, 2026, 1, 19)] // Friday + 1 = Monday
    [InlineData(2026, 1, 17, 1, 2026, 1, 19)] // Saturday + 1 = Monday
    [InlineData(2026, 1, 14, 3, 2026, 1, 19)] // Wednesday + 3 = Monday
    [InlineData(2026, 1, 14, 0, 2026, 1, 14)]
    [InlineData(2026, 1, 12, 10, 2026, 1, 26)] // two full weeks
    public void BusinessDays_SkipWeekends(int y, int m, int d, int add, int ey, int em, int ed)
    {
        Assert.Equal(new DateOnly(ey, em, ed), OutreachSchedule.AddBusinessDays(new DateOnly(y, m, d), add));
    }

    [Property(MaxTest = 300)]
    public bool AddBusinessDays_NeverLandsOnAWeekend_WhenAddingAtLeastOne(int daySeed, PositiveInt days)
    {
        var start = new DateOnly(2026, 1, 1).AddDays(Math.Abs(daySeed % 730));
        var result = OutreachSchedule.AddBusinessDays(start, days.Get % 40 + 1);
        return OutreachSchedule.IsBusinessDay(result) && result > start;
    }

    [Property(MaxTest = 300)]
    public bool Backoff_DoublesFromStart_AndNeverExceedsCap(PositiveInt startSeconds, PositiveInt retry, PositiveInt capSeconds)
    {
        var initial = TimeSpan.FromSeconds(startSeconds.Get % 3600 + 1);
        var cap = TimeSpan.FromSeconds(capSeconds.Get % 86400 + 1);
        var number = retry.Get % 12 + 1;

        var delay = OutreachSchedule.Backoff(initial, number, cap);
        var uncapped = initial.TotalSeconds * Math.Pow(2, number - 1);

        return delay <= cap && Math.Abs(delay.TotalSeconds - Math.Min(uncapped, cap.TotalSeconds)) < 0.001;
    }

    [Fact]
    public void DefaultTransientBackoff_Is30SecondsDoubling_CappedAt15Minutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), OutreachSchedule.DefaultTransientBackoff(1));
        Assert.Equal(TimeSpan.FromSeconds(60), OutreachSchedule.DefaultTransientBackoff(2));
        Assert.Equal(TimeSpan.FromSeconds(120), OutreachSchedule.DefaultTransientBackoff(3));
        Assert.Equal(TimeSpan.FromMinutes(15), OutreachSchedule.DefaultTransientBackoff(10));
    }
}
