using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Services.Outreach;

/// <summary>One Sender_Account to process in a dispatcher cycle.</summary>
public record DispatchAccount(int BusinessId, int SenderAccountId);

/// <summary>What one account step did; used for logging and by the integration tests.</summary>
public enum DispatchStepResult
{
    LeaseHeld,
    SenderNotActive,
    OutsideSendWindow,
    WaitingForSpacing,
    NothingDue,
    Held,
    /// <summary>Internal: the claim succeeded and the send follows; never returned by ProcessAccountAsync.</summary>
    Claimed,
    Cancelled,
    ApprovalRevoked,
    ClaimLost,
    BuildFailed,
    PasswordUnavailable,
    Accepted,
    RetryScheduled,
    Failed,
    Unknown
}

/// <summary>
/// The dispatcher's work (design flow 3, R6, R12 to R17, R23, R30, R33). One instance per DI scope,
/// so one PortalDbContext per account step; the hosted service runs accounts in parallel, each in
/// its own scope, and each account strictly one message at a time under a database lease.
///
/// Per account: lease, Send_Window, promotion of Approved messages whose re-checks pass, persisted
/// spacing, then the claim transaction (pick with UPDLOCK/READPAST, every re-check of R15 against
/// current state, quota reservation, atomic Queued to Sending), and after the commit the build,
/// the SMTP attempt and the result handling. Nothing ambiguous is ever retried.
/// </summary>
public class OutreachDispatchService
{
    private const string AuditEntity = "OutreachMessage";
    private static readonly TimeSpan PasswordRetryDelay = TimeSpan.FromMinutes(15);

    /// <summary>How long a message held by a temporary re-check waits before it is picked again.</summary>
    public static readonly TimeSpan HoldRecheckDelay = TimeSpan.FromMinutes(5);

    private readonly OutreachMessageRepository _messageRepository;
    private readonly SenderAccountRepository _senderRepository;
    private readonly OutreachQuotaRepository _quotaRepository;
    private readonly SendAttemptRepository _attemptRepository;
    private readonly BusinessEnhancedModuleRepository _grantRepository;
    private readonly CampaignLimitRepository _limitRepository;
    private readonly CampaignTestMailboxRepository _testMailboxRepository;
    private readonly ReplyMailboxRepository _replyMailboxRepository;
    private readonly OutreachProfileRepository _profileRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly ProspectCampaignRepository _campaignRepository;
    private readonly ProspectRepository _prospectRepository;
    private readonly IOutreachGateService _gateService;
    private readonly EligibilityService _eligibilityService;
    private readonly CompliancePolicyService _policyService;
    private readonly ReadinessService _readinessService;
    private readonly SenderAccountService _senderAccountService;
    private readonly DeliveryFailureActionService _failureActionService;
    private readonly OutreachAfterAcceptanceService _afterAcceptanceService;
    private readonly FollowUpScheduler _followUpScheduler;
    private readonly IOutreachMailSender _mailSender;
    private readonly IOutreachAdminAlert _adminAlert;
    private readonly OutreachTransaction _transaction;
    private readonly OutreachOptions _options;
    private readonly ILogger<OutreachDispatchService> _logger;

    public OutreachDispatchService(
        OutreachMessageRepository messageRepository,
        SenderAccountRepository senderRepository,
        OutreachQuotaRepository quotaRepository,
        SendAttemptRepository attemptRepository,
        BusinessEnhancedModuleRepository grantRepository,
        CampaignLimitRepository limitRepository,
        CampaignTestMailboxRepository testMailboxRepository,
        ReplyMailboxRepository replyMailboxRepository,
        OutreachProfileRepository profileRepository,
        AuditEntryRepository auditRepository,
        ProspectCampaignRepository campaignRepository,
        ProspectRepository prospectRepository,
        IOutreachGateService gateService,
        EligibilityService eligibilityService,
        CompliancePolicyService policyService,
        ReadinessService readinessService,
        SenderAccountService senderAccountService,
        DeliveryFailureActionService failureActionService,
        OutreachAfterAcceptanceService afterAcceptanceService,
        FollowUpScheduler followUpScheduler,
        IOutreachMailSender mailSender,
        IOutreachAdminAlert adminAlert,
        OutreachTransaction transaction,
        OutreachOptions options,
        ILogger<OutreachDispatchService> logger)
    {
        _messageRepository = messageRepository;
        _senderRepository = senderRepository;
        _quotaRepository = quotaRepository;
        _attemptRepository = attemptRepository;
        _grantRepository = grantRepository;
        _limitRepository = limitRepository;
        _testMailboxRepository = testMailboxRepository;
        _replyMailboxRepository = replyMailboxRepository;
        _profileRepository = profileRepository;
        _auditRepository = auditRepository;
        _campaignRepository = campaignRepository;
        _prospectRepository = prospectRepository;
        _gateService = gateService;
        _eligibilityService = eligibilityService;
        _policyService = policyService;
        _readinessService = readinessService;
        _senderAccountService = senderAccountService;
        _failureActionService = failureActionService;
        _afterAcceptanceService = afterAcceptanceService;
        _followUpScheduler = followUpScheduler;
        _mailSender = mailSender;
        _adminAlert = adminAlert;
        _transaction = transaction;
        _options = options;
        _logger = logger;
    }

    // ================================================================== restart and cycle preparation

    /// <summary>
    /// Restart recovery (R13.10), run once before anything is sent: messages left in Sending by an
    /// earlier process become Unknown, and Accepted messages whose activity was never written get
    /// it now (R12.3). Returns the number of messages set to Unknown.
    /// </summary>
    public async Task<int> RecoverAfterRestartAsync(DateTime processStartedUtc)
    {
        try
        {
            var recovered = await _messageRepository.RecoverInterruptedSendingAsync(processStartedUtc);
            foreach (var business in recovered.GroupBy(message => message.BusinessId))
            {
                await _adminAlert.RaiseAsync($"restart-unknown:{business.Key}",
                    $"{business.Count()} outreach message(s) were being sent when the application stopped and are now Unknown. Reconcile them before sending follow-ups.",
                    business.Key);
            }

            foreach (var businessId in await _grantRepository.GetEnabledBusinessIdsAsync(PortalModules.ColdOutreach))
            {
                foreach (var message in await _messageRepository.GetAcceptedWithoutActivityAsync(businessId))
                {
                    if (!await _afterAcceptanceService.WriteWithRetriesAsync(businessId, message.Id))
                        await _adminAlert.RaiseAsync($"activity-write:{message.Id}",
                            $"The activity for accepted outreach message {message.Id} could not be written. The email was not re-sent.", businessId);
                }
            }

            return recovered.Count;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Business-level work of a cycle and the accounts to process (R1.13, R6.4, R13.2): unsent
    /// messages of businesses that lost the entitlement and of ended campaigns are cancelled
    /// (messages in Sending are never touched); a disabled assistant only holds sending.
    /// </summary>
    public async Task<List<DispatchAccount>> PrepareCycleAsync(DateTime nowUtc)
    {
        try
        {
            var accounts = new List<DispatchAccount>();

            // R36.7: the Platform_Pause stops all sending and cancels nothing, so the cycle ends
            // before any business-level work (including the cancellation sweeps) runs.
            if (_options.IsSendingPaused)
            {
                _logger.LogDebug("Outreach: all sending is paused by a Super Admin; the cycle does nothing.");
                return accounts;
            }

            var grantBusinessIds = await _grantRepository.GetEnabledBusinessIdsAsync(PortalModules.ColdOutreach);
            var unsentBusinessIds = await _messageRepository.GetBusinessIdsWithUnsentAsync();

            foreach (var businessId in grantBusinessIds.Union(unsentBusinessIds).Distinct().OrderBy(id => id))
            {
                try
                {
                    if (!await _gateService.IsEntitledAsync(businessId))
                    {
                        var cancelled = await _messageRepository.CancelUnsentForBusinessAsync(businessId, "Business no longer entitled to cold outreach");
                        if (cancelled > 0)
                            _logger.LogWarning("Outreach: {Count} unsent message(s) of business {BusinessId} cancelled, entitlement lost.", cancelled, businessId);
                        continue;
                    }

                    // R6.4 applies whether or not the assistant is on. The end date is inclusive in the
                    // sender's timezone, which can be a day away from UTC: campaigns that ended before
                    // yesterday (UTC) are swept in SQL, the recent ones are decided per sender local date.
                    var utcToday = DateOnly.FromDateTime(nowUtc);
                    await _messageRepository.CancelUnsentForEndedCampaignsAsync(businessId, utcToday.AddDays(-1), "Campaign ended");

                    // Campaigns that ended in the last day or so: decide with their own sender's local date.
                    foreach (var campaign in await _campaignRepository.GetEmailCampaignsEndingBetweenAsync(businessId, utcToday.AddDays(-1), utcToday))
                    {
                        var campaignSender = campaign.SenderAccountId.HasValue
                            ? await _senderRepository.GetByIdAsync(campaign.SenderAccountId.Value, businessId)
                            : null;
                        var localToday = campaignSender != null && OutreachSchedule.IsValidTimeZone(campaignSender.TimeZoneId)
                            ? OutreachSchedule.GetLocalDate(nowUtc, campaignSender.TimeZoneId)
                            : utcToday;
                        if (campaign.EndDate < localToday)
                            await _messageRepository.CancelUnsentForCampaignAsync(businessId, campaign.Id, "Campaign ended");
                    }

                    // R1.16: IsPlatformSmtpAllowed is maintained in the database, so a withdrawal is
                    // applied here: senders on the platform host are paused and their unsent mail is
                    // cancelled (one transaction per sender, in SenderAccountService.PauseAsync).
                    foreach (var sender in await _senderRepository.GetAllForBusinessAsync(businessId))
                    {
                        if (sender.Status is not (SenderAccountStatus.PendingApproval or SenderAccountStatus.Active or SenderAccountStatus.Failing))
                            continue;
                        if (await _senderAccountService.IsPlatformHostPermittedAsync(businessId, sender))
                            continue;

                        var paused = await _senderAccountService.PauseAsync(businessId, sender.Id, OutreachGateService.PlatformHostWithdrawnReason, null);
                        if (paused.Success)
                            _logger.LogWarning("Outreach: sender account {SenderAccountId} of business {BusinessId} paused, the platform mail host is no longer allowed.",
                                sender.Id, businessId);
                    }

                    // Follow-up schedule (R14.16, R22.9, R22.13): due dates, Due for review, expired
                    // review approvals. Runs whether or not the assistant is on, so the review list is
                    // ready when it is switched on. A failure never stops the cycle.
                    try
                    {
                        var schedule = await _followUpScheduler.RunAsync(businessId, nowUtc);
                        if (schedule.HasChanges)
                            _logger.LogInformation("Outreach: business {BusinessId} follow-ups: {Dates} due date(s) set, {Due} became due, {Expired} review approval(s) expired.",
                                businessId, schedule.DueDatesSet, schedule.BecameDue, schedule.ApprovalsExpired);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Outreach: the follow-up schedule of business {BusinessId} failed this cycle.", businessId);
                    }

                    if (!await _grantRepository.IsAssistantEnabledAsync(businessId, PortalModules.ColdOutreach))
                        continue;

                    var senders = await _senderRepository.GetByStatusAsync(businessId, SenderAccountStatus.Active);
                    accounts.AddRange(senders
                        .Where(sender => !string.IsNullOrEmpty(sender.ApprovedByUserId))
                        .Select(sender => new DispatchAccount(businessId, sender.Id)));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Outreach: preparing business {BusinessId} failed; it is skipped this cycle.", businessId);
                }
            }

            return accounts;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ================================================================== one account

    /// <summary>Processes one Sender_Account: at most one message is submitted per call (R13.4).</summary>
    public async Task<DispatchStepResult> ProcessAccountAsync(DispatchAccount account, IReadOnlyCollection<DeliveryFailureRule> rules,
        string instance, CancellationToken cancellationToken)
    {
        var (businessId, senderId) = account;
        var now = DateTime.UtcNow;
        if (!await _senderRepository.TryAcquireLeaseAsync(senderId, businessId, instance, now, now.AddSeconds(_options.LeaseSeconds)))
            return DispatchStepResult.LeaseHeld;

        try
        {
            var sender = await _senderRepository.GetByIdAsync(senderId, businessId);
            if (sender is not { Status: SenderAccountStatus.Active } || string.IsNullOrEmpty(sender.ApprovedByUserId))
                return DispatchStepResult.SenderNotActive;

            if (!OutreachSchedule.IsValidTimeZone(sender.TimeZoneId))
            {
                _logger.LogError("Outreach: sender account {SenderAccountId} has an unknown timezone; nothing is sent.", senderId);
                return DispatchStepResult.SenderNotActive;
            }

            if (!OutreachSchedule.IsInsideSendWindow(now, sender.SendDaysMask, sender.SendWindowStartLocal, sender.SendWindowEndLocal, sender.TimeZoneId))
                return DispatchStepResult.OutsideSendWindow;

            await PromoteApprovedAsync(businessId, sender, now);

            if (sender.NextSendAtUtc.HasValue && sender.NextSendAtUtc.Value > now)
                return DispatchStepResult.WaitingForSpacing;

            var (claimed, claimResult) = await ClaimNextAsync(businessId, sender, now);
            if (claimed == null)
                return claimResult;

            DispatchStepResult result;
            try
            {
                result = await SendClaimedAsync(businessId, sender, claimed, rules, cancellationToken);
            }
            finally
            {
                // Spacing is persisted after every attempt, never slept (R14.7).
                var spacing = Random.Shared.Next(_options.MinSpacingSeconds, _options.MaxSpacingSeconds + 1);
                await _senderRepository.SetNextSendAtAsync(senderId, businessId, DateTime.UtcNow.AddSeconds(spacing));
            }

            return result;
        }
        finally
        {
            try
            {
                await _senderRepository.ReleaseLeaseAsync(senderId, businessId, instance);
            }
            catch (Exception ex)
            {
                // The lease expires on its own after LeaseSeconds.
                _logger.LogWarning(ex, "Outreach: the lease of sender account {SenderAccountId} could not be released.", senderId);
            }
        }
    }

    // ================================================================== promotion (Approved -> Queued)

    /// <summary>
    /// Promotes the account's Approved messages whose re-checks pass (design flow 2: an approval
    /// alone never queues a message). A failed check is handled as at the claim: permanent cancels,
    /// missing elements revoke, temporary records the check names on the message (R6.6).
    /// </summary>
    private async Task PromoteApprovedAsync(int businessId, SenderAccount sender, DateTime nowUtc)
    {
        var cache = new CheckCache();
        foreach (var message in await _messageRepository.GetApprovedForSenderAsync(businessId, sender.Id))
        {
            try
            {
                var check = DispatchChecks.Evaluate(await LoadCheckInputAsync(businessId, sender, message, nowUtc, cache), _options);
                if (check.CanSend)
                    await _messageRepository.PromoteToQueuedAsync(message.Id, businessId, nowUtc);
                else
                    await RaiseAsync((await ApplyCheckFailureAsync(businessId, message, check, holdUntilUtc: null)).Alert);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Outreach: promotion of message {MessageId} failed; it stays Approved.", message.Id);
            }
        }
    }

    // ================================================================== claim transaction (R14.1, R15)

    private sealed class ClaimLostException : Exception
    {
    }

    /// <summary>
    /// One READ COMMITTED transaction: pick and lock the next due message, re-check it against current
    /// state, reserve the quota and claim it (R15.6). A failed check is recorded and committed; a lost
    /// claim rolls everything back, quota included, and is skipped without error (R13.9, R15.7).
    /// </summary>
    private async Task<(OutreachMessage? Claimed, DispatchStepResult Result)> ClaimNextAsync(int businessId, SenderAccount sender, DateTime nowUtc)
    {
        int? claimedId;
        DispatchStepResult result;
        PendingAlert? alert = null;
        try
        {
            (claimedId, result) = await _transaction.RunAsync<(int?, DispatchStepResult)>(async () =>
            {
                var message = await _messageRepository.PickNextDueAsync(businessId, sender.Id, nowUtc);
                if (message == null)
                    return (null, DispatchStepResult.NothingDue);

                // R15.1 e: the window is part of the re-checks, against the sender row read for this step.
                if (!OutreachSchedule.IsInsideSendWindow(nowUtc, sender.SendDaysMask, sender.SendWindowStartLocal, sender.SendWindowEndLocal, sender.TimeZoneId))
                    return (null, DispatchStepResult.OutsideSendWindow);

                var check = DispatchChecks.Evaluate(await LoadCheckInputAsync(businessId, sender, message, nowUtc, new CheckCache()), _options);
                if (!check.CanSend)
                {
                    // A held message goes behind the others, so one blocked campaign never stops the account (no head-of-line blocking).
                    var failure = await ApplyCheckFailureAsync(businessId, message, check, nowUtc.Add(HoldRecheckDelay));
                    alert = failure.Alert;
                    return (null, failure.Result);
                }

                DateOnly? localDate = null;
                var hasQuota = false;
                if (!message.IsDryRun)
                {
                    // Dry-run messages use no quota (R23.7).
                    var today = OutreachSchedule.GetLocalDate(nowUtc, sender.TimeZoneId);
                    if (!(message.HasQuotaReserved && message.LocalSendDate == today))
                    {
                        var limit = await _limitRepository.GetAsync(businessId, message.ProspectCampaignId);
                        var accountLimit = Math.Min(sender.DailyCap, _options.MaxDailyCap);
                        var campaignLimit = Math.Min(limit?.EmailDailyLimit ?? CampaignOutreachService.DefaultEmailDailyLimit, _options.MaxDailyCap);
                        if (!await _quotaRepository.TryReserveAsync(sender.Id, message.ProspectCampaignId, today, accountLimit, campaignLimit))
                        {
                            await _messageRepository.RecordHoldReasonAsync(message.Id, businessId,
                                $"Waiting: Daily limit reached for {today.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture)} ({sender.TimeZoneId}); next try after local midnight",
                                NextLocalMidnightUtc(today, sender.TimeZoneId));
                            return (null, DispatchStepResult.Held);
                        }

                        // A unit kept from an earlier local day moves to today (design flow 3, claim step 3).
                        if (message.HasQuotaReserved && message.LocalSendDate.HasValue)
                            await _quotaRepository.ReleaseAsync(sender.Id, message.ProspectCampaignId, message.LocalSendDate.Value);
                    }

                    localDate = today;
                    hasQuota = true;
                }

                if (!await _messageRepository.ClaimAsync(message.Id, businessId, nowUtc, localDate, hasQuota))
                    throw new ClaimLostException();

                return (message.Id, DispatchStepResult.Claimed);
            });
        }
        catch (ClaimLostException ex)
        {
            return (null, DispatchStepResult.ClaimLost);
        }

        await RaiseAsync(alert);

        if (claimedId == null)
            return (null, result);

        var claimed = await _messageRepository.GetByIdAsync(claimedId.Value, businessId);
        return (claimed, DispatchStepResult.Claimed);
    }

    /// <summary>An alert decided inside the claim transaction, raised only after it ends (no email while rows are locked).</summary>
    private sealed record PendingAlert(string Key, string Message, int BusinessId);

    /// <summary>
    /// Records a failed re-check (R6.6, R11.10, R15.2 to R15.4, R15.9). Returns the alert to raise,
    /// if any; the caller raises it outside any transaction. <paramref name="holdUntilUtc"/> moves a
    /// held Queued message back in the queue so it does not block the account's other messages.
    /// </summary>
    private async Task<(DispatchStepResult Result, PendingAlert? Alert)> ApplyCheckFailureAsync(int businessId, OutreachMessage message,
        DispatchCheckResult check, DateTime? holdUntilUtc)
    {
        var reason = check.Describe();

        // A changed text alone goes back to Draft for a new approval; with any other permanent failure it is cancelled (R15.4).
        var isOnlyContentChanged = check.IsContentChanged
            && check.Failures.Where(failure => failure.IsPermanent).All(failure => failure.Name == DispatchCheckNames.ContentUnchanged);

        // R22.13: an expired (or missing) follow-up review approval on its own needs a new review,
        // not a cancellation. With any other permanent failure the follow-up is cancelled as usual.
        var isOnlyFollowUpReviewMissing = message.MessageSequence == 2
            && check.Failures.Where(failure => failure.IsPermanent).Select(failure => failure.Name).Distinct()
                .SequenceEqual(new[] { DispatchCheckNames.FollowUpApproved });
        if (isOnlyFollowUpReviewMissing)
        {
            await _messageRepository.ReturnFollowUpForReviewAsync(message.Id, businessId,
                "Not sent: the review approval expired before the follow-up could be sent; review it again.");
            return (DispatchStepResult.ApprovalRevoked, null);
        }

        if (isOnlyContentChanged)
        {
            await _messageRepository.RevokeApprovalAsync(message.Id, businessId, "Content changed after approval: " + reason);
            return (DispatchStepResult.ApprovalRevoked, new PendingAlert($"content-hash-mismatch:{message.Id}",
                $"Outreach message {message.Id} was not sent: its text no longer matches the approved text. The approval was revoked.", businessId));
        }

        if (check.IsPermanent)
        {
            await _messageRepository.CancelAsync(message.Id, businessId, "Not sent: " + reason);
            return (DispatchStepResult.Cancelled, null);
        }

        if (check.MissingElements.Count > 0)
        {
            await _messageRepository.RevokeApprovalAsync(message.Id, businessId, "Not sent: " + reason);
            return (DispatchStepResult.ApprovalRevoked, null);
        }

        await _messageRepository.RecordHoldReasonAsync(message.Id, businessId, $"Waiting: {reason}; checked {DateTime.UtcNow:u}", holdUntilUtc);
        return (DispatchStepResult.Held, null);
    }

    private async Task RaiseAsync(PendingAlert? alert)
    {
        if (alert != null)
            await _adminAlert.RaiseAsync(alert.Key, alert.Message, alert.BusinessId);
    }

    // ================================================================== send and result handling (R16, R17, R33)

    private async Task<DispatchStepResult> SendClaimedAsync(int businessId, SenderAccount sender, OutreachMessage message,
        IReadOnlyCollection<DeliveryFailureRule> rules, CancellationToken cancellationToken)
    {
        BuiltOutreachMessage built;
        try
        {
            built = await BuildAsync(businessId, sender, message);
        }
        catch (Exception ex) when (ex is OutreachBuildException or InvalidOperationException)
        {
            // Rendering problems never send anything (R19.6, R30.6); the reserved unit is released.
            await _messageRepository.MarkFailedAsync(message.Id, businessId, "Not sent: " + ex.Message, null, null);
            await LogOutcomeAsync(businessId, message, OutreachMessageStatus.Failed, "message could not be built");
            return DispatchStepResult.BuildFailed;
        }

        // R19.2: the stored Message-ID is the header value, set before submission.
        await _messageRepository.SetMessageIdHeaderAsync(message.Id, businessId, built.MessageId);

        var send = await _mailSender.SendAsync(sender, built, cancellationToken);
        var nowUtc = DateTime.UtcNow;

        if (send.IsPasswordUnavailable)
        {
            // R3.10, R30.7: nothing was sent; the message keeps its quota and waits for a new password.
            await _senderRepository.SetFailingAsync(sender.Id, businessId, "The mailbox password could not be decrypted. Re-enter it on the sender account.");
            await _messageRepository.ReturnToQueuedAsync(message.Id, businessId, nowUtc.Add(PasswordRetryDelay), "Sender password unavailable");
            await _adminAlert.RaiseAsync($"sender-password:{sender.Id}",
                $"The password of sender account {sender.Id} could not be decrypted, so nothing was sent. The account is set to Failing until the password is entered again.",
                businessId);
            return DispatchStepResult.PasswordUnavailable;
        }

        var outcome = send.Outcome;
        var attemptNumber = Math.Max(message.AttemptCount, 1);

        switch (outcome.Kind)
        {
            case SmtpOutcomeKind.Accepted:
                await _messageRepository.MarkAcceptedAsync(message.Id, businessId, nowUtc, built.MessageId, outcome.RedactedResponse);
                await RecordAttemptAsync(message, attemptNumber, nowUtc, send, null, SendDecision.Accepted);
                await _senderRepository.ResetFailureCountAsync(sender.Id, businessId);
                await LogOutcomeAsync(businessId, message, OutreachMessageStatus.Accepted, null);
                if (!message.IsDryRun && !await _afterAcceptanceService.WriteWithRetriesAsync(businessId, message.Id))
                    await _adminAlert.RaiseAsync($"activity-write:{message.Id}",
                        $"The activity for accepted outreach message {message.Id} could not be written. The email was not re-sent.", businessId);
                return DispatchStepResult.Accepted;

            case SmtpOutcomeKind.Ambiguous:
                // R16.7, R14.3: may have been sent. Never retried, quota consumed, counter unchanged.
                await _messageRepository.MarkUnknownAsync(message.Id, businessId,
                    "Outcome unknown: the connection ended after the message data started" +
                    (outcome.RedactedResponse == null ? "." : $" ({outcome.RedactedResponse})."), outcome.RedactedResponse);
                await RecordAttemptAsync(message, attemptNumber, nowUtc, send, null, SendDecision.Unknown);
                await LogOutcomeAsync(businessId, message, OutreachMessageStatus.Unknown, "reconcile manually");
                return DispatchStepResult.Unknown;

            default:
                return await HandleFailureAsync(businessId, sender, message, rules, send, attemptNumber, nowUtc);
        }
    }

    private async Task<DispatchStepResult> HandleFailureAsync(int businessId, SenderAccount sender, OutreachMessage message,
        IReadOnlyCollection<DeliveryFailureRule> rules, OutreachSendResult send, int attemptNumber, DateTime nowUtc)
    {
        var outcome = send.Outcome;
        var classification = DeliveryFailureService.Classify(rules, outcome.SmtpReplyCode, outcome.RedactedResponse);
        var rule = classification.Rule;

        RetryDecision retry;
        if (!outcome.IsRetryPermitted)
            retry = RetryDecision.NoRetry;
        else if (rule != null)
            retry = DeliveryFailureService.DecideRetry(classification, attemptNumber, _options.MaxSmtpAttempts);
        else if (outcome.Kind == SmtpOutcomeKind.Unaccepted && attemptNumber < _options.MaxSmtpAttempts)
            retry = new RetryDecision(true, OutreachSchedule.DefaultTransientBackoff(attemptNumber)); // connect, TLS, timeout before data
        else
            retry = RetryDecision.NoRetry; // R33.4: an unmatched rejection fails safe

        // A rejection no rule explains is shown first in Delivery problems (R33.4).
        var isUnclassified = rule == null && outcome.Kind == SmtpOutcomeKind.Rejected;
        var reason = (rule?.ReasonName ?? (isUnclassified ? "Unclassified failure" : "Not accepted"))
                     + (outcome.SmtpReplyCode.HasValue ? $" (SMTP {outcome.SmtpReplyCode}" + (classification.EnhancedStatusCode == null ? ")" : $" {classification.EnhancedStatusCode})") : string.Empty)
                     + $", attempt {attemptNumber}";

        if (retry.IsRetry)
        {
            // R14.4, R33.9: the reserved unit is kept while a retry is scheduled.
            await _messageRepository.ReturnToQueuedAsync(message.Id, businessId, nowUtc.Add(retry.Delay),
                $"{reason}; retry after {retry.Delay.TotalSeconds:0} s", outcome.RedactedResponse, rule?.Id);
            await RecordAttemptAsync(message, attemptNumber, nowUtc, send, classification, SendDecision.RetryScheduled, isUnclassified);
            return DispatchStepResult.RetryScheduled;
        }

        await _messageRepository.MarkFailedAsync(message.Id, businessId, reason, outcome.RedactedResponse, rule?.Id);
        await RecordAttemptAsync(message, attemptNumber, nowUtc, send, classification, SendDecision.Failed, isUnclassified);
        await LogOutcomeAsync(businessId, message, OutreachMessageStatus.Failed, reason);

        if (rule != null)
            await _failureActionService.ApplyAsync(businessId, message, rule);

        // R17.1: a bad prospect address is not a sender fault and never counts.
        if (rule?.FailureClass != DeliveryFailureClass.PermanentRecipient)
        {
            var failures = await _senderRepository.IncrementFailureCountAsync(sender.Id, businessId);
            if (failures >= _options.FailureThreshold)
            {
                var pause = await _senderAccountService.PauseAsync(businessId, sender.Id, "consecutive failures", null);
                if (pause.Success)
                    await _adminAlert.RaiseAsync($"sender-paused:{sender.Id}",
                        $"Sender account {sender.Id} was paused after {failures} consecutive failures. Its unsent messages were cancelled; resume it with a reason once the cause is fixed.",
                        businessId);
            }
        }

        return DispatchStepResult.Failed;
    }

    // ================================================================== helpers

    private async Task<BuiltOutreachMessage> BuildAsync(int businessId, SenderAccount sender, OutreachMessage message)
    {
        var profile = message.OutreachProfileId.HasValue
            ? await _profileRepository.GetByIdAsync(message.OutreachProfileId.Value, businessId)
            : null;
        if (profile == null)
            throw new OutreachBuildException("The campaign has no outreach profile.");

        var prospect = await _prospectRepository.GetByIdUnfilteredAsync(message.ProspectId, businessId);
        var registrationNumber = await _profileRepository.GetCompanyRegistrationNumberAsync(businessId);
        var composeInput = OutreachComposeInputFactory.Build(message, sender, profile, prospect,
            string.IsNullOrWhiteSpace(registrationNumber) ? null : registrationNumber.Trim(),
            profile.OptOutBaseUrl ?? _options.OptOutBaseUrl);
        var composed = OutreachMessageComposer.Compose(composeInput);

        var initial = message.MessageSequence == 2
            ? await _messageRepository.GetLatestByDispatchKeyAsync(businessId, message.ProspectCampaignId, message.ProspectId, 1, message.IsDryRun)
            : null;
        var testMailboxes = message.IsDryRun
            ? (await _testMailboxRepository.GetForCampaignAsync(businessId, message.ProspectCampaignId)).Select(mailbox => mailbox.EmailAddress).ToList()
            : new List<string>();

        return OutreachMessageBuilder.Build(new OutreachBuildInput
        {
            Message = message,
            Sender = sender,
            Composed = composed,
            OptOutUrl = composeInput.OptOutUrl ?? string.Empty,
            ContactEmail = profile.ContactEmail,
            InitialMessage = initial,
            TestMailboxes = testMailboxes,
            ReplyMailbox = await _replyMailboxRepository.GetBySenderAsync(businessId, sender.Id)
        });
    }

    /// <summary>Per-call cache of the business and campaign level inputs of the re-checks.</summary>
    private sealed class CheckCache
    {
        public bool? IsEntitled;
        public bool? IsAssistantEnabled;
        public string? RegistrationNumber;
        public bool HasRegistrationNumber;
        public readonly Dictionary<int, ProspectCampaign?> Campaigns = new();
        public readonly Dictionary<int, bool> PolicyApproved = new();
        public readonly Dictionary<int, bool> GoLiveComplete = new();
        public readonly Dictionary<int, int> TestMailboxes = new();
        public readonly Dictionary<int, OutreachProfile?> Profiles = new();
        public bool? IsPlatformHostPermitted;
    }

    /// <summary>
    /// Why an Approved or Queued message has not been sent yet (task 14.2a). Read-only: it loads the
    /// same check input as the claim and runs the same <see cref="DispatchChecks"/>, plus the switch,
    /// the send window and spacing, and changes nothing. Null for any other status.
    /// </summary>
    public async Task<OutreachWaitingStatus?> DescribeWaitingAsync(int businessId, OutreachMessage message, DateTime nowUtc)
    {
        try
        {
            if (message.Status is not (OutreachMessageStatus.Approved or OutreachMessageStatus.Queued))
                return null;

            var sender = message.SenderAccountId.HasValue
                ? await _senderRepository.GetByIdAsync(message.SenderAccountId.Value, businessId)
                : null;
            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(message.ProspectCampaignId, businessId);

            DispatchCheckResult? check = null;
            if (sender != null && OutreachSchedule.IsValidTimeZone(sender.TimeZoneId))
                check = DispatchChecks.Evaluate(await LoadCheckInputAsync(businessId, sender, message, nowUtc, new CheckCache()), _options);

            return OutreachWaitingReasons.Describe(new OutreachWaitingInput
            {
                Message = message,
                Sender = sender,
                IsDispatcherEnabled = _options.EnableDispatcher,
                IsPlatformSendingPaused = _options.IsSendingPaused,
                Check = check,
                MarketCode = campaign?.MarketCode,
                NowUtc = nowUtc
            });
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private async Task<DispatchCheckInput> LoadCheckInputAsync(int businessId, SenderAccount sender, OutreachMessage message,
        DateTime nowUtc, CheckCache cache)
    {
        cache.IsEntitled ??= await _gateService.IsEntitledAsync(businessId);
        cache.IsAssistantEnabled ??= await _grantRepository.IsAssistantEnabledAsync(businessId, PortalModules.ColdOutreach);
        // One sender per cache (a cache serves one account's step), so the host result can be cached.
        cache.IsPlatformHostPermitted ??= await _senderAccountService.IsPlatformHostPermittedAsync(businessId, sender);
        if (!cache.HasRegistrationNumber)
        {
            var number = await _profileRepository.GetCompanyRegistrationNumberAsync(businessId);
            cache.RegistrationNumber = string.IsNullOrWhiteSpace(number) ? null : number.Trim();
            cache.HasRegistrationNumber = true;
        }

        var campaignId = message.ProspectCampaignId;
        if (!cache.Campaigns.TryGetValue(campaignId, out var campaign))
            cache.Campaigns[campaignId] = campaign = await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId);

        if (!cache.PolicyApproved.TryGetValue(campaignId, out var isPolicyApproved))
            cache.PolicyApproved[campaignId] = isPolicyApproved =
                campaign != null && await _policyService.GetApprovedAsync(businessId, campaign.MarketCode) != null;

        if (!cache.GoLiveComplete.TryGetValue(campaignId, out var isGoLiveComplete))
            cache.GoLiveComplete[campaignId] = isGoLiveComplete =
                campaign != null && (await _readinessService.GetChecklistAsync(businessId, campaignId))?.IsComplete == true;

        var testMailboxCount = 0;
        if (message.IsDryRun && !cache.TestMailboxes.TryGetValue(campaignId, out testMailboxCount))
            cache.TestMailboxes[campaignId] = testMailboxCount = (await _testMailboxRepository.GetForCampaignAsync(businessId, campaignId)).Count;

        OutreachProfile? profile = null;
        if (message.OutreachProfileId.HasValue && !cache.Profiles.TryGetValue(message.OutreachProfileId.Value, out profile))
            cache.Profiles[message.OutreachProfileId.Value] = profile = await _profileRepository.GetByIdAsync(message.OutreachProfileId.Value, businessId);

        return new DispatchCheckInput
        {
            Message = message,
            Prospect = await _prospectRepository.GetByIdUnfilteredAsync(message.ProspectId, businessId),
            Eligibility = await _eligibilityService.LoadInputAsync(businessId, message.ProspectId) ?? new EligibilityInput(),
            Campaign = campaign,
            Sender = sender,
            Profile = profile,
            CompanyRegistrationNumber = cache.RegistrationNumber,
            OptOutBaseUrl = profile?.OptOutBaseUrl ?? _options.OptOutBaseUrl,
            IsEntitled = cache.IsEntitled.Value,
            IsAssistantEnabled = cache.IsAssistantEnabled.Value,
            IsPolicyApproved = isPolicyApproved,
            IsGoLiveComplete = isGoLiveComplete,
            IsPlatformHostPermitted = cache.IsPlatformHostPermitted.Value,
            HasUnknownForProspect = message.MessageSequence == 2 && await _messageRepository.HasUnknownForProspectAsync(businessId, message.ProspectId),
            TestMailboxCount = testMailboxCount,
            LocalToday = OutreachSchedule.GetLocalDate(nowUtc, sender.TimeZoneId),
            NowUtc = nowUtc
        };
    }

    private async Task RecordAttemptAsync(OutreachMessage message, int attemptNumber, DateTime attemptedAtUtc, OutreachSendResult send,
        DeliveryFailureClassification? classification, SendDecision decision, bool isUnclassified = false)
    {
        try
        {
            await _attemptRepository.InsertAsync(new SendAttempt
            {
                OutreachMessageId = message.Id,
                AttemptNumber = attemptNumber,
                AttemptedAtUtc = attemptedAtUtc,
                Step = send.Attempt.StepReached,
                SmtpReplyCode = send.Outcome.SmtpReplyCode,
                EnhancedStatusCode = classification?.EnhancedStatusCode ?? DeliveryFailureService.ParseEnhancedStatusCode(send.Outcome.RedactedResponse),
                ResponseText = send.Outcome.RedactedResponse,
                DeliveryFailureRuleId = classification?.Rule?.Id,
                IsUnclassified = isUnclassified,
                Decision = decision
            });
        }
        catch (Exception ex)
        {
            // The message status is already recorded; a missing history row must not stop the cycle.
            _logger.LogError(ex, "Outreach: the send attempt of message {MessageId} could not be recorded.", message.Id);
        }
    }

    /// <summary>One activity-log entry per Accepted, Failed or Unknown message, without body or secrets (R28.11, R23.3).</summary>
    private async Task LogOutcomeAsync(int businessId, OutreachMessage message, OutreachMessageStatus status, string? note)
    {
        try
        {
            await _auditRepository.InsertAsync(new AuditEntry
            {
                BusinessId = businessId,
                EntityType = AuditEntity,
                EntityId = message.Id,
                ActionType = status.ToString(),
                ActedByUserId = "system",
                Detail = $"Sequence {message.MessageSequence}: {status}" + (message.IsDryRun ? " (dry run)" : string.Empty)
                         + (note == null ? "." : $"; {note}.")
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Outreach: the activity-log entry of message {MessageId} could not be written.", message.Id);
        }
    }

    /// <summary>The next local midnight of the sender's timezone, in UTC (R14.5).</summary>
    private static DateTime NextLocalMidnightUtc(DateOnly localToday, string timeZoneId)
    {
        try
        {
            OutreachSchedule.TryGetTimeZone(timeZoneId, out var timeZone);
            var localMidnight = DateTime.SpecifyKind(localToday.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
            return TimeZoneInfo.ConvertTimeToUtc(localMidnight, timeZone);
        }
        catch (Exception ex)
        {
            // An invalid local time at a daylight saving change: try again in an hour.
            return DateTime.UtcNow.AddHours(1);
        }
    }
}
