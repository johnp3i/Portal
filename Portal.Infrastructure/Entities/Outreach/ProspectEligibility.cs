namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// Outreach eligibility data of one prospect (R7, R8), kept out of the shared [sales].[Prospect]
/// table. Schema: [outreach].[ProspectEligibility]. One row per prospect.
/// </summary>
public class ProspectEligibility
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public int ProspectId { get; set; }

    /// <summary>For example "limited company" or "LLP" (UK corporate subscriber evidence).</summary>
    public string? CorporateLegalStatus { get; set; }

    public string? EligibilityEvidenceUrl { get; set; }

    public bool IsEmailVerified { get; set; }

    public string? VerifiedByUserId { get; set; }

    public DateTime? VerifiedAtUtc { get; set; }

    public string? VerifiedPageUrl { get; set; }

    public bool IsRetentionHold { get; set; }

    public string? DomainOverrideReason { get; set; }

    public string? DomainOverrideByUserId { get; set; }

    public DateTime? DomainOverrideAtUtc { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
