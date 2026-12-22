namespace Portal.Infrastructure.Entities.Outreach;

// Phase D, the reply mailbox and the inbox reader (R34, migration 240). Schema: [outreach].

// The enums ReplyMailboxMode, ReplyMailboxStatus, InboundClassification and InboundMatchKind are in OutreachEnums.cs.

/// <summary>
/// The reply mailbox of one sender account (R34.1 to R34.7). For "Same as the sender" the username and
/// password come from the sender account, so there is one stored secret; for "Separate mailbox" the
/// password is stored encrypted and write-only under its own protector purpose.
/// </summary>
public class ReplyMailbox
{
    public int Id { get; set; }
    public int BusinessId { get; set; }
    public int SenderAccountId { get; set; }
    public ReplyMailboxMode Mode { get; set; }
    public string? ImapHost { get; set; }
    public int? ImapPort { get; set; }
    public SmtpSecurityMode? SecurityMode { get; set; }

    /// <summary>Separate mailbox only.</summary>
    public string? Username { get; set; }

    /// <summary>Separate mailbox only. Data Protection ciphertext; never returned to a page or written to a log.</summary>
    public string? PasswordCipher { get; set; }

    /// <summary>Separate mailbox only: the Reply-To address of every email of the sender (R34.4).</summary>
    public string? ReplyAddress { get; set; }

    /// <summary>Also use the reply address as the envelope sender, so bounces come back to it (R34.5).</summary>
    public bool IsBounceAddress { get; set; }

    public string FolderName { get; set; } = "INBOX";
    public ReplyMailboxStatus Status { get; set; }
    public string? ApprovedByUserId { get; set; }
    public DateTime? ApprovedAtUtc { get; set; }

    /// <summary>The reader's cursor: UID validity of the folder and the highest UID processed for it.</summary>
    public long? LastUidValidity { get; set; }
    public long? LastProcessedUid { get; set; }

    public DateTime? LastReadAtUtc { get; set; }
    public string? LastTestResult { get; set; }
    public DateTime? LastTestAtUtc { get; set; }
    public int ConsecutiveFailureCount { get; set; }
    public string? LastError { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>
/// What the inbox reader looked at (R34.9, R34.17): identifiers, the sender address, the classification
/// and a short piece of evidence. Never a body or an attachment.
/// </summary>
public class InboundMessage
{
    public int Id { get; set; }
    public int BusinessId { get; set; }
    public int ReplyMailboxId { get; set; }
    public string FolderName { get; set; } = null!;
    public long UidValidity { get; set; }
    public long Uid { get; set; }
    public string? InboundMessageIdHeader { get; set; }
    public DateTime ReceivedAtUtc { get; set; }
    public string? FromAddress { get; set; }
    public InboundClassification Classification { get; set; }
    public InboundMatchKind MatchKind { get; set; }
    public int? OutreachMessageId { get; set; }
    public int? OutcomeRecordId { get; set; }

    /// <summary>A status code or a header name, at most 200 characters.</summary>
    public string? Evidence { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>An Operator designated to confirm or reject automatic outcomes (R34.22).</summary>
public class OutcomeReviewer
{
    public int Id { get; set; }
    public int BusinessId { get; set; }
    public string UserId { get; set; } = null!;
    public string AddedByUserId { get; set; } = null!;
    public DateTime CreatedAtUtc { get; set; }
}
