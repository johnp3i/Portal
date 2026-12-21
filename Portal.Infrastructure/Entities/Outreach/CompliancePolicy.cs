namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// Versioned compliance policy per business and market (R32). Schema: [outreach].[CompliancePolicy].
/// At most one Approved version per (BusinessId, MarketCode), enforced by a filtered unique index.
/// </summary>
public class CompliancePolicy
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    /// <summary>Two-letter code of a market in [outreach].[Market] (see <see cref="OutreachMarket"/>).</summary>
    public string MarketCode { get; set; } = null!;

    public int VersionNumber { get; set; }

    public CompliancePolicyStatus Status { get; set; }

    public string? ApprovedByUserId { get; set; }

    public DateTime? ApprovedAtUtc { get; set; }

    public string? DocumentRefs { get; set; }

    public string? Note { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
