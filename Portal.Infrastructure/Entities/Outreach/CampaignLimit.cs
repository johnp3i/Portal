namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// Campaign_Limits of one outreach campaign (R14, R28). Schema: [outreach].[CampaignLimit].
/// One row per campaign; the Effective_Daily_Limit is the lowest of this limit, the sender
/// Daily_Cap and the platform ceiling.
/// </summary>
public class CampaignLimit
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public int ProspectCampaignId { get; set; }

    public int EmailDailyLimit { get; set; }

    public int FollowUpDelayBusinessDays { get; set; }

    public string? UpdatedByUserId { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
