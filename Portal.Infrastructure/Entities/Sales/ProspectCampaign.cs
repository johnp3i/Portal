namespace Portal.Infrastructure.Entities.Sales;

/// <summary>
/// A named prospecting push for one product, with a weekly cold-call target and a date range.
/// Contains prospects being researched/approached before they enter the lead pipeline.
/// Schema: [sales].[ProspectCampaign]
/// </summary>
public class ProspectCampaign
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public string Name { get; set; } = null!;

    /// <summary>Optional FK to [sales].[Product] (SalesProduct) — the product this campaign promotes.</summary>
    public int? SalesProductId { get; set; }

    public string? Description { get; set; }

    public string? Market { get; set; }

    public DateOnly? StartDate { get; set; }

    public DateOnly? EndDate { get; set; }

    public int WeeklyCallTarget { get; set; }

    public string? OwnerUserId { get; set; }

    /// <summary>1 Draft, 2 Active, 3 Closed.</summary>
    public byte Status { get; set; }

    public string? Notes { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    // --- Cold email outreach (migration 236). Existing campaigns are Call campaigns. ---

    public Outreach.OutreachChannel OutreachChannel { get; set; } = Outreach.OutreachChannel.Call;

    /// <summary>FK to [outreach].[SenderAccount]. Required for Email campaigns.</summary>
    public int? SenderAccountId { get; set; }

    /// <summary>FK to [outreach].[OutreachProfile].</summary>
    public int? OutreachProfileId { get; set; }

    /// <summary>Code of a market in [outreach].[Market]. <see cref="Market"/> keeps the market name for older code.</summary>
    public string? MarketCode { get; set; }

    public string? RegionLabel { get; set; }

    /// <summary>Fixed at 1 in code and validation.</summary>
    public byte MaxFollowUps { get; set; } = 1;

    public bool IsDryRun { get; set; }

    /// <summary>Campaign kill switch; does not change <see cref="Status"/>.</summary>
    public bool IsOutreachPaused { get; set; }

    public bool IsAutoApprove { get; set; }

    public string? ActivatedByUserId { get; set; }

    public DateTime? ActivatedAtUtc { get; set; }

    // Navigation properties
    public Business Business { get; set; } = null!;

    public SalesProduct? SalesProduct { get; set; }

    public ICollection<Prospect> Prospects { get; set; } = new List<Prospect>();
}
