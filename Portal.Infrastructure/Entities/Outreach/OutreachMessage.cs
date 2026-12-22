namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// One outreach email to one prospect (R10 to R19). Schema: [outreach].[OutreachMessage].
/// The Dispatch_Key (BusinessId, ProspectCampaignId, ProspectId, MessageSequence) is unique for
/// non-dry-run rows. Every status UPDATE must include the expected current status in its WHERE
/// clause so terminal states never move back through normal flows.
/// </summary>
public class OutreachMessage
{
    public int Id { get; set; }

    // --- Identity and scope ---

    public int BusinessId { get; set; }

    public int ProspectCampaignId { get; set; }

    public int ProspectId { get; set; }

    /// <summary>1 initial, 2 follow-up.</summary>
    public byte MessageSequence { get; set; }

    public int? SenderAccountId { get; set; }

    public int? OutreachProfileId { get; set; }

    public bool IsDryRun { get; set; }

    // --- Content (final text, no templates or merge fields) ---

    /// <summary>Normalised snapshot of the recipient address.</summary>
    public string RecipientAddress { get; set; } = null!;

    public string Subject { get; set; } = null!;

    public string Body { get; set; } = null!;

    public bool IsManuallyEdited { get; set; }

    /// <summary>SHA-256 hex of subject and body at approval time.</summary>
    public string? ApprovedContentHash { get; set; }

    public string? ApprovedByUserId { get; set; }

    public DateTime? ApprovedAtUtc { get; set; }

    public ApprovalKind? ApprovalKind { get; set; }

    public int? ApprovedPolicyVersion { get; set; }

    /// <summary>Why a Draft was not auto-approved.</summary>
    public string? FailedConditions { get; set; }

    // --- Lifecycle ---

    public OutreachMessageStatus Status { get; set; }

    public string? StatusReason { get; set; }

    public DateTime? QueuedAtUtc { get; set; }

    public DateTime? NextAttemptAtUtc { get; set; }

    public int AttemptCount { get; set; }

    public DateTime? SendingStartedAtUtc { get; set; }

    public DateTime? AcceptedAtUtc { get; set; }

    // --- Delivery record ---

    public string? MessageIdHeader { get; set; }

    /// <summary>Last SMTP response, redacted; the full history is in SendAttempt.</summary>
    public string? SmtpResponseText { get; set; }

    public int? LastDeliveryFailureRuleId { get; set; }

    /// <summary>Quota day in the sender timezone.</summary>
    public DateOnly? LocalSendDate { get; set; }

    public bool HasQuotaReserved { get; set; }

    // --- Opt-out ---

    /// <summary>Random URL-safe token, unique, not signed (R20.2). Never logged.</summary>
    public string OptOutToken { get; set; } = null!;

    // --- Activity link (idempotent ProspectActivity write) ---

    public int? ProspectActivityId { get; set; }

    // --- Follow-up (sequence 2 only) ---

    public FollowUpReviewState? FollowUpReviewState { get; set; }

    public DateOnly? FollowUpDueDate { get; set; }

    public string? FollowUpReviewedByUserId { get; set; }

    public DateTime? FollowUpReviewedAtUtc { get; set; }

    public DateTime? FollowUpApprovalExpiresAtUtc { get; set; }

    // --- Unknown reconciliation ---

    public UnknownResolution? UnknownResolution { get; set; }

    public string? ResolvedByUserId { get; set; }

    public DateTime? ResolvedAtUtc { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    // --- Phase D (migration 240) ---

    /// <summary>An inbound message was matched to this email by its Message-ID (R34.15). Set by the inbox reader only.</summary>
    public bool IsReplyReceived { get; set; }

    public DateTime? ReplyReceivedAtUtc { get; set; }

    /// <summary>An inbound message matched an email in Unknown status: evidence for the Operator, never resolved automatically (R34.25).</summary>
    public bool HasDeliveryEvidence { get; set; }

    /// <summary>SQL Server ROWVERSION for the "edited between load and save" check (R30.3).</summary>
    public byte[] RowVersion { get; set; } = null!;
}
