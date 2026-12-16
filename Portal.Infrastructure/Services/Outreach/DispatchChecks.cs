using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Stable names of the dispatcher re-checks, recorded on the message (R6.6, R15.2, R15.3).</summary>
public static class DispatchCheckNames
{
    public const string Entitlement = "Business entitled";
    public const string AssistantEnabled = "Cold Outreach assistant enabled";
    public const string EmailCampaign = "Email campaign";
    public const string CampaignActive = "Campaign active";
    public const string CampaignClosed = "Campaign not closed";
    public const string CampaignStarted = "Campaign started";
    public const string CampaignNotEnded = "Campaign not ended";
    public const string CampaignNotPaused = "Campaign not paused";
    public const string CampaignActivated = "Campaign activated for email";
    public const string DryRunConsistent = "Dry-run mode unchanged";
    public const string SenderActive = "Sender account active and approved";
    public const string SenderUnchanged = "Sender account unchanged";
    public const string PlatformHostPermitted = "Platform mail host permitted";
    public const string PolicyApproved = "Compliance policy approved";
    public const string GoLiveComplete = "Go-live checklist complete";
    public const string ApprovalPresent = "Approval present";
    public const string ContentUnchanged = "Content unchanged since approval";
    public const string RecipientUnchanged = "Recipient unchanged";
    public const string NotSuppressed = "Not suppressed";
    public const string ProspectOpen = "Prospect not converted or disqualified";
    public const string ProspectEligible = "Prospect eligible";
    public const string FollowUpApproved = "Follow-up review approved and not expired";
    public const string NoUnknownMessage = "No unresolved unknown message";
    public const string TestMailbox = "Test mailbox configured";
}

public record DispatchCheckFailure(string Name, bool IsPermanent, string? Detail = null);

/// <summary>Everything the claim re-checks need, loaded from current stored state (pure input).</summary>
public record DispatchCheckInput
{
    public required OutreachMessage Message { get; init; }
    public Prospect? Prospect { get; init; }
    public required EligibilityInput Eligibility { get; init; }
    public ProspectCampaign? Campaign { get; init; }
    public SenderAccount? Sender { get; init; }
    public OutreachProfile? Profile { get; init; }
    public string? CompanyRegistrationNumber { get; init; }
    public required string OptOutBaseUrl { get; init; }

    public bool IsEntitled { get; init; }
    public bool IsAssistantEnabled { get; init; }
    public bool IsPolicyApproved { get; init; }
    public bool IsGoLiveComplete { get; init; }

    /// <summary>False only for a sender on the platform SMTP host whose grant no longer allows it (R1.17).</summary>
    public bool IsPlatformHostPermitted { get; init; } = true;

    public bool HasUnknownForProspect { get; init; }
    public int TestMailboxCount { get; init; }

    /// <summary>Today in the sender's timezone, for the campaign dates.</summary>
    public required DateOnly LocalToday { get; init; }
    public required DateTime NowUtc { get; init; }
}

/// <summary>
/// The decision of the claim re-checks. <see cref="MissingElements"/> lists the Signature, footer,
/// research source or opt-out values that are gone: the approval is revoked and the message goes
/// back to Draft (R15.9). Otherwise a permanent failure cancels the message and a temporary one
/// leaves it Queued; any permanent failure wins (R15.4).
/// </summary>
public record DispatchCheckResult(IReadOnlyList<DispatchCheckFailure> Failures, IReadOnlyList<string> MissingElements, bool IsContentChanged)
{
    public bool CanSend => Failures.Count == 0 && MissingElements.Count == 0;

    public bool IsPermanent => Failures.Any(failure => failure.IsPermanent);

    /// <summary>Every failed check name, for the message record (R6.6, R15.4).</summary>
    public string Describe()
    {
        var parts = Failures.Select(failure => failure.Detail == null ? failure.Name : $"{failure.Name} ({failure.Detail})").ToList();
        if (MissingElements.Count > 0)
            parts.Add("Missing for the email: " + string.Join(", ", MissingElements));
        return string.Join("; ", parts);
    }
}

/// <summary>
/// The re-checks of Requirement 15 (with R6, R12.10, R16.8, R23) run inside the claim transaction,
/// against current stored state. Pure: the caller loads <see cref="DispatchCheckInput"/>. Dry-run
/// messages skip the go-live items, the policy and the prospect eligibility checks (they never reach a
/// prospect) but keep the suppression, status, sender and test-mailbox checks.
/// </summary>
public static class DispatchChecks
{
    public const byte CampaignStatusActive = 2;
    public const byte CampaignStatusClosed = 3;

    public static DispatchCheckResult Evaluate(DispatchCheckInput input, OutreachOptions options)
    {
        var failures = new List<DispatchCheckFailure>();
        var message = input.Message;
        var campaign = input.Campaign;
        var isDryRun = message.IsDryRun;

        void Permanent(string name, string? detail = null) => failures.Add(new DispatchCheckFailure(name, true, detail));
        void Temporary(string name, string? detail = null) => failures.Add(new DispatchCheckFailure(name, false, detail));

        // --- business
        if (!input.IsEntitled)
            Permanent(DispatchCheckNames.Entitlement);
        if (!input.IsAssistantEnabled)
            Temporary(DispatchCheckNames.AssistantEnabled);

        // --- campaign
        if (campaign == null)
            Permanent(DispatchCheckNames.CampaignActive, "the campaign no longer exists");
        else
        {
            if (campaign.OutreachChannel != OutreachChannel.Email)
                Permanent(DispatchCheckNames.EmailCampaign);
            if (campaign.Status == CampaignStatusClosed)
                Permanent(DispatchCheckNames.CampaignClosed);
            else if (campaign.Status != CampaignStatusActive)
                Temporary(DispatchCheckNames.CampaignActive);
            if (campaign.EndDate.HasValue && campaign.EndDate.Value < input.LocalToday)
                Permanent(DispatchCheckNames.CampaignNotEnded);
            if (campaign.StartDate.HasValue && campaign.StartDate.Value > input.LocalToday)
                Temporary(DispatchCheckNames.CampaignStarted);
            if (campaign.IsOutreachPaused)
                Temporary(DispatchCheckNames.CampaignNotPaused);
            if (campaign.ActivatedAtUtc == null)
                Temporary(DispatchCheckNames.CampaignActivated);
            if (campaign.IsDryRun != isDryRun)
                Permanent(DispatchCheckNames.DryRunConsistent);
            if (campaign.SenderAccountId != message.SenderAccountId)
                Permanent(DispatchCheckNames.SenderUnchanged);
        }

        // --- sender
        if (input.Sender is not { Status: SenderAccountStatus.Active } || string.IsNullOrEmpty(input.Sender.ApprovedByUserId))
            Temporary(DispatchCheckNames.SenderActive);
        // A hold, not a cancel: the cycle's sweep pauses the sender and cancels its mail (R1.16, R1.17).
        if (!input.IsPlatformHostPermitted)
            Temporary(DispatchCheckNames.PlatformHostPermitted);

        // --- market policy and go-live (real messages only, R23)
        if (!isDryRun)
        {
            if (!input.IsPolicyApproved)
                Temporary(DispatchCheckNames.PolicyApproved);
            if (!input.IsGoLiveComplete)
                Temporary(DispatchCheckNames.GoLiveComplete);
        }
        else if (input.TestMailboxCount == 0)
        {
            Temporary(DispatchCheckNames.TestMailbox);
        }

        // --- approval and content (R15.1 f, R6.7, R11.10)
        var isContentChanged = false;
        if (string.IsNullOrEmpty(message.ApprovedContentHash))
            Permanent(DispatchCheckNames.ApprovalPresent);
        else if (!string.Equals(message.ApprovedContentHash, OutreachTextRules.ComputeContentHash(message.Subject, message.Body), StringComparison.OrdinalIgnoreCase))
        {
            isContentChanged = true;
            Permanent(DispatchCheckNames.ContentUnchanged);
        }

        if (message.MessageSequence == 2
            && (message.FollowUpReviewState != FollowUpReviewState.ReviewApproved
                || message.FollowUpApprovalExpiresAtUtc == null
                || message.FollowUpApprovalExpiresAtUtc <= input.NowUtc))
            Permanent(DispatchCheckNames.FollowUpApproved);

        if (message.MessageSequence == 2 && input.HasUnknownForProspect)
            Temporary(DispatchCheckNames.NoUnknownMessage);

        // --- prospect and recipient (R12.10, R15.1 a and b)
        if (input.Prospect == null)
            Permanent(DispatchCheckNames.ProspectOpen, "the prospect no longer exists");
        else
        {
            if (input.Prospect.Status is EligibilityService.ProspectStatusConverted or EligibilityService.ProspectStatusDisqualified)
                Permanent(DispatchCheckNames.ProspectOpen);
            if (!isDryRun && EmailAddressHelper.Normalize(input.Prospect.Email) != message.RecipientAddress)
                Permanent(DispatchCheckNames.RecipientUnchanged);
        }

        if (input.Eligibility.IsSuppressed)
            Permanent(DispatchCheckNames.NotSuppressed);

        if (!isDryRun && input.Prospect != null)
        {
            // The conditions evaluated for approval, without the approval itself and the checks above.
            var eligibility = EligibilityService.Evaluate(input.Eligibility with { HasValidApproval = null }, options);
            var missing = eligibility.Missing
                .Where(condition => condition.Name is not (EligibilityConditions.NotSuppressed or EligibilityConditions.ProspectOpen))
                .Select(condition => condition.Name)
                .ToList();
            if (missing.Count > 0)
                Permanent(DispatchCheckNames.ProspectEligible, string.Join(", ", missing));
        }

        // --- compliant message elements (R15.9)
        var missingElements = new List<string>();
        if (input.Sender == null || input.Profile == null)
        {
            if (input.Profile == null)
                missingElements.Add("Outreach profile");
        }
        else
        {
            var compose = OutreachComposeInputFactory.Build(message, input.Sender, input.Profile, input.Prospect,
                input.CompanyRegistrationNumber, input.OptOutBaseUrl);
            missingElements.AddRange(OutreachMessageComposer.FindMissingElements(compose));
            var optOutUrl = compose.OptOutUrl;
            if (optOutUrl != null && !optOutUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                missingElements.Add("Opt-out link over https");
        }

        return new DispatchCheckResult(failures, missingElements, isContentChanged);
    }
}
