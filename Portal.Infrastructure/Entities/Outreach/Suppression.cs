namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// An address or domain that must never be contacted again by the business (R21).
/// Schema: [outreach].[Suppression]. Unique (BusinessId, KeyType, KeyValue); KeyValue is normalised.
/// Domain entries match exactly that domain, not its subdomains.
/// </summary>
public class Suppression
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public SuppressionKeyType KeyType { get; set; }

    public string KeyValue { get; set; } = null!;

    public string? Reason { get; set; }

    public SuppressionSource Source { get; set; }

    /// <summary>
    /// Set when an outcome created the entry, so rejecting an automatic outcome removes only its
    /// own entry and never one that existed before (R34).
    /// </summary>
    public int? OutcomeRecordId { get; set; }

    /// <summary>NULL for the public opt-out page and the dispatcher.</summary>
    public string? CreatedByUserId { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
