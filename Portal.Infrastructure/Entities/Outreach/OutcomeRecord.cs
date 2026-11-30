namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// A recorded outcome for a prospect (R22), entered by an Operator or, in phase D, recorded
/// automatically by the Inbox_Reader and reviewed afterwards (R34). Schema: [outreach].[OutcomeRecord].
/// </summary>
public class OutcomeRecord
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public int ProspectId { get; set; }

    public int ProspectCampaignId { get; set; }

    public int? OutreachMessageId { get; set; }

    public OutcomeType OutcomeType { get; set; }

    /// <summary>Selected reason for a hard bounce (R33.16).</summary>
    public int? DeliveryFailureRuleId { get; set; }

    public string? Note { get; set; }

    /// <summary>NULL when recorded by the Inbox_Reader.</summary>
    public string? RecordedByUserId { get; set; }

    public DateTime RecordedAtUtc { get; set; }

    public bool IsAutoRecorded { get; set; }

    public OutcomeReviewStatus ReviewStatus { get; set; }

    public string? ReviewedByUserId { get; set; }

    public DateTime? ReviewedAtUtc { get; set; }

    public string? ReviewReason { get; set; }

    /// <summary>Phase D; the foreign key is added by migration 239.</summary>
    public int? InboundMessageId { get; set; }

    public DateTime? LastReminderAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
