namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// Messages used per campaign per local day (R14). Schema: [outreach].[CampaignDailyQuota].
/// Unique (ProspectCampaignId, LocalDate).
/// </summary>
public class CampaignDailyQuota
{
    public int Id { get; set; }

    public int ProspectCampaignId { get; set; }

    /// <summary>Day in the sender timezone.</summary>
    public DateOnly LocalDate { get; set; }

    public int UsedCount { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
