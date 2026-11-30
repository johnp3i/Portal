namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// A Dry_Run recipient of a campaign (R23), 1 to 5 per campaign.
/// Schema: [outreach].[CampaignTestMailbox]. The address is stored normalised.
/// </summary>
public class CampaignTestMailbox
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public int ProspectCampaignId { get; set; }

    public string EmailAddress { get; set; } = null!;

    public string? CreatedByUserId { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
