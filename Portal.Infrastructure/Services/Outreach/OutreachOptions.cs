namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// Bound from the "OutreachOptions" configuration section. Platform ceilings cap every value an
/// Operator can configure, and the operational thresholds of the dispatcher, the opt-out page and
/// (phase D) the inbox reader live here. Holds no secrets.
///
/// List settings default to empty and fall back to built-in defaults through the Get* methods,
/// because the configuration binder appends configured items to non-empty default lists.
/// </summary>
public class OutreachOptions
{
    public const string SectionName = "OutreachOptions";

    /// <summary>Master switch for the dispatcher. Off by default; the dispatcher also stays off when <see cref="Validate"/> reports problems.</summary>
    public bool EnableDispatcher { get; set; }

    public int PollIntervalSeconds { get; set; } = 30;

    /// <summary>Sender accounts processed in parallel per cycle (1 to 50). Each account is always serial.</summary>
    public int MaxParallelAccounts { get; set; } = 3;

    /// <summary>Platform ceiling for a Sender_Account Daily_Cap and a campaign EmailDailyLimit.</summary>
    public int MaxDailyCap { get; set; } = 10;

    public int MaxActiveAccountsPerBusiness { get; set; } = 3;

    public int MaxFollowUpDelayBusinessDays { get; set; } = 30;

    public int MinSpacingSeconds { get; set; } = 120;

    public int MaxSpacingSeconds { get; set; } = 420;

    /// <summary>Maximum SMTP attempts for demonstrably unaccepted failures (1 to 5).</summary>
    public int MaxSmtpAttempts { get; set; } = 3;

    /// <summary>Consecutive failures (excluding permanent recipient failures) that pause a sender.</summary>
    public int FailureThreshold { get; set; } = 3;

    public int UncontactedRetentionDays { get; set; } = 180;

    public int ContactedRetentionDays { get; set; } = 365;

    public string[] FreeMailDomains { get; set; } = Array.Empty<string>();

    public string[] RoleBasedLocalParts { get; set; } = Array.Empty<string>();

    public string[] EligibleLegalStatuses { get; set; } = Array.Empty<string>();

    /// <summary>Base URL of the public opt-out page, overridable per Outreach_Profile.</summary>
    public string OptOutBaseUrl { get; set; } = "https://portal.3inventors.com";

    public int OptOutRateLimitPerMinute { get; set; } = 20;

    /// <summary>
    /// Contact address shown on the neutral page of an invalid opt-out link (R20.11). An invalid link
    /// names no business, so it cannot show a profile's address; every invalid link shows this one.
    /// Empty shows only the "reply to the email" instruction.
    /// </summary>
    public string OptOutContactEmail { get; set; } = string.Empty;

    /// <summary>User id allowed, besides a Super_Admin, to record go-live items. Empty means Super_Admin only.</summary>
    public string FounderUserId { get; set; } = string.Empty;

    public int SenderConnectTimeoutSeconds { get; set; } = 30;

    /// <summary>Sender_Account lease length; long enough for one send with its timeouts.</summary>
    public int LeaseSeconds { get; set; } = 300;

    // --- Phase D (inbox reader) ---

    /// <summary>
    /// Master switch for the inbox reader. Off by default, so no mailbox is ever contacted until it is switched on in
    /// the configuration (R34.8); an approved reply mailbox is read only when this is true.
    /// </summary>
    public bool EnableInboxReader { get; set; }

    /// <summary>The most messages one poll of one mailbox takes; the rest wait for the next poll.</summary>
    public int InboxMaxMessagesPerPoll { get; set; } = 200;

    public int InboxPollSeconds { get; set; } = 120;

    public int InboxFailureThreshold { get; set; } = 5;

    public int OutcomeEscalationHours { get; set; } = 24;

    public int OutcomeDigestMinutes { get; set; } = 60;

    /// <summary>
    /// The Platform_Pause (R36.7). Set by the live settings provider from [dbo].[PlatformConfig];
    /// the provider always overwrites it, so a value in the configuration file has no effect.
    /// </summary>
    public bool IsSendingPaused { get; set; }

    /// <summary>A copy whose list settings can be replaced without touching the original.</summary>
    public OutreachOptions Clone()
    {
        var copy = (OutreachOptions)MemberwiseClone();
        copy.FreeMailDomains = (string[])FreeMailDomains.Clone();
        copy.RoleBasedLocalParts = (string[])RoleBasedLocalParts.Clone();
        copy.EligibleLegalStatuses = (string[])EligibleLegalStatuses.Clone();
        return copy;
    }

    public static readonly string[] DefaultFreeMailDomains =
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "hotmail.co.uk", "live.com",
        "live.co.uk", "msn.com", "yahoo.com", "yahoo.co.uk", "icloud.com", "me.com", "aol.com",
        "gmx.com", "mail.com", "proton.me", "protonmail.com", "zoho.com", "btinternet.com"
    };

    public static readonly string[] DefaultRoleBasedLocalParts =
    {
        "info", "sales", "hello", "contact", "enquiries", "enquiry", "office", "admin", "team",
        "bookings", "events", "studio", "mail"
    };

    /// <summary>Initial eligible legal statuses. PLC and Scottish partnership only after legal confirmation (Open Point 22).</summary>
    public static readonly string[] DefaultEligibleLegalStatuses = { "limited company", "LLP" };

    public IReadOnlyList<string> GetFreeMailDomains() => Normalise(FreeMailDomains, DefaultFreeMailDomains);

    public IReadOnlyList<string> GetRoleBasedLocalParts() => Normalise(RoleBasedLocalParts, DefaultRoleBasedLocalParts);

    public IReadOnlyList<string> GetEligibleLegalStatuses() => Normalise(EligibleLegalStatuses, DefaultEligibleLegalStatuses);

    /// <summary>
    /// Returns one message per missing or invalid setting, naming the key. An empty list means the
    /// options are usable. The dispatcher stays disabled while any problem is reported (R30.5).
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        RequireRange(problems, nameof(PollIntervalSeconds), PollIntervalSeconds, 5, 3600);
        RequireRange(problems, nameof(MaxParallelAccounts), MaxParallelAccounts, 1, 50);
        RequireRange(problems, nameof(MaxDailyCap), MaxDailyCap, 1, 1000);
        RequireRange(problems, nameof(MaxActiveAccountsPerBusiness), MaxActiveAccountsPerBusiness, 1, 100);
        RequireRange(problems, nameof(MaxFollowUpDelayBusinessDays), MaxFollowUpDelayBusinessDays, 1, 365);
        RequireRange(problems, nameof(MinSpacingSeconds), MinSpacingSeconds, 1, 86400);
        RequireRange(problems, nameof(MaxSpacingSeconds), MaxSpacingSeconds, 1, 86400);
        if (MinSpacingSeconds > MaxSpacingSeconds)
            problems.Add($"{nameof(MinSpacingSeconds)} must not be greater than {nameof(MaxSpacingSeconds)}.");
        RequireRange(problems, nameof(MaxSmtpAttempts), MaxSmtpAttempts, 1, 5);
        RequireRange(problems, nameof(FailureThreshold), FailureThreshold, 1, 100);
        RequireRange(problems, nameof(UncontactedRetentionDays), UncontactedRetentionDays, 1, 3650);
        RequireRange(problems, nameof(ContactedRetentionDays), ContactedRetentionDays, 1, 3650);
        RequireRange(problems, nameof(OptOutRateLimitPerMinute), OptOutRateLimitPerMinute, 1, 10000);
        RequireRange(problems, nameof(SenderConnectTimeoutSeconds), SenderConnectTimeoutSeconds, 5, 300);
        RequireRange(problems, nameof(LeaseSeconds), LeaseSeconds, 60, 3600);
        RequireRange(problems, nameof(InboxPollSeconds), InboxPollSeconds, 30, 86400);
        RequireRange(problems, nameof(InboxMaxMessagesPerPoll), InboxMaxMessagesPerPoll, 1, 2000);
        RequireRange(problems, nameof(InboxFailureThreshold), InboxFailureThreshold, 1, 100);
        RequireRange(problems, nameof(OutcomeEscalationHours), OutcomeEscalationHours, 1, 720);
        RequireRange(problems, nameof(OutcomeDigestMinutes), OutcomeDigestMinutes, 5, 1440);

        // A lease shorter than one full attempt could let a second instance claim the same account.
        if (LeaseSeconds < SenderConnectTimeoutSeconds * 4)
            problems.Add($"{nameof(LeaseSeconds)} must be at least four times {nameof(SenderConnectTimeoutSeconds)}.");

        if (!Uri.TryCreate(OptOutBaseUrl, UriKind.Absolute, out var optOutUri) || optOutUri.Scheme != Uri.UriSchemeHttps)
            problems.Add($"{nameof(OptOutBaseUrl)} must be an absolute https URL.");
        if (!string.IsNullOrWhiteSpace(OptOutContactEmail) && !EmailAddressHelper.IsValidFormat(OptOutContactEmail))
            problems.Add($"{nameof(OptOutContactEmail)} must be a valid email address or empty.");

        return problems;
    }

    private static void RequireRange(List<string> problems, string key, int value, int min, int max)
    {
        if (value < min || value > max)
            problems.Add($"{key} must be between {min} and {max} (was {value}).");
    }

    private static IReadOnlyList<string> Normalise(string[]? configured, string[] defaults)
    {
        var source = configured is { Length: > 0 } ? configured : defaults;
        return source
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();
    }
}
