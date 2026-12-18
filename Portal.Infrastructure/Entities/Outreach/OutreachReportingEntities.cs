namespace Portal.Infrastructure.Entities.Outreach;

// Phase B reporting (R27, migration 239). Schema: [outreach].

/// <summary>Trials and paid subscriptions entered for one prospect. NULL means Unknown (R27.4); 0 means none.</summary>
public class ProspectAttribution
{
    public int Id { get; set; }
    public int BusinessId { get; set; }
    public int ProspectId { get; set; }
    public int? TrialRegistrations { get; set; }
    public int? ActivatedTrials { get; set; }
    public int? PaidSubscriptions { get; set; }
    public string? Note { get; set; }
    public string RecordedByUserId { get; set; } = null!;
    public DateTime RecordedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>Something learned from a campaign, by category (R27.10).</summary>
public class CampaignNote
{
    public int Id { get; set; }
    public int BusinessId { get; set; }
    public int ProspectCampaignId { get; set; }
    public CampaignNoteCategory Category { get; set; }
    public string NoteText { get; set; } = null!;
    public string CreatedByUserId { get; set; } = null!;
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>Campaigns of one market judged together (R27.13, R27.14).</summary>
public class EvaluationGroup
{
    public int Id { get; set; }
    public int BusinessId { get; set; }
    public string Name { get; set; } = null!;
    public string MarketCode { get; set; } = null!;
    public string? RegionLabel { get; set; }
    public string CreatedByUserId { get; set; } = null!;
    public string? UpdatedByUserId { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>A campaign in an evaluation group: included, or excluded with a reason (R27.16 to R27.18).</summary>
public class EvaluationGroupCampaign
{
    public int Id { get; set; }
    public int EvaluationGroupId { get; set; }
    public int ProspectCampaignId { get; set; }
    public bool IsIncluded { get; set; }
    public string? ExclusionNote { get; set; }
    public string UpdatedByUserId { get; set; } = null!;
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
