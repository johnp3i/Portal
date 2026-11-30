namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// Append-only audit trail of the outreach module (approvals, grants, go-live items, suppression
/// removal, rule and limit changes, exports). Schema: [outreach].[AuditEntry].
/// BusinessId is NULL for platform-wide changes such as Delivery_Failure_Rules.
/// Never holds secrets or message bodies.
/// </summary>
public class AuditEntry
{
    public int Id { get; set; }

    public int? BusinessId { get; set; }

    public string EntityType { get; set; } = null!;

    public int? EntityId { get; set; }

    public string ActionType { get; set; } = null!;

    public string? ActedByUserId { get; set; }

    public string? ContentHash { get; set; }

    public string? Detail { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
