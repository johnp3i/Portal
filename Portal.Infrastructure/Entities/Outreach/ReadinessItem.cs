namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// A recorded go-live item (R24). Schema: [outreach].[ReadinessItem].
/// Sender scope: MailAuthentication, OptOutTested, DkimHeaderVerification (non-gating).
/// Campaign scope: DryRunPassed. "Compliance policy approved" is computed and never stored.
/// </summary>
public class ReadinessItem
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public ReadinessScope ScopeType { get; set; }

    public int? SenderAccountId { get; set; }

    public int? ProspectCampaignId { get; set; }

    public ReadinessItemKey ItemKey { get; set; }

    public bool IsCompleted { get; set; }

    public string? CompletedByUserId { get; set; }

    public DateTime? CompletedAtUtc { get; set; }

    public string? Note { get; set; }

    /// <summary>NULL when cleared automatically by a settings change.</summary>
    public string? ClearedByUserId { get; set; }

    public DateTime? ClearedAtUtc { get; set; }

    public string? ClearReason { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
