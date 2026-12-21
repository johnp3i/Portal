using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 23.4: the figure rules of the email results and the group report (R27.1, R27.4 to R27.9,
/// R27.20 to R27.24). A prospect counts once, Unknown attribution is left out and never zero,
/// conversion rounds to 2 decimals and is "Not available" with nobody contacted.
/// </summary>
public class OutreachReportCalculatorTests
{
    private static readonly DateOnly Today = new(2026, 12, 18);

    [Theory]
    [InlineData(1, 30, 3.33)]
    [InlineData(2, 94, 2.13)]
    [InlineData(1, 8, 12.5)]
    [InlineData(1, 3, 33.33)]
    [InlineData(2, 3, 66.67)]
    [InlineData(0, 10, 0)]
    [InlineData(5, 5, 100)]
    public void ConversionRate_RoundsToTwoDecimals(int paid, int contacted, double expected)
    {
        Assert.Equal((decimal)expected, OutreachReportCalculator.ConversionRate(paid, contacted));
    }

    [Fact]
    public void ConversionRate_RoundsHalfAwayFromZero()
    {
        // 1 / 1600 = 0.0625% -> 0.06; 1 / 800 = 0.125% -> 0.13 (away from zero, not banker's 0.12).
        Assert.Equal(0.13m, OutreachReportCalculator.ConversionRate(1, 800));
    }

    [Fact]
    public void NobodyContacted_GivesNotAvailable_AndNoWindowStart()
    {
        var figures = OutreachReportCalculator.Calculate(new ReportData(), new[] { 1 }, Today);

        Assert.Equal(0, figures.Contacted);
        Assert.Null(figures.ConversionRatePercent);
        Assert.Null(figures.WindowStart);
        Assert.Equal(Today, figures.WindowEnd);
    }

    [Fact]
    public void Contacted_CountsDistinctProspects_AndAcceptedCountsEmails()
    {
        var data = new ReportData
        {
            Contacts = new[]
            {
                new ReportContactRow(1, 10, 2, new DateTime(2026, 10, 2, 9, 0, 0)),
                new ReportContactRow(1, 11, 1, new DateTime(2026, 10, 5, 9, 0, 0))
            }
        };

        var figures = OutreachReportCalculator.Calculate(data, new[] { 1 }, Today);

        Assert.Equal(2, figures.Contacted);
        Assert.Equal(3, figures.AcceptedEmails);
        Assert.Equal(new DateOnly(2026, 10, 2), figures.WindowStart);
    }

    [Fact]
    public void ProspectInTwoIncludedCampaigns_CountsOnceInTheGroup()
    {
        var data = new ReportData
        {
            Contacts = new[]
            {
                new ReportContactRow(1, 10, 1, new DateTime(2026, 10, 2)),
                new ReportContactRow(2, 10, 1, new DateTime(2026, 11, 2)),
                new ReportContactRow(2, 11, 1, new DateTime(2026, 11, 3))
            },
            Outcomes = new[]
            {
                new ReportOutcomeRow(1, 10, OutcomeType.PositiveReply),
                new ReportOutcomeRow(2, 10, OutcomeType.PositiveReply)
            },
            Attributions = new[] { new ReportAttributionRow(10, 1, 1, 1) }
        };

        var group = OutreachReportCalculator.Calculate(data, new[] { 1, 2 }, Today);
        Assert.Equal(2, group.Contacted);
        Assert.Equal(3, group.AcceptedEmails);
        Assert.Equal(1, group.PositiveReplies);
        Assert.Equal(1, group.PaidSubscriptions.Known);
        Assert.Equal(50m, group.ConversionRatePercent);

        // Each campaign's own figures still count the prospect (R27.13, R27.17).
        Assert.Equal(1, OutreachReportCalculator.Calculate(data, new[] { 1 }, Today).PaidSubscriptions.Known);
        Assert.Equal(1, OutreachReportCalculator.Calculate(data, new[] { 2 }, Today).PaidSubscriptions.Known);
    }

    [Fact]
    public void UnknownAttribution_IsLeftOut_NeverCountedAsZero()
    {
        var data = new ReportData
        {
            Contacts = new[]
            {
                new ReportContactRow(1, 10, 1, new DateTime(2026, 10, 2)),
                new ReportContactRow(1, 11, 1, new DateTime(2026, 10, 2)),
                new ReportContactRow(1, 12, 1, new DateTime(2026, 10, 2))
            },
            Attributions = new[]
            {
                new ReportAttributionRow(10, 2, 1, 1),
                new ReportAttributionRow(11, 0, null, 0)
            }
        };

        var figures = OutreachReportCalculator.Calculate(data, new[] { 1 }, Today);

        Assert.Equal(new AttributionFigure(2, 1), figures.TrialRegistrations);
        Assert.Equal(new AttributionFigure(1, 2), figures.ActivatedTrials);
        Assert.Equal(new AttributionFigure(1, 1), figures.PaidSubscriptions);
        Assert.Equal(2, figures.AttributionEntered);
        // The denominator stays every contacted prospect: 1 / 3.
        Assert.Equal(33.33m, figures.ConversionRatePercent);
    }

    [Fact]
    public void AttributionOfAProspectNotContacted_IsIgnored()
    {
        var data = new ReportData
        {
            Contacts = new[] { new ReportContactRow(1, 10, 1, new DateTime(2026, 10, 2)) },
            Attributions = new[] { new ReportAttributionRow(99, 5, 5, 5) }
        };

        var figures = OutreachReportCalculator.Calculate(data, new[] { 1 }, Today);

        Assert.Equal(0, figures.PaidSubscriptions.Known);
        Assert.Equal(1, figures.PaidSubscriptions.UnknownProspects);
        Assert.Equal(0, figures.AttributionEntered);
    }

    [Fact]
    public void Bounces_And_OptOuts_CountEachProspectOnce_FromEverySource()
    {
        var data = new ReportData
        {
            Contacts = new[]
            {
                new ReportContactRow(1, 10, 1, new DateTime(2026, 10, 2)),
                new ReportContactRow(1, 11, 1, new DateTime(2026, 10, 2)),
                new ReportContactRow(1, 12, 1, new DateTime(2026, 10, 2))
            },
            Outcomes = new[]
            {
                new ReportOutcomeRow(1, 10, OutcomeType.HardBounce),
                new ReportOutcomeRow(1, 11, OutcomeType.OptOut),
                new ReportOutcomeRow(1, 12, OutcomeType.NegativeReply)
            },
            FailedHardBounces = new[] { new ReportProspectFlagRow(1, 10), new ReportProspectFlagRow(1, 12) },
            OptOutSuppressions = new[] { new ReportProspectFlagRow(1, 11), new ReportProspectFlagRow(1, 12) }
        };

        var figures = OutreachReportCalculator.Calculate(data, new[] { 1 }, Today);

        Assert.Equal(2, figures.Bounces);
        Assert.Equal(2, figures.OptOuts);
        Assert.Equal(1, figures.NegativeReplies);
        Assert.Equal(1, figures.Replies);
    }

    [Fact]
    public void RowsOfCampaignsOutsideTheSet_AreIgnored()
    {
        var data = new ReportData
        {
            Contacts = new[]
            {
                new ReportContactRow(1, 10, 1, new DateTime(2026, 11, 1)),
                new ReportContactRow(2, 11, 4, new DateTime(2026, 9, 1))
            },
            Outcomes = new[] { new ReportOutcomeRow(2, 11, OutcomeType.PositiveReply) }
        };

        var figures = OutreachReportCalculator.Calculate(data, new[] { 1 }, Today);

        Assert.Equal(1, figures.Contacted);
        Assert.Equal(1, figures.AcceptedEmails);
        Assert.Equal(0, figures.Replies);
        // The window starts at the first accepted email of the campaigns in the set only.
        Assert.Equal(new DateOnly(2026, 11, 1), figures.WindowStart);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("0", 0)]
    [InlineData(" 12 ", 12)]
    public void ParseCount_BlankIsUnknown_WholeNumbersAreKept(string? input, int? expected)
    {
        var errors = new List<string>();
        Assert.Equal(expected, OutreachReportService.ParseCount(input, "Paid subscriptions", errors));
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("two")]
    [InlineData("1e3")]
    [InlineData("99999999999")]
    public void ParseCount_RejectsAnythingButAWholeNumberFromZero(string input)
    {
        var errors = new List<string>();
        Assert.Null(OutreachReportService.ParseCount(input, "Paid subscriptions", errors));
        Assert.Single(errors);
        Assert.StartsWith("Paid subscriptions:", errors[0]);
    }
}
