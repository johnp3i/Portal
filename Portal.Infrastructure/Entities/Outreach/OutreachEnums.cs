namespace Portal.Infrastructure.Entities.Outreach;

// Status and type codes of the [outreach] schema. Stored as TINYINT, so every enum is byte-based
// and the numeric values are part of the database contract: never renumber an existing member.

/// <summary>Lifecycle of one outreach email. See the state diagram in the design.</summary>
public enum OutreachMessageStatus : byte
{
    Draft = 1,
    Approved = 2,
    Queued = 3,
    Sending = 4,
    Accepted = 5,
    Failed = 6,
    Unknown = 7,
    Cancelled = 8
}

/// <summary>Campaign channel on [sales].[ProspectCampaign].</summary>
public enum OutreachChannel : byte
{
    Call = 1,
    Email = 2
}

public enum SenderAccountStatus : byte
{
    PendingApproval = 1,
    Active = 2,
    Paused = 3,
    Failing = 4
}

/// <summary>Only encrypted modes exist; there is no plain-text or automatic fallback.</summary>
public enum SmtpSecurityMode : byte
{
    SslOnConnect = 1,
    StartTls = 2
}

public enum CompliancePolicyStatus : byte
{
    Draft = 1,
    Approved = 2,
    Suspended = 3,
    Superseded = 4
}

public enum ApprovalKind : byte
{
    Manual = 1,
    Auto = 2
}

public enum FollowUpReviewState : byte
{
    NotDue = 1,
    DueForReview = 2,
    ReviewApproved = 3
}

public enum UnknownResolution : byte
{
    ConfirmedSent = 1,
    ConfirmedNotSent = 2
}

/// <summary>How far an SMTP attempt got. Anything at or after Data without acceptance is ambiguous.</summary>
public enum SendStep : byte
{
    Connect = 1,
    Authenticate = 2,
    Sender = 3,
    Recipient = 4,
    Data = 5,
    Accepted = 6
}

public enum SendDecision : byte
{
    Accepted = 1,
    RetryScheduled = 2,
    Failed = 3,
    Unknown = 4
}

public enum DeliveryFailureClass : byte
{
    PermanentRecipient = 1,
    PermanentPolicy = 2,
    Temporary = 3,
    Authentication = 4
}

public enum DeliveryFailureAction : byte
{
    None = 0,
    SuppressAddress = 1,
    PauseSender = 2
}

/// <summary>[outreach].[CampaignNoteCategoryType] (migration 239).</summary>
public enum CampaignNoteCategory : byte
{
    Objections = 1,
    ReplyPatterns = 2,
    OnboardingFriction = 3,
    SupportRequests = 4
}

public enum SuppressionKeyType : byte
{
    Address = 1,
    Domain = 2
}

public enum SuppressionSource : byte
{
    OptOutPage = 1,
    Reply = 2,
    HardBounce = 3,
    Objection = 4,
    Manual = 5
}

public enum OutcomeType : byte
{
    PositiveReply = 1,
    Question = 2,
    NeutralReply = 3,
    NegativeReply = 4,
    OptOut = 5,
    HardBounce = 6,
    TemporaryDeliveryFailure = 7,
    OutOfOffice = 8,
    NoResponseObserved = 9
}

public enum OutcomeReviewStatus : byte
{
    NotRequired = 0,
    Pending = 1,
    Confirmed = 2,
    Rejected = 3
}

public enum ReadinessScope : byte
{
    Sender = 1,
    Campaign = 2
}

/// <summary>
/// Recorded go-live items. Item "compliance policy approved" is computed and never stored.
/// DkimHeaderVerification is a non-gating note.
/// </summary>
public enum ReadinessItemKey : byte
{
    MailAuthentication = 1,
    OptOutTested = 2,
    DryRunPassed = 3,
    DkimHeaderVerification = 101
}

// --- Phase D (inbox reader) ---

public enum ReplyMailboxMode : byte
{
    None = 0,
    SameAsSender = 1,
    Separate = 2
}

public enum ReplyMailboxStatus : byte
{
    PendingApproval = 1,
    Approved = 2,
    Failing = 3
}

public enum InboundClassification : byte
{
    Reply = 1,
    FailedDsn = 2,
    DelayedDsn = 3,
    AutoReply = 4,
    Unmatched = 5
}

public enum InboundMatchKind : byte
{
    None = 0,
    MessageId = 1,
    AddressOrDomain = 2
}

/// <summary>Two-letter market codes stored in [sales].[ProspectCampaign].[MarketCode].</summary>
public static class OutreachMarkets
{
    public const string UnitedKingdom = "UK";
    public const string UnitedStates = "US";
    public const string France = "FR";

    public static readonly string[] All = { UnitedKingdom, UnitedStates, France };

    public static bool IsValid(string? code) => code is not null && All.Contains(code);
}
