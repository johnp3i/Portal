using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Models.Outreach;

/// <summary>The First emails / Follow-ups switch at the top of both review pages (mockup tab 14).</summary>
public sealed record ReviewModeSwitch(int CampaignId, int FirstEmails, int FollowUpsDue, bool IsFollowUps);

/// <summary>Which count an entry shows.</summary>
public enum OutreachNavCount
{
    None,
    Review,
    Unknown,
    Outcomes
}

/// <summary>One entry of the email outreach navigation (side menu group and page strip).</summary>
public sealed record OutreachNavEntry(string Key, string Label, string StripLabel, string Url, string Icon,
    IReadOnlyList<string> Actions, OutreachNavCount CountKind)
{
    /// <summary>Delivery problems uses the amber colour, review the blue one.</summary>
    public bool IsWarning => CountKind == OutreachNavCount.Unknown;

    public bool IsActive(string controller, string action) =>
        controller.Equals("Outreach", StringComparison.OrdinalIgnoreCase)
        && Actions.Any(candidate => candidate.Equals(action, StringComparison.OrdinalIgnoreCase));

    public int Count(OutreachNavigationCounts? counts) => counts == null ? 0 : CountKind switch
    {
        OutreachNavCount.Review => counts.ReviewTotal,
        OutreachNavCount.Unknown => counts.UnknownCount,
        OutreachNavCount.Outcomes => counts.PendingOutcomeReviews,
        _ => 0
    };
}

/// <summary>
/// The nine email outreach entries, in one fixed order (mockup tab 15, option A1; Evaluation
/// groups added by task 23.3, Data requests by 25.1, Outcome review by 27.3). The side menu and
/// the strip at the top of every outreach page both read this list.
/// </summary>
public static class OutreachNavigation
{
    public const string ReviewKey = "review";
    public const string DeliveryKey = "delivery";
    public const string LogKey = "log";
    public const string SuppressionKey = "suppression";
    public const string LimitsKey = "limits";
    public const string SendersKey = "senders";
    public const string GroupsKey = "groups";
    public const string DataKey = "data";
    public const string OutcomesKey = "outcomes";

    private const string Svg = "<svg width=\"16\" height=\"16\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" viewBox=\"0 0 24 24\">";

    public static readonly IReadOnlyList<OutreachNavEntry> Entries = new[]
    {
        new OutreachNavEntry(ReviewKey, "Review emails", "Review emails", "/Outreach/ReviewEmails",
            Svg + "<path d=\"M4 4h16v12H5.2L4 17.2z\"/><path d=\"m8 10 2.5 2.5L16 7\"/></svg>",
            new[] { "ReviewEmails", "Review", "ReviewFollowUps" }, OutreachNavCount.Review),
        new OutreachNavEntry(DeliveryKey, "Delivery Problems", "Delivery problems", "/Outreach/DeliveryProblems",
            Svg + "<path d=\"M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z\"/><path d=\"M12 9v4\"/><path d=\"M12 17h.01\"/></svg>",
            new[] { "DeliveryProblems", "FailureRules" }, OutreachNavCount.Unknown),
        new OutreachNavEntry(LogKey, "Email Log", "Email log", "/Outreach/EmailLog",
            Svg + "<rect x=\"2\" y=\"4\" width=\"20\" height=\"16\" rx=\"2\"/><path d=\"m22 7-10 6L2 7\"/></svg>",
            new[] { "EmailLog" }, OutreachNavCount.None),
        new OutreachNavEntry(SuppressionKey, "Suppression List", "Suppression list", "/Outreach/Suppressions",
            Svg + "<circle cx=\"12\" cy=\"12\" r=\"9\"/><path d=\"M5.7 5.7l12.6 12.6\"/></svg>",
            new[] { "Suppressions" }, OutreachNavCount.None),
        new OutreachNavEntry(LimitsKey, "Limits & Activity", "Limits & activity", "/Outreach/Assistant",
            Svg + "<path d=\"M4 21v-7\"/><path d=\"M4 10V3\"/><path d=\"M12 21v-9\"/><path d=\"M12 8V3\"/><path d=\"M20 21v-5\"/><path d=\"M20 12V3\"/><path d=\"M1 14h6\"/><path d=\"M9 8h6\"/><path d=\"M17 16h6\"/></svg>",
            new[] { "Assistant" }, OutreachNavCount.None),
        new OutreachNavEntry(SendersKey, "Sender Accounts", "Sender accounts", "/Outreach/Senders",
            Svg + "<circle cx=\"12\" cy=\"12\" r=\"4\"/><path d=\"M16 8v5a3 3 0 0 0 6 0v-1a10 10 0 1 0-4 8\"/></svg>",
            new[] { "Senders" }, OutreachNavCount.None),
        new OutreachNavEntry(GroupsKey, "Evaluation Groups", "Evaluation groups", "/Outreach/EvaluationGroups",
            Svg + "<path d=\"M3 3v18h18\"/><path d=\"M7 15l4-4 3 3 5-6\"/></svg>",
            new[] { "EvaluationGroups", "EvaluationGroup", "EvaluationGroupEdit" }, OutreachNavCount.None),
        new OutreachNavEntry(DataKey, "Data Requests", "Data requests", "/Outreach/DataRequests",
            Svg + "<path d=\"M12 3l8 3v6c0 4.5-3.2 8-8 9-4.8-1-8-4.5-8-9V6z\"/><path d=\"M9 12l2 2 4-4\"/></svg>",
            new[] { "DataRequests" }, OutreachNavCount.None),
        new OutreachNavEntry(OutcomesKey, "Outcome Review", "Outcome review", "/Outreach/OutcomeReview",
            Svg + "<path d=\"M9 11l3 3L22 4\"/><path d=\"M21 12v7a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11\"/></svg>",
            new[] { "OutcomeReview" }, OutreachNavCount.Outcomes)
    };
}
