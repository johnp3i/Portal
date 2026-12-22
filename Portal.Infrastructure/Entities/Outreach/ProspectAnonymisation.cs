namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// Records that a prospect was anonymised in place (R26.3, migration 244). The prospect, message,
/// outcome and attribution rows stay as anonymous statistical facts; this row says why and by whom.
/// Schema: [outreach].[ProspectAnonymisation], one row per prospect.
/// </summary>
public class ProspectAnonymisation
{
    public int Id { get; set; }
    public int BusinessId { get; set; }
    public int ProspectId { get; set; }
    public AnonymisationReason Reason { get; set; }

    /// <summary>True when the person is no longer identifiable; false when only the research data was cleared (R26.15).</summary>
    public bool IsIdentityRemoved { get; set; }

    /// <summary>The user who did it; null when the daily retention job did.</summary>
    public string? ActedByUserId { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
