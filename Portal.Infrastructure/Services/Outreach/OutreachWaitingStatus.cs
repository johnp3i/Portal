using System.Globalization;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Why an Approved or Queued message has not been sent yet, as readable lines (task 14.2a).</summary>
/// <param name="IsReady">True when nothing blocks it: it goes out at the next dispatcher cycle.</param>
/// <param name="Lines">The reasons, most important first; for a ready message one "Ready" line.</param>
public record OutreachWaitingStatus(bool IsReady, IReadOnlyList<string> Lines);

/// <summary>Everything <see cref="OutreachWaitingReasons.Describe"/> needs, loaded by the caller (pure input).</summary>
public record OutreachWaitingInput
{
    public required OutreachMessage Message { get; init; }
    public SenderAccount? Sender { get; init; }
    public bool IsDispatcherEnabled { get; init; }
    public bool IsPlatformSendingPaused { get; init; }

    /// <summary>The claim re-checks of the dispatcher on current data; null when there is no sender to check against.</summary>
    public DispatchCheckResult? Check { get; init; }

    public string? MarketCode { get; init; }
    public required DateTime NowUtc { get; init; }
}

/// <summary>
/// Turns the dispatcher's own decision inputs (the switch, the send window, spacing, the claim
/// re-checks of <see cref="DispatchChecks"/>) into lines for the prospect page and the Email log, so
/// the page and the dispatcher never disagree. Pure: no I/O, no clock. It cannot see errors that
/// only appear while sending, or whether the dispatcher loop is actually running.
/// </summary>
public static class OutreachWaitingReasons
{
    /// <summary>The order in which failed re-checks are listed: the broadest blocker first.</summary>
    private static readonly string[] CheckOrder =
    {
        DispatchCheckNames.Entitlement,
        DispatchCheckNames.AssistantEnabled,
        DispatchCheckNames.SenderActive,
        DispatchCheckNames.PlatformHostPermitted,
        DispatchCheckNames.SenderUnchanged,
        DispatchCheckNames.EmailCampaign,
        DispatchCheckNames.CampaignClosed,
        DispatchCheckNames.CampaignNotEnded,
        DispatchCheckNames.CampaignActive,
        DispatchCheckNames.CampaignStarted,
        DispatchCheckNames.CampaignNotPaused,
        DispatchCheckNames.CampaignActivated,
        DispatchCheckNames.DryRunConsistent,
        DispatchCheckNames.TestMailbox,
        DispatchCheckNames.PolicyApproved,
        DispatchCheckNames.GoLiveComplete,
        DispatchCheckNames.ApprovalPresent,
        DispatchCheckNames.ContentUnchanged,
        DispatchCheckNames.FollowUpApproved,
        DispatchCheckNames.NoUnknownMessage,
        DispatchCheckNames.ProspectOpen,
        DispatchCheckNames.RecipientUnchanged,
        DispatchCheckNames.NotSuppressed,
        DispatchCheckNames.ProspectEligible
    };

    public static OutreachWaitingStatus Describe(OutreachWaitingInput input)
    {
        var lines = new List<string>();
        var message = input.Message;
        var sender = input.Sender;

        if (!input.IsDispatcherEnabled)
            lines.Add("Waiting: the dispatcher is switched off in the application settings (OutreachOptions:EnableDispatcher).");
        if (input.IsPlatformSendingPaused)
            lines.Add("Waiting: all outreach sending is paused by a Super Admin.");

        if (sender == null)
        {
            lines.Add("Waiting: the email has no sender account.");
        }
        else if (OutreachSchedule.IsValidTimeZone(sender.TimeZoneId))
        {
            var next = OutreachSchedule.NextWindowOpeningUtc(input.NowUtc, sender.SendDaysMask,
                sender.SendWindowStartLocal, sender.SendWindowEndLocal, sender.TimeZoneId);
            if (next == null)
                lines.Add("Waiting: the sender account has no send day selected.");
            else if (next.Value > input.NowUtc)
                lines.Add($"Waiting: outside the send window ({DescribeWindow(sender)}). Next window opens {When(next.Value, sender.TimeZoneId)}.");
            else if (sender.NextSendAtUtc.HasValue && sender.NextSendAtUtc.Value > input.NowUtc)
                lines.Add($"Waiting: spacing between emails of this sender; the next email can leave after {When(sender.NextSendAtUtc.Value, sender.TimeZoneId)}.");
        }
        else
        {
            lines.Add("Waiting: the sender account has an unknown time zone.");
        }

        var check = input.Check;
        if (check != null)
        {
            foreach (var failure in check.Failures.OrderBy(f => Rank(f.Name)))
                lines.Add(DescribeFailure(failure, sender, input.MarketCode));

            if (check.MissingElements.Count > 0)
                lines.Add("Blocked: missing for the email: " + string.Join(", ", check.MissingElements) + ". The approval is revoked at the next attempt.");

            if (check.IsPermanent)
                lines.Add(check.IsContentChanged && check.Failures.All(f => !f.IsPermanent || f.Name == DispatchCheckNames.ContentUnchanged)
                    ? "At the next attempt the email goes back to Draft for a new approval."
                    : "At the next attempt the email is cancelled, because a blocker above is permanent.");
        }

        if (message.Status == OutreachMessageStatus.Queued && message.NextAttemptAtUtc.HasValue && message.NextAttemptAtUtc.Value > input.NowUtc)
            lines.Add($"Waiting: held until {When(message.NextAttemptAtUtc.Value, sender?.TimeZoneId)}"
                      + (string.IsNullOrWhiteSpace(message.StatusReason) ? "." : $" ({message.StatusReason.Trim().TrimEnd('.')})."));

        if (lines.Count == 0)
            return new OutreachWaitingStatus(true, new[]
            {
                message.Status == OutreachMessageStatus.Approved
                    ? "Ready: every condition is met. The dispatcher queues and sends it at its next cycle, usually within a minute."
                    : "Ready: every condition is met. It is sent at the next dispatcher cycle, usually within a minute."
            });

        return new OutreachWaitingStatus(false, lines);
    }

    private static int Rank(string name)
    {
        var index = Array.IndexOf(CheckOrder, name);
        return index < 0 ? CheckOrder.Length : index;
    }

    private static string DescribeFailure(DispatchCheckFailure failure, SenderAccount? sender, string? marketCode)
    {
        var text = failure.Name switch
        {
            DispatchCheckNames.Entitlement => "cold email outreach is not enabled for this business",
            DispatchCheckNames.AssistantEnabled => "the Cold Outreach assistant is switched off (Digital Assistants page)",
            DispatchCheckNames.SenderActive => sender == null
                ? "the email has no sender account"
                : $"sender {sender.FromAddress} is {SenderStatusLabel(sender)}",
            DispatchCheckNames.PlatformHostPermitted => "the platform mail host is not allowed for this business",
            DispatchCheckNames.SenderUnchanged => "the campaign now uses another sender account",
            DispatchCheckNames.EmailCampaign => "the campaign channel is not Email",
            DispatchCheckNames.CampaignClosed => "the campaign is Closed",
            DispatchCheckNames.CampaignNotEnded => "the campaign end date has passed",
            DispatchCheckNames.CampaignActive => "the campaign status is not Active (campaign Edit dialog)",
            DispatchCheckNames.CampaignStarted => "the campaign start date has not been reached",
            DispatchCheckNames.CampaignNotPaused => "the campaign is paused",
            DispatchCheckNames.CampaignActivated => "the campaign is not activated for email (Email settings page)",
            DispatchCheckNames.DryRunConsistent => "dry run was switched after this email was created",
            DispatchCheckNames.TestMailbox => "the campaign is in dry run but has no test mailboxes",
            DispatchCheckNames.PolicyApproved => $"the compliance policy for market {marketCode ?? "(none)"} is not approved",
            DispatchCheckNames.GoLiveComplete => "the go-live checklist is not complete (Email settings page)",
            DispatchCheckNames.ApprovalPresent => "the email has no approval",
            DispatchCheckNames.ContentUnchanged => "the text changed after approval",
            DispatchCheckNames.FollowUpApproved => "the follow-up review is not approved or has expired",
            DispatchCheckNames.NoUnknownMessage => "an earlier email of this prospect is Unknown and needs a decision",
            DispatchCheckNames.ProspectOpen => "the prospect is converted or disqualified",
            DispatchCheckNames.RecipientUnchanged => "the prospect's address changed after the email was created",
            DispatchCheckNames.NotSuppressed => "the address or domain is on the suppression list",
            DispatchCheckNames.ProspectEligible => "the prospect no longer meets the eligibility conditions",
            _ => failure.Name
        };

        if (!string.IsNullOrWhiteSpace(failure.Detail) && failure.Name is not DispatchCheckNames.SenderActive)
            text += $" ({failure.Detail})";
        return (failure.IsPermanent ? "Blocked: " : "Waiting: ") + char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    private static string SenderStatusLabel(SenderAccount sender) => sender.Status switch
    {
        SenderAccountStatus.PendingApproval => "Pending approval",
        SenderAccountStatus.Active => "Active but not approved",
        SenderAccountStatus.Paused => "Paused" + (string.IsNullOrWhiteSpace(sender.PauseReason) ? "" : $": {sender.PauseReason.Trim().TrimEnd('.')}"),
        SenderAccountStatus.Failing => "Failing",
        _ => sender.Status.ToString()
    };

    private static string DescribeWindow(SenderAccount sender)
    {
        var days = Enumerable.Range(0, 7)
            .Where(bit => (sender.SendDaysMask & (1 << bit)) != 0)
            .Select(bit => CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedDayNames[(bit + 1) % 7]);
        return $"{string.Join(", ", days)} {sender.SendWindowStartLocal:HH\\:mm}-{sender.SendWindowEndLocal:HH\\:mm} {sender.TimeZoneId}";
    }

    /// <summary>"Wed 16 Dec, 09:00 Europe/London (09:00 UTC)"; UTC only when the timezone is unknown.</summary>
    private static string When(DateTime utc, string? timeZoneId)
    {
        var culture = CultureInfo.InvariantCulture;
        var utcText = utc.ToString("HH:mm", culture) + " UTC";
        if (string.IsNullOrWhiteSpace(timeZoneId) || !OutreachSchedule.IsValidTimeZone(timeZoneId))
            return utc.ToString("ddd d MMM, ", culture) + utcText;

        var local = OutreachSchedule.ToLocal(utc, timeZoneId);
        return $"{local.ToString("ddd d MMM, HH:mm", culture)} {timeZoneId} ({utcText})";
    }
}
