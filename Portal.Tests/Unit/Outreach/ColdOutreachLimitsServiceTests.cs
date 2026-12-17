using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 17.1: the "next scheduled send" figure of the assistant card (R28.10) and the
/// "limited by" label of the limits screen (R28.14). Pure functions, no database.
/// </summary>
public class ColdOutreachLimitsServiceTests
{
    // Wednesday 16 Dec 2026, 10:00 in London (UTC in winter).
    private static readonly DateTime Wednesday10 = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);

    private static SenderAccount Sender(SenderAccountStatus status = SenderAccountStatus.Active, DateTime? nextSendAtUtc = null) => new()
    {
        Status = status,
        TimeZoneId = "Europe/London",
        SendDaysMask = 0b0011111,   // Monday to Friday
        SendWindowStartLocal = new TimeOnly(9, 0),
        SendWindowEndLocal = new TimeOnly(16, 0),
        DailyCap = 5,
        NextSendAtUtc = nextSendAtUtc,
        DisplayName = "Sender",
        FromAddress = "sender@own.example"
    };

    [Fact]
    public void NextSend_InsideTheWindowWithCapLeft_IsNow()
    {
        var (next, reason) = ColdOutreachLimitsService.NextSend(true, Sender(), 2, 5, 3, Wednesday10.AddHours(-1), Wednesday10);

        Assert.Equal(Wednesday10, next);
        Assert.Null(reason);
    }

    [Fact]
    public void NextSend_WaitsForTheSpacingTime()
    {
        var spacing = Wednesday10.AddMinutes(4);

        Assert.Equal(spacing, ColdOutreachLimitsService.NextSend(true, Sender(nextSendAtUtc: spacing), 2, 5, 1, null, Wednesday10).NextUtc);
    }

    [Fact]
    public void NextSend_WhenTodaysCapIsUsed_IsTomorrowsWindowOpening()
    {
        var (next, _) = ColdOutreachLimitsService.NextSend(true, Sender(), 5, 5, 2, Wednesday10, Wednesday10);

        Assert.Equal(new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void NextSend_AfterFridaysWindow_IsMondayMorning()
    {
        var fridayEvening = new DateTime(2026, 12, 18, 17, 0, 0, DateTimeKind.Utc);

        var (next, _) = ColdOutreachLimitsService.NextSend(true, Sender(), 1, 5, 1, null, fridayEvening);

        Assert.Equal(new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc), next);
    }

    [Theory]
    [InlineData(false, SenderAccountStatus.Active, 1, "the assistant is disabled")]
    [InlineData(true, SenderAccountStatus.Paused, 1, "the sender is paused")]
    [InlineData(true, SenderAccountStatus.Failing, 1, "the sender is failing")]
    [InlineData(true, SenderAccountStatus.Active, 0, "nothing is queued")]
    public void NextSend_NoneScheduled_SaysWhy(bool isEnabled, SenderAccountStatus status, int queued, string expected)
    {
        var (next, reason) = ColdOutreachLimitsService.NextSend(isEnabled, Sender(status), 0, 5, queued, null, Wednesday10);

        Assert.Null(next);
        Assert.Equal(expected, reason);
    }

    [Theory]
    [InlineData(5, 5, 10, null)]
    [InlineData(5, 8, 10, "account cap")]
    [InlineData(10, 3, 10, null)]
    [InlineData(12, 12, 10, "platform ceiling")]
    [InlineData(null, 5, 10, null)]
    public void LimitedBy_NamesTheLowerValue(int? accountCap, int campaignLimit, int ceiling, string? expected)
    {
        Assert.Equal(expected, ColdOutreachLimitsService.LimitedBy(accountCap, campaignLimit, ceiling));
    }

    [Theory]
    [InlineData("LimitChanged", "Limit changed")]
    [InlineData("DailyCapChanged", "Daily cap changed")]
    [InlineData("Accepted", "Accepted")]
    public void ActionLabel_SplitsPascalCase(string action, string expected)
    {
        Assert.Equal(expected, ColdOutreachLimitsService.ActionLabel(action));
    }
}
