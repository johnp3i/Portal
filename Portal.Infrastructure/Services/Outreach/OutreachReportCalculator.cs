using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

// The raw rows of the report (task 23.3). The repository returns only real (non dry-run) data, so
// dry runs never reach the calculator (R27.9).

/// <summary>A prospect with at least one real Accepted email in a campaign.</summary>
public record ReportContactRow(int CampaignId, int ProspectId, int AcceptedEmails, DateTime FirstAcceptedAtUtc);

/// <summary>An outcome recorded for a prospect in a campaign (rejected automatic outcomes excluded).</summary>
public record ReportOutcomeRow(int CampaignId, int ProspectId, OutcomeType OutcomeType);

/// <summary>A prospect of a campaign with a known bounce or an opt-out found outside the outcomes.</summary>
public record ReportProspectFlagRow(int CampaignId, int ProspectId);

/// <summary>The attribution entered for a prospect; null figures are Unknown.</summary>
public record ReportAttributionRow(int ProspectId, int? TrialRegistrations, int? ActivatedTrials, int? PaidSubscriptions);

/// <summary>All rows a report needs, for one or more campaigns.</summary>
public record ReportData
{
    public IReadOnlyList<ReportContactRow> Contacts { get; init; } = Array.Empty<ReportContactRow>();
    public IReadOnlyList<ReportOutcomeRow> Outcomes { get; init; } = Array.Empty<ReportOutcomeRow>();

    /// <summary>Failed real emails matched to a rule marked as a hard bounce.</summary>
    public IReadOnlyList<ReportProspectFlagRow> FailedHardBounces { get; init; } = Array.Empty<ReportProspectFlagRow>();

    /// <summary>Contacted prospects whose address was suppressed from the opt-out page or by reply.</summary>
    public IReadOnlyList<ReportProspectFlagRow> OptOutSuppressions { get; init; } = Array.Empty<ReportProspectFlagRow>();

    public IReadOnlyList<ReportAttributionRow> Attributions { get; init; } = Array.Empty<ReportAttributionRow>();
}

/// <summary>One attribution figure: the known total and how many contacted prospects are Unknown.</summary>
public record AttributionFigure(int Known, int UnknownProspects);

/// <summary>The figures of R27.1 for one campaign or a group of campaigns.</summary>
public record ReportFigures
{
    public int Contacted { get; init; }
    public int AcceptedEmails { get; init; }
    public int Bounces { get; init; }
    public int PositiveReplies { get; init; }
    public int Questions { get; init; }
    public int NeutralReplies { get; init; }
    public int NegativeReplies { get; init; }
    public int Replies => PositiveReplies + Questions + NeutralReplies + NegativeReplies;
    public int OptOuts { get; init; }
    public AttributionFigure TrialRegistrations { get; init; } = new(0, 0);
    public AttributionFigure ActivatedTrials { get; init; } = new(0, 0);
    public AttributionFigure PaidSubscriptions { get; init; } = new(0, 0);

    /// <summary>Contacted prospects with any attribution entered.</summary>
    public int AttributionEntered { get; init; }

    /// <summary>Percent with two decimals; null means "Not available" (nobody contacted, R27.6, R27.23).</summary>
    public decimal? ConversionRatePercent { get; init; }

    /// <summary>UTC date of the first real Accepted email; null when nobody was contacted (R27.7, R27.24).</summary>
    public DateOnly? WindowStart { get; init; }
    public DateOnly WindowEnd { get; init; }
}

/// <summary>
/// The pure figure calculation of the email results and the group report (R27.1, R27.4 to R27.9,
/// R27.20 to R27.24). A prospect counts once in whatever set of campaigns is passed in, so the same
/// method gives the campaign figures (one campaign) and the group figures (the included campaigns):
/// contacted, bounces, replies, opt-outs and attribution are all counted per distinct prospect.
/// Attribution only counts for contacted prospects; a prospect with no value for a figure is
/// Unknown, left out of that figure and never counted as zero (R27.4). Conversion = paid ÷
/// contacted, rounded to 2 decimals (away from zero), "Not available" when nobody was contacted.
/// </summary>
public static class OutreachReportCalculator
{
    public static ReportFigures Calculate(ReportData data, IReadOnlyCollection<int> campaignIds, DateOnly reportDate)
    {
        var inScope = campaignIds.ToHashSet();
        var contacts = data.Contacts.Where(row => inScope.Contains(row.CampaignId)).ToList();
        var contacted = contacts.Select(row => row.ProspectId).ToHashSet();

        int DistinctProspects(IEnumerable<int> prospectIds) => prospectIds.Where(contacted.Contains).Distinct().Count();

        var outcomes = data.Outcomes.Where(row => inScope.Contains(row.CampaignId)).ToList();
        int OutcomeProspects(OutcomeType type) => DistinctProspects(outcomes.Where(row => row.OutcomeType == type).Select(row => row.ProspectId));

        var bounced = outcomes
            .Where(row => row.OutcomeType is OutcomeType.HardBounce or OutcomeType.TemporaryDeliveryFailure)
            .Select(row => row.ProspectId)
            .Concat(data.FailedHardBounces.Where(row => inScope.Contains(row.CampaignId)).Select(row => row.ProspectId));

        var optedOut = outcomes.Where(row => row.OutcomeType == OutcomeType.OptOut).Select(row => row.ProspectId)
            .Concat(data.OptOutSuppressions.Where(row => inScope.Contains(row.CampaignId)).Select(row => row.ProspectId));

        // Attribution is per prospect, so a prospect in two included campaigns counts once (R27.22).
        var attributions = data.Attributions
            .Where(row => contacted.Contains(row.ProspectId))
            .GroupBy(row => row.ProspectId)
            .ToDictionary(group => group.Key, group => group.First());

        AttributionFigure Figure(Func<ReportAttributionRow, int?> select)
        {
            var known = 0;
            var unknown = 0;
            foreach (var prospectId in contacted)
            {
                var value = attributions.TryGetValue(prospectId, out var row) ? select(row) : null;
                if (value.HasValue)
                    known += value.Value;
                else
                    unknown++;
            }
            return new AttributionFigure(known, unknown);
        }

        var paid = Figure(row => row.PaidSubscriptions);

        return new ReportFigures
        {
            Contacted = contacted.Count,
            AcceptedEmails = contacts.Sum(row => row.AcceptedEmails),
            Bounces = DistinctProspects(bounced),
            PositiveReplies = OutcomeProspects(OutcomeType.PositiveReply),
            Questions = OutcomeProspects(OutcomeType.Question),
            NeutralReplies = OutcomeProspects(OutcomeType.NeutralReply),
            NegativeReplies = OutcomeProspects(OutcomeType.NegativeReply),
            OptOuts = DistinctProspects(optedOut),
            TrialRegistrations = Figure(row => row.TrialRegistrations),
            ActivatedTrials = Figure(row => row.ActivatedTrials),
            PaidSubscriptions = paid,
            AttributionEntered = attributions.Values.Count(row =>
                row.TrialRegistrations.HasValue || row.ActivatedTrials.HasValue || row.PaidSubscriptions.HasValue),
            ConversionRatePercent = ConversionRate(paid.Known, contacted.Count),
            WindowStart = contacts.Count == 0 ? null : DateOnly.FromDateTime(contacts.Min(row => row.FirstAcceptedAtUtc)),
            WindowEnd = reportDate
        };
    }

    /// <summary>Paid ÷ contacted as a percentage with two decimals; null ("Not available") when contacted is 0.</summary>
    public static decimal? ConversionRate(int paid, int contacted) =>
        contacted == 0 ? null : Math.Round(100m * paid / contacted, 2, MidpointRounding.AwayFromZero);
}
