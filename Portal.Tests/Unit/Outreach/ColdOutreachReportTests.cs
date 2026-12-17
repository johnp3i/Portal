using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Notifications;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 16b (R37): the pure parts of the Cold Outreach Daily Report: "nothing to report", the
/// subject, the HTML (encoding, rates, links), the recipient list and the business-local day range.
/// </summary>
public class ColdOutreachReportTests
{
    private static ColdOutreachReport Report(ColdOutreachDayFigures? day = null, List<string>? attention = null,
        ColdOutreachTotals? totals = null, bool isTest = false) => new()
    {
        BusinessName = "3 Inventors <Limited>",
        ReportDate = new DateOnly(2026, 12, 16),
        Day = day ?? new ColdOutreachDayFigures(),
        Totals = totals ?? new ColdOutreachTotals(0, 0, 0, 0),
        Attention = attention ?? new List<string>(),
        WaitingNow = 4,
        IsTest = isTest
    };

    [Fact]
    public void IsEmpty_OnlyWhenNothingHappenedAndNothingNeedsAttention()
    {
        Assert.True(Report().IsEmpty);
        Assert.False(Report(new ColdOutreachDayFigures { AcceptedDryRun = 1 }).IsEmpty);
        Assert.False(Report(new ColdOutreachDayFigures { Unknown = 1 }).IsEmpty);
        Assert.False(Report(new ColdOutreachDayFigures { OutcomesRecorded = 1 }).IsEmpty);
        Assert.False(Report(new ColdOutreachDayFigures { NewSuppressions = 1 }).IsEmpty);
        Assert.False(Report(attention: new List<string> { "Sender x is paused." }).IsEmpty);
    }

    [Fact]
    public void Subject_SummarisesTheDay_AndMarksATest()
    {
        var day = new ColdOutreachDayFigures { AcceptedReal = 6, PositiveReplies = 1, OptOutsPage = 1 };
        Assert.Equal("Cold outreach · Wed 16 Dec 2026 · 6 sent, 1 reply, 1 opt-out", ColdOutreachReportService.Subject(Report(day)));
        Assert.StartsWith("[Test] ", ColdOutreachReportService.Subject(Report(day, isTest: true)));
        Assert.Equal("Cold outreach · Wed 16 Dec 2026 · 0 sent, 1 to check",
            ColdOutreachReportService.Subject(Report(attention: new List<string> { "x" })));
    }

    [Fact]
    public void Html_EncodesNames_ShowsRates_AndLinksToThePortal()
    {
        var html = ColdOutreachReportService.BuildHtml(
            Report(totals: new ColdOutreachTotals(40, 4, 3, 1), attention: new List<string> { "Positive reply from <script>: answer it." }),
            "https://portal.example/");

        Assert.Contains("3 Inventors &lt;Limited&gt;", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("10% (4)", html);       // reply rate
        Assert.Contains("7.5% (3)", html);      // opt-out rate
        Assert.Contains("https://portal.example/Outreach/EmailLog", html);
        Assert.Contains("https://portal.example/Outreach/Suppressions", html);
        Assert.Contains("4 approved email(s) waiting", html);
    }

    [Fact]
    public void Html_BeforeAnyRealEmail_ShowsNoRate()
    {
        var html = ColdOutreachReportService.BuildHtml(Report(), "https://portal.example");
        Assert.Contains("—", html);
        Assert.Contains("Nothing. Everything is running.", html);
    }

    [Fact]
    public void ParseRecipients_SplitsTrimsDeduplicates_AndDropsInvalidAddresses()
    {
        var recipients = ColdOutreachDailyReportComposer.ParseRecipients(" a@example.com; B@example.com , a@example.com\nnot-an-email; ");
        Assert.Equal(new[] { "a@example.com", "B@example.com" }, recipients);
        Assert.Empty(ColdOutreachDailyReportComposer.ParseRecipients(null));
    }

    [Fact]
    public void DayRangeUtc_FollowsTheBusinessTimeZone_IncludingSummerTime()
    {
        var athens = FindZone("GTB Standard Time", "Europe/Athens");

        // Winter: Athens is UTC+2, so the local day starts at 22:00 UTC the evening before.
        var (winterFrom, winterTo) = ColdOutreachDailyReportComposer.DayRangeUtc(new DateOnly(2026, 12, 16), athens);
        Assert.Equal(new DateTime(2026, 12, 15, 22, 0, 0), winterFrom);
        Assert.Equal(new DateTime(2026, 12, 16, 22, 0, 0), winterTo);

        // The spring-forward day is 23 hours long.
        var (springFrom, springTo) = ColdOutreachDailyReportComposer.DayRangeUtc(new DateOnly(2026, 3, 29), athens);
        Assert.Equal(TimeSpan.FromHours(23), springTo - springFrom);
    }

    private static TimeZoneInfo FindZone(string windowsId, string ianaId)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(windowsId); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById(ianaId); }
    }
}
