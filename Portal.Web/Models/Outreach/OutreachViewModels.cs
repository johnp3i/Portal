using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Web.Models.Outreach;

/// <summary>Sender accounts and outreach profiles page (mockup tab 1).</summary>
public class OutreachSendersViewModel
{
    public List<SenderAccountRow> Senders { get; init; } = new();
    public List<OutreachProfileRow> Profiles { get; init; } = new();

    /// <summary>From the Business Profile; null when empty (R4.2).</summary>
    public string? RegistrationNumber { get; init; }

    public bool IsSuperAdmin { get; init; }
    public int MaxDailyCap { get; init; }
}

/// <summary>A sender account as listed. Holds no password or cipher.</summary>
public class SenderAccountRow
{
    public SenderAccountRow(SenderAccount sender)
    {
        Id = sender.Id;
        DisplayName = sender.DisplayName;
        FromAddress = sender.FromAddress;
        HostAndPort = $"{sender.Host}:{sender.Port}";
        SecurityLabel = sender.SecurityMode == SmtpSecurityMode.SslOnConnect ? "SSL on connect" : "STARTTLS";
        DailyCap = sender.DailyCap;
        Window = $"{DaysLabel(sender.SendDaysMask)} {sender.SendWindowStartLocal:HH\\:mm}-{sender.SendWindowEndLocal:HH\\:mm} ({sender.TimeZoneId})";
        Status = sender.Status;
        StatusDetail = sender.Status == SenderAccountStatus.Paused ? sender.PauseReason : sender.StatusDetail;
        LastTestResult = sender.LastTestResult;
        LastTestAtUtc = sender.LastTestAtUtc;
        TimeZoneId = sender.TimeZoneId;
        LastTestAtLocal = ToLocal(sender.LastTestAtUtc, sender.TimeZoneId);
        HasSignature = !string.IsNullOrWhiteSpace(sender.Signature);
    }

    public int Id { get; }
    public string DisplayName { get; }
    public string FromAddress { get; }
    public string HostAndPort { get; }
    public string SecurityLabel { get; }
    public int DailyCap { get; }
    public string Window { get; }
    public SenderAccountStatus Status { get; }
    public string? StatusDetail { get; }
    public string? LastTestResult { get; }
    public DateTime? LastTestAtUtc { get; }
    public bool HasSignature { get; }
    public string TimeZoneId { get; }

    /// <summary>The last test time in the sender's own time zone (the zone of its send window); null when unknown.</summary>
    public DateTime? LastTestAtLocal { get; }

    /// <summary>The stored test message without the "Passed: " or "Failed: " prefix, for the badge tooltip.</summary>
    public string? LastTestDetail => LastTestResult is null ? null
        : LastTestResult.StartsWith("Passed: ", StringComparison.Ordinal) ? LastTestResult[8..]
        : LastTestResult.StartsWith("Failed: ", StringComparison.Ordinal) ? LastTestResult[8..]
        : LastTestResult;

    private static DateTime? ToLocal(DateTime? utc, string timeZoneId)
    {
        if (utc == null)
            return null;
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc), zone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    public bool IsLastTestPassed => LastTestResult?.StartsWith("Passed", StringComparison.Ordinal) == true;

    public string StatusLabel => Status switch
    {
        SenderAccountStatus.PendingApproval => "Pending approval",
        SenderAccountStatus.Active => "Active",
        SenderAccountStatus.Paused => "Paused",
        SenderAccountStatus.Failing => "Failing",
        _ => "Unknown"
    };

    public string StatusPill => Status switch
    {
        SenderAccountStatus.Active => "pill-green",
        SenderAccountStatus.PendingApproval => "pill-amber",
        SenderAccountStatus.Paused => "pill-grey",
        _ => "pill-red"
    };

    /// <summary>"Mon-Fri" for the weekday mask, otherwise the day names.</summary>
    public static string DaysLabel(byte mask)
    {
        if (mask == 0b0011111)
            return "Mon-Fri";
        if (mask == 0b1111111)
            return "Every day";
        var names = new[] { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
        return string.Join(", ", names.Where((_, index) => (mask & (1 << index)) != 0));
    }
}

public record OutreachProfileRow(OutreachProfile Profile, int SenderCount, int CampaignCount, IReadOnlyList<string> MissingForActivation);

public class SaveSenderAccountRequest
{
    public int? Id { get; set; }
    public string? DisplayName { get; set; }
    public string? FromAddress { get; set; }
    public string? ReplyToAddress { get; set; }
    public string? Host { get; set; }
    public int Port { get; set; }
    public byte SecurityMode { get; set; }
    public string? Username { get; set; }

    /// <summary>Empty keeps the stored password. Never echoed back.</summary>
    public string? Password { get; set; }

    public string? TimeZoneId { get; set; }
    public byte SendDaysMask { get; set; }
    public string? WindowStart { get; set; }
    public string? WindowEnd { get; set; }
    public int DailyCap { get; set; }
    public string? Signature { get; set; }
}

public class SaveReplyMailboxRequest
{
    public int SenderAccountId { get; set; }
    public byte Mode { get; set; }
    public string? ImapHost { get; set; }
    public int ImapPort { get; set; }
    public byte SecurityMode { get; set; }
    public string? FolderName { get; set; }
    public string? ReplyAddress { get; set; }
    public string? Username { get; set; }

    /// <summary>Empty keeps the stored password. Never echoed back.</summary>
    public string? Password { get; set; }

    public bool IsBounceAddress { get; set; }
}

public class SaveFailureRuleRequest
{
    public int Id { get; set; }
    public string? ReasonName { get; set; }
    public string? EnhancedStatusCode { get; set; }
    public int? SmtpReplyCode { get; set; }
    public string? ResponseTextPattern { get; set; }
    public byte FailureClass { get; set; }
    public int RetryCount { get; set; }
    public int InitialBackoffSeconds { get; set; }
    public byte Action { get; set; }
    public bool IsHardBounce { get; set; }
    public int Priority { get; set; }
    public bool IsActive { get; set; } = true;
}

public class SetFailureRuleActiveRequest
{
    public int Id { get; set; }
    public bool IsActive { get; set; }
}

public class RetryAllRequest
{
    public int CampaignId { get; set; }
}

public class SetAutoApproveRequest
{
    public int CampaignId { get; set; }
    public bool IsOn { get; set; }
}

public class SenderAccountActionRequest
{
    public int Id { get; set; }
    public string? Reason { get; set; }
}

public class SaveOutreachProfileRequest
{
    public int? Id { get; set; }
    public string? ProfileName { get; set; }
    public string? PlatformName { get; set; }
    public string? ProductUrl { get; set; }
    public string? LegalEntityName { get; set; }
    public string? RegistrationJurisdiction { get; set; }
    public string? RegisteredOfficeAddress { get; set; }
    public string? PrivacyNoticeUrl { get; set; }
    public string? ContactEmail { get; set; }
    public string? OptOutWording { get; set; }
    public string? OptOutBaseUrl { get; set; }
}

/// <summary>Campaign email settings page (mockup tab 3).</summary>
public class CampaignEmailSettingsViewModel
{
    public required Portal.Infrastructure.Entities.Sales.ProspectCampaign Campaign { get; init; }
    public List<SenderAccount> Senders { get; init; } = new();
    public List<OutreachProfile> Profiles { get; init; } = new();
    public required CampaignLimit Limits { get; init; }
    public int EffectiveDailyLimit { get; init; }
    public int? SenderDailyCap { get; init; }

    /// <summary>The Approved policy of the market, or else its latest version; null when none exists.</summary>
    public CompliancePolicy? MarketPolicy { get; init; }

    /// <summary>The markets that can be chosen, plus the campaign's own when it was switched off later.</summary>
    public List<OutreachMarket> Markets { get; init; } = new();

    public List<string> TestMailboxes { get; init; } = new();
    public List<string> ActivationProblems { get; init; } = new();
    public Portal.Infrastructure.Services.Outreach.GoLiveChecklist? Checklist { get; init; }

    /// <summary>True for a Super_Admin or the founder user: shows Record and Clear on items 2 to 4 (R24.4).</summary>
    public bool CanRecordGoLive { get; init; }

    /// <summary>Display names of the users who completed a go-live item, by user id.</summary>
    public Dictionary<string, string> GoLiveUserNames { get; init; } = new();

    public string GoLiveUserName(string? userId) =>
        string.IsNullOrEmpty(userId) ? "—" : GoLiveUserNames.TryGetValue(userId, out var name) ? name : "Unknown user";
    public string? RegistrationNumber { get; init; }
    public int MaxDailyCap { get; init; }
    public int MaxTestMailboxes { get; init; }

    /// <summary>Opt-outs among the prospects this campaign contacted for real; null when it could not be loaded.</summary>
    public Portal.Infrastructure.Repositories.Outreach.CampaignOptOutStats? OptOutStats { get; init; }

    public bool IsEmail => Campaign.OutreachChannel == OutreachChannel.Email;
    public bool IsActivated => Campaign.ActivatedAtUtc.HasValue;

    public string CampaignStatusLabel => Campaign.Status switch { 1 => "Draft", 2 => "Active", 3 => "Closed", _ => "Unknown" };

    public string PolicyStatusLabel => MarketPolicy?.Status switch
    {
        CompliancePolicyStatus.Approved => "Approved",
        CompliancePolicyStatus.Draft => "Draft: real sending blocked",
        CompliancePolicyStatus.Suspended => "Suspended: real sending blocked",
        CompliancePolicyStatus.Superseded => "Superseded: real sending blocked",
        _ => "No policy: real sending blocked"
    };
}

public class SaveCampaignEmailSettingsRequest
{
    public int CampaignId { get; set; }
    public byte Channel { get; set; }
    public int? SenderAccountId { get; set; }
    public int? OutreachProfileId { get; set; }
    public string? MarketCode { get; set; }
    public string? RegionLabel { get; set; }
    public int? WeeklyTarget { get; set; }
}

public class CampaignActionRequest
{
    public int CampaignId { get; set; }
}

/// <summary>The suppression list page (task 18.2, mockup tab 12).</summary>
public class SuppressionListViewModel
{
    public required Portal.Infrastructure.Services.Outreach.SuppressionListPage Result { get; init; }
    public required Portal.Infrastructure.Repositories.Outreach.SuppressionListFilter Filter { get; init; }

    /// <summary>The source group as it appears in the query string ("" for all).</summary>
    public string Source { get; init; } = "";

    /// <summary>"address", "domain" or "" for both.</summary>
    public string KeyType { get; init; } = "";

    /// <summary>Names of the users who added an entry by hand or by recording an outcome.</summary>
    public Dictionary<string, string> UserNames { get; init; } = new();

    /// <summary>Shows the Remove button (R21.12).</summary>
    public bool IsSuperAdmin { get; init; }

    public static string SourceLabel(SuppressionSource source) => source switch
    {
        SuppressionSource.OptOutPage => "OPT-OUT PAGE",
        SuppressionSource.Reply => "OPT-OUT BY REPLY",
        SuppressionSource.HardBounce => "HARD BOUNCE",
        SuppressionSource.Objection => "OBJECTION",
        SuppressionSource.Manual => "MANUAL",
        _ => "OTHER"
    };

    public static string SourcePill(SuppressionSource source) => source switch
    {
        SuppressionSource.OptOutPage or SuppressionSource.Reply => "pill-amber",
        SuppressionSource.HardBounce or SuppressionSource.Objection => "pill-red",
        _ => "pill-grey"
    };

    /// <summary>The prospect status names used on the prospect working list.</summary>
    public static string ProspectStatusLabel(byte? status) => status switch
    {
        1 => "Research",
        2 => "Ready",
        3 => "Contacting",
        4 => "Engaged",
        5 => "Converted",
        6 => "Disqualified",
        _ => ""
    };
}

/// <summary>The Cold Outreach assistant page (task 17.1, mockup tab 2).</summary>
public class AssistantPageViewModel
{
    public required Portal.Infrastructure.Services.Outreach.ColdOutreachAssistantStatus Status { get; init; }
    public required Portal.Infrastructure.Services.Outreach.AssistantOverview Overview { get; init; }
    public List<Portal.Infrastructure.Services.Outreach.CampaignLimitRow> Limits { get; init; } = new();
    public required Portal.Infrastructure.Services.Outreach.AssistantActivityPage Activity { get; init; }

    /// <summary>"settings", "emails" or "" for all, as in the query string.</summary>
    public string Area { get; init; } = "";
    public Dictionary<string, string> UserNames { get; init; } = new();
    public int PlatformCeiling { get; init; }
    public int MaxFollowUpDelay { get; init; }

    public string ActedBy(string? userId) => string.IsNullOrEmpty(userId) || userId == "system"
        ? "System"
        : UserNames.TryGetValue(userId, out var name) ? name : "Unknown user";
}

/// <summary>The follow-up review of one campaign (task 22.1, mockup tab 14).</summary>
public class FollowUpReviewViewModel
{
    public required Portal.Infrastructure.Entities.Sales.ProspectCampaign Campaign { get; init; }
    public required Portal.Infrastructure.Services.Outreach.FollowUpQueueView Queue { get; init; }
    public List<string> TestMailboxes { get; init; } = new();
}

/// <summary>Approve one follow-up; both confirmations are required (R22.11).</summary>
public class FollowUpApproveRequest
{
    public int MessageId { get; set; }
    public string? RowVersion { get; set; }
    public bool IsMailboxSynchronised { get; set; }
    public bool IsOutcomesRecorded { get; set; }
}

/// <summary>Disable the Cold Outreach assistant; the kill switch needs a reason (R25.2).</summary>
public class DisableAssistantRequest
{
    public string? Reason { get; set; }
}

/// <summary>Every limit of the assistant page in one save (R28.15, R28.16).</summary>
public class SaveAssistantLimitsRequest
{
    public List<CampaignLimitItem>? Campaigns { get; set; }
    public List<SenderCapItem>? Senders { get; set; }

    public class CampaignLimitItem
    {
        public int CampaignId { get; set; }
        public int? EmailDailyLimit { get; set; }
        public int? FollowUpDelayBusinessDays { get; set; }
    }

    public class SenderCapItem
    {
        public int SenderId { get; set; }
        public int? DailyCap { get; set; }
    }
}

/// <summary>The Review_Queue of one campaign (task 15.1, mockup tab 7).</summary>
public class ReviewQueueViewModel
{
    public required Portal.Infrastructure.Entities.Sales.ProspectCampaign Campaign { get; init; }
    public required Portal.Infrastructure.Services.Outreach.ReviewQueueView Queue { get; init; }

    /// <summary>Follow-ups Due for review in this campaign, for the First emails / Follow-ups switch.</summary>
    public int FollowUpsDue { get; init; }

    /// <summary>In dry run the email goes to these instead of the prospect.</summary>
    public List<string> TestMailboxes { get; init; } = new();
}

/// <summary>The Delivery problems page (task 18.1, mockup tab 8).</summary>
public class DeliveryProblemsViewModel
{
    public required Portal.Infrastructure.Services.Outreach.DeliveryProblemPage Result { get; init; }
    public required Portal.Infrastructure.Repositories.Outreach.DeliveryProblemFilter Filter { get; init; }

    /// <summary>"failed", "unknown" or "" for both, as it appears in the query string.</summary>
    public string Status { get; init; } = "";

    public static string ClassLabel(DeliveryFailureClass failureClass) => failureClass switch
    {
        DeliveryFailureClass.PermanentRecipient => "Permanent recipient",
        DeliveryFailureClass.PermanentPolicy => "Permanent policy",
        DeliveryFailureClass.Temporary => "Temporary",
        DeliveryFailureClass.Authentication => "Authentication",
        _ => "Other"
    };

    public static string ActionLabel(DeliveryFailureAction action) => action switch
    {
        DeliveryFailureAction.SuppressAddress => "Suppress address",
        DeliveryFailureAction.PauseSender => "Pause sender",
        _ => "None"
    };

    /// <summary>"30 s", "24 hours" and so on; "-" when there is no retry.</summary>
    public static string Backoff(DeliveryFailureRule rule)
    {
        if (rule.RetryCount == 0 || rule.InitialBackoffSeconds <= 0)
            return "-";
        var seconds = rule.InitialBackoffSeconds;
        var text = seconds % 3600 == 0 ? $"{seconds / 3600} hour{(seconds == 3600 ? "" : "s")}"
            : seconds % 60 == 0 ? $"{seconds / 60} min"
            : $"{seconds} s";
        return rule.RetryCount > 1 ? text + ", doubling" : text;
    }

    public static string Codes(DeliveryFailureRule rule) => string.Join(" · ", new[]
    {
        rule.EnhancedStatusCode,
        rule.SmtpReplyCode?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        string.IsNullOrEmpty(rule.ResponseTextPattern) ? null : "text: " + rule.ResponseTextPattern
    }.Where(part => !string.IsNullOrEmpty(part)));
}

/// <summary>Record one outcome on the prospect page (task 16).</summary>
public class RecordOutcomeRequest
{
    public int ProspectId { get; set; }
    public int CampaignId { get; set; }
    public byte OutcomeType { get; set; }
    public string? Note { get; set; }

    /// <summary>The hard bounce reason: an active Permanent recipient rule.</summary>
    public int? DeliveryFailureRuleId { get; set; }
}

/// <summary>Remove one suppression entry; Super_Admin only, with a reason.</summary>
public class RemoveSuppressionRequest
{
    public int Id { get; set; }
    public string? Reason { get; set; }
}

/// <summary>Which version of the public opt-out page is shown (mockup tab 5).</summary>
public enum OptOutPageState
{
    Confirm,
    Done,
    Invalid,
    Error
}

/// <summary>The public opt-out page (R20). Holds no personal data: the recipient address is never shown.</summary>
public class OptOutViewModel
{
    public OptOutPageState State { get; init; }
    public required Portal.Infrastructure.Services.Outreach.OptOutPageInfo Info { get; init; }
    public string? Token { get; init; }
    public string? Nonce { get; init; }

    /// <summary>Shown above the form, for example after an expired nonce.</summary>
    public string? Notice { get; init; }

    /// <summary>Contact for the neutral and error pages.</summary>
    public string? FallbackContactEmail { get; init; }
}

/// <summary>Pause or resume the email of one campaign (the kill switch, R25), with the required reason.</summary>
public class CampaignPauseRequest
{
    public int CampaignId { get; set; }
    public string? Reason { get; set; }
}

/// <summary>The Email log page (R35, mockup tab 11).</summary>
public class EmailLogViewModel
{
    public required Portal.Web.Services.Outreach.EmailLogPageResult Result { get; init; }
    public required Portal.Infrastructure.Repositories.Outreach.EmailLogFilter Filter { get; init; }

    /// <summary>The status group as it appears in the query string ("" for all).</summary>
    public string Status { get; init; } = "";

    /// <summary>"real", "dryrun" or "" for both.</summary>
    public string Type { get; init; } = "";
}

/// <summary>
/// Record or clear a go-live item of a campaign (R24.3, R24.7). The sender items apply to the
/// campaign's current sender, resolved on the server; the client never names a sender.
/// </summary>
public class GoLiveItemRequest
{
    public int CampaignId { get; set; }
    public byte ItemKey { get; set; }
    public string? Note { get; set; }
    public string? Reason { get; set; }
}

public class SaveTestMailboxesRequest
{
    public int CampaignId { get; set; }
    public List<string?>? Addresses { get; set; }
}

/// <summary>Email outreach section of the prospect page (mockup tab 4).</summary>
public class ProspectEmailOutreachViewModel
{
    public int ProspectId { get; init; }
    public required Portal.Infrastructure.Entities.Sales.ProspectCampaign Campaign { get; init; }
    public required Portal.Infrastructure.Services.Outreach.EligibilityResult Eligibility { get; init; }
    public ProspectEligibility? EligibilityRecord { get; init; }
    public string? Email { get; init; }
    public string? ResearchSourceUrl { get; init; }
    public IReadOnlyList<string> EligibleLegalStatuses { get; init; } = Array.Empty<string>();
    public OutreachMessage? Initial { get; init; }
    public OutreachMessage? FollowUp { get; init; }
    public List<string> TestMailboxes { get; init; } = new();

    /// <summary>Only for a Draft: everything that blocks approval now.</summary>
    public Portal.Infrastructure.Services.Outreach.ApprovalCheckResult? ApprovalCheck { get; set; }

    /// <summary>Only for Approved or Queued: why it has not been sent yet, from the dispatcher's own checks (task 14.2a).</summary>
    public Portal.Infrastructure.Services.Outreach.OutreachWaitingStatus? Waiting { get; set; }

    /// <summary>The composer output, exactly what is sent; null when an element is missing.</summary>
    public Portal.Infrastructure.Services.Outreach.ComposedOutreachMessage? Preview { get; set; }
    public IReadOnlyList<string> PreviewMissing { get; set; } = Array.Empty<string>();
    public string? FromLine { get; set; }

    /// <summary>Recorded outcomes of the prospect, newest first (task 16).</summary>
    public List<OutcomeRecord> Outcomes { get; set; } = new();

    /// <summary>The active Permanent recipient rules a hard bounce is recorded with (R33.16).</summary>
    public List<DeliveryFailureRule> HardBounceReasons { get; set; } = new();

    /// <summary>True when a real email of this campaign was accepted, so bounces can be recorded.</summary>
    public bool HasSentEmail { get; set; }

    /// <summary>Names of the users who recorded an outcome.</summary>
    public Dictionary<string, string> OutcomeUserNames { get; set; } = new();

    /// <summary>True when the Results card can be shown: the attribution loaded (task 23.3, mockup tab 16 B).</summary>
    public bool IsAttributionLoaded { get; set; }

    /// <summary>The trials and paid subscriptions entered for the prospect; null when nothing was entered yet.</summary>
    public ProspectAttribution? Attribution { get; set; }

    /// <summary>Who saved the attribution last.</summary>
    public string? AttributionSavedBy { get; set; }

    /// <summary>An attribution count for an input: blank when Unknown.</summary>
    public static string Count(int? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    public bool IsEditable => Initial?.Status is OutreachMessageStatus.Draft or OutreachMessageStatus.Approved or OutreachMessageStatus.Queued;

    public static string OutcomePill(OutcomeType type) => type switch
    {
        OutcomeType.PositiveReply => "pill-green",
        OutcomeType.Question or OutcomeType.NeutralReply => "pill-blue",
        OutcomeType.NegativeReply or OutcomeType.OptOut or OutcomeType.HardBounce => "pill-red",
        OutcomeType.TemporaryDeliveryFailure => "pill-amber",
        _ => "pill-grey"
    };

    public static string StatusLabel(OutreachMessageStatus status) => status switch
    {
        OutreachMessageStatus.Draft => "Draft",
        OutreachMessageStatus.Approved => "Approved",
        OutreachMessageStatus.Queued => "Queued",
        OutreachMessageStatus.Sending => "Sending",
        OutreachMessageStatus.Accepted => "Accepted by the mail server",
        OutreachMessageStatus.Failed => "Failed",
        OutreachMessageStatus.Unknown => "Unknown",
        OutreachMessageStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    public static string StatusPill(OutreachMessageStatus status) => status switch
    {
        OutreachMessageStatus.Accepted => "pill-green",
        OutreachMessageStatus.Approved or OutreachMessageStatus.Queued or OutreachMessageStatus.Sending => "pill-blue",
        OutreachMessageStatus.Failed => "pill-red",
        OutreachMessageStatus.Unknown => "pill-amber",
        _ => "pill-grey"
    };

    public static string FollowUpLabel(FollowUpReviewState? state) => state switch
    {
        FollowUpReviewState.NotDue => "Not due",
        FollowUpReviewState.DueForReview => "Due for review",
        FollowUpReviewState.ReviewApproved => "Review approved",
        _ => "None"
    };
}

public class OutreachMessageActionRequest
{
    public int MessageId { get; set; }
    public string? RowVersion { get; set; }
    public string? Reason { get; set; }
    public string? Subject { get; set; }
    public string? Body { get; set; }
    public string? Address { get; set; }
    public byte Resolution { get; set; }
}

public class ProspectEligibilityRequest
{
    public int ProspectId { get; set; }
    public string? CorporateLegalStatus { get; set; }
    public string? EvidenceUrl { get; set; }
    public string? VerifiedPageUrl { get; set; }
}
