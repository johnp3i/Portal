using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>What one poll of all approved reply mailboxes did.</summary>
public record InboxPollSummary(int MailboxesPolled, int MailboxesSkipped, int MailboxesFailed, int MessagesProcessed, int AutoOutcomes, int Replies);

/// <summary>
/// The inbox reader (R34.8 to R34.18, R34.25 to R34.27). For each Approved reply mailbox of an entitled business with
/// the assistant enabled and an Active sender it reads the new messages of the folder, read-only, and classifies
/// each from its headers and delivery status fields. A certain match (Message-ID) of a delivery status report or an
/// automatic reply records an automatic Outcome with review status Pending; any other reply marks the message
/// as replied and cancels the unsent follow-up; an uncertain match (same address or domain) is only recorded.
/// No opt-out, positive reply or question is ever inferred (R34.16) and no message body is read or stored (R34.17).
/// Each message is applied in one transaction together with its InboundMessage row, so it is never applied twice.
/// </summary>
public class InboxReaderService
{
    public const string SystemUserId = "system:inbox-reader";

    private readonly ReplyMailboxRepository _mailboxRepository;
    private readonly InboundMessageRepository _inboundRepository;
    private readonly SenderAccountRepository _senderRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly DeliveryFailureRuleRepository _ruleRepository;
    private readonly BusinessEnhancedModuleRepository _grantRepository;
    private readonly IOutreachGateService _gateService;
    private readonly ReplyMailboxService _mailboxService;
    private readonly OutcomeService _outcomeService;
    private readonly IInboxClient _client;
    private readonly IOutreachAdminAlert _adminAlert;
    private readonly OutreachTransaction _transaction;
    private readonly OutreachOptions _options;

    public InboxReaderService(
        ReplyMailboxRepository mailboxRepository,
        InboundMessageRepository inboundRepository,
        SenderAccountRepository senderRepository,
        OutreachMessageRepository messageRepository,
        DeliveryFailureRuleRepository ruleRepository,
        BusinessEnhancedModuleRepository grantRepository,
        IOutreachGateService gateService,
        ReplyMailboxService mailboxService,
        OutcomeService outcomeService,
        IInboxClient client,
        IOutreachAdminAlert adminAlert,
        OutreachTransaction transaction,
        OutreachOptions options)
    {
        _mailboxRepository = mailboxRepository;
        _inboundRepository = inboundRepository;
        _senderRepository = senderRepository;
        _messageRepository = messageRepository;
        _ruleRepository = ruleRepository;
        _grantRepository = grantRepository;
        _gateService = gateService;
        _mailboxService = mailboxService;
        _outcomeService = outcomeService;
        _client = client;
        _adminAlert = adminAlert;
        _transaction = transaction;
        _options = options;
    }

    /// <summary>Polls every Approved reply mailbox once. One mailbox failing never stops the others.</summary>
    public async Task<InboxPollSummary> PollAllAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        try
        {
            var mailboxes = await _mailboxRepository.GetApprovedReadingMailboxesUnfilteredAsync();
            var rules = mailboxes.Count == 0 ? new List<DeliveryFailureRule>() : await _ruleRepository.GetActiveAsync();

            int polled = 0, skipped = 0, failed = 0, processed = 0, autoOutcomes = 0, replies = 0;
            foreach (var mailbox in mailboxes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var result = await PollMailboxAsync(mailbox, rules, nowUtc, cancellationToken);
                    if (result == null) skipped++;
                    else
                    {
                        polled++;
                        processed += result.Processed;
                        autoOutcomes += result.AutoOutcomes;
                        replies += result.Replies;
                        if (!result.IsSuccess) failed++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    // Never the exception text: it can carry addresses. The type is enough to find it in the log.
                    await SafeAlertAsync($"inbox-error:{mailbox.Id}", mailbox.BusinessId,
                        $"Reading the reply mailbox of sender account {mailbox.SenderAccountId} stopped with {ex.GetType().Name}. It will be tried again at the next poll.");
                }
            }

            return new InboxPollSummary(polled, skipped, failed, processed, autoOutcomes, replies);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private sealed record MailboxPollResult(bool IsSuccess, int Processed, int AutoOutcomes, int Replies);

    /// <summary>Null when the mailbox is not read now (a gate of R34.8 is closed), so it is not even contacted.</summary>
    private async Task<MailboxPollResult?> PollMailboxAsync(ReplyMailbox mailbox, List<DeliveryFailureRule> rules, DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var businessId = mailbox.BusinessId;
        if (!await _gateService.IsEntitledAsync(businessId)
            || !await _grantRepository.IsAssistantEnabledAsync(businessId, PortalModules.ColdOutreach))
            return null;

        var sender = await _senderRepository.GetByIdAsync(mailbox.SenderAccountId, businessId);
        if (sender == null || sender.Status != SenderAccountStatus.Active)
            return null;

        if (!_mailboxService.TryGetCredentials(mailbox, sender, out var username, out var password))
        {
            await _mailboxService.HandleDecryptionFailureAsync(businessId, mailbox);
            return new MailboxPollResult(false, 0, 0, 0);
        }

        var request = new InboxReadRequest(mailbox.ImapHost!, mailbox.ImapPort!.Value, mailbox.SecurityMode!.Value, username, password,
            mailbox.FolderName, mailbox.LastUidValidity, mailbox.LastProcessedUid, _options.InboxMaxMessagesPerPoll);

        var read = await _client.ReadAsync(request, cancellationToken);
        if (!read.IsSuccess)
        {
            var detail = SmtpOutcomeClassifier.Redact(read.FailureMessage) ?? read.FailureKind.ToString();
            var failures = await _mailboxRepository.RecordReadFailureAsync(businessId, mailbox.Id, detail);
            if (failures >= _options.InboxFailureThreshold)
                await SafeAlertAsync($"inbox-failing:{mailbox.Id}", businessId,
                    $"The reply mailbox of sender account {mailbox.SenderAccountId} could not be read in {failures} polls in a row ({read.FailureKind}). Sending is not affected; record replies and bounces by hand until it is fixed.");
            return new MailboxPollResult(false, 0, 0, 0);
        }

        if (read.IsBaseline)
        {
            // First read or a new UID validity: start from the end of the folder, never process old mail in bulk.
            await _mailboxRepository.SetCursorAsync(businessId, mailbox.Id, read.UidValidity, read.HighestUid);
            await _mailboxRepository.RecordReadSuccessAsync(businessId, mailbox.Id);
            return new MailboxPollResult(true, 0, 0, 0);
        }

        int processed = 0, autoOutcomes = 0, replies = 0;
        foreach (var fetched in read.Messages.OrderBy(message => message.Uid))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var effect = await ProcessMessageAsync(mailbox, sender, read.UidValidity, fetched, rules, nowUtc);
            processed++;
            if (effect == MessageEffect.AutoOutcome) autoOutcomes++;
            else if (effect == MessageEffect.Reply) replies++;
            await _mailboxRepository.SetCursorAsync(businessId, mailbox.Id, read.UidValidity, fetched.Uid);
        }

        await _mailboxRepository.RecordReadSuccessAsync(businessId, mailbox.Id);
        return new MailboxPollResult(true, processed, autoOutcomes, replies);
    }

    private enum MessageEffect
    {
        None,
        AutoOutcome,
        Reply
    }

    private async Task<MessageEffect> ProcessMessageAsync(ReplyMailbox mailbox, SenderAccount sender, long uidValidity,
        InboxFetchedMessage fetched, List<DeliveryFailureRule> rules, DateTime nowUtc)
    {
        try
        {
            return await _transaction.RunAsync(() => ApplyMessageAsync(mailbox, sender, uidValidity, fetched, rules, nowUtc));
        }
        catch (Exception ex)
        {
            // The transaction rolled back, so nothing was half applied. Record the message as seen without effect, so a
            // message that cannot be applied does not block the folder, and tell an administrator.
            await _inboundRepository.InsertIfNewAsync(new InboundMessage
            {
                BusinessId = mailbox.BusinessId,
                ReplyMailboxId = mailbox.Id,
                FolderName = mailbox.FolderName,
                UidValidity = uidValidity,
                Uid = fetched.Uid,
                InboundMessageIdHeader = Clean(fetched.Facts.MessageId),
                ReceivedAtUtc = ReceivedAt(fetched.Facts, nowUtc),
                Classification = InboundClassification.Unmatched,
                MatchKind = InboundMatchKind.None,
                Evidence = "processing failed: " + ex.GetType().Name
            });
            await SafeAlertAsync($"inbox-apply:{mailbox.Id}", mailbox.BusinessId,
                $"A message in the reply mailbox of sender account {mailbox.SenderAccountId} could not be applied ({ex.GetType().Name}) and was skipped. Check it by hand.");
            return MessageEffect.None;
        }
    }

    private async Task<MessageEffect> ApplyMessageAsync(ReplyMailbox mailbox, SenderAccount sender, long uidValidity,
        InboxFetchedMessage fetched, List<DeliveryFailureRule> rules, DateTime nowUtc)
    {
        var businessId = mailbox.BusinessId;
        var facts = fetched.Facts;
        var classification = InboundClassifier.Classify(facts);
        var fromAddress = EmailAddressHelper.Normalize(facts.FromAddress);

        // Our own mail (a copy of what we sent) is never a reply.
        var isOwn = fromAddress != null
            && (string.Equals(fromAddress, EmailAddressHelper.Normalize(sender.FromAddress), StringComparison.OrdinalIgnoreCase)
                || string.Equals(fromAddress, EmailAddressHelper.Normalize(mailbox.ReplyAddress), StringComparison.OrdinalIgnoreCase));

        // ---- Match: a certain one by Message-ID, else an uncertain one by address or domain (R34.10, R34.11).
        OutreachMessage? matched = null;
        var matchKind = InboundMatchKind.None;
        if (!isOwn)
        {
            foreach (var id in classification.CandidateMessageIds)
            {
                matched = await _messageRepository.FindByMessageIdHeaderAsync(businessId, id);
                if (matched != null)
                {
                    matchKind = InboundMatchKind.MessageId;
                    break;
                }
            }

            if (matched == null && classification.Classification is InboundClassification.Reply or InboundClassification.AutoReply
                && fromAddress != null && EmailAddressHelper.IsValidFormat(fromAddress))
            {
                var domain = EmailAddressHelper.GetDomain(fromAddress);
                var isFreeMail = EmailAddressHelper.IsFreeMailDomain(fromAddress, _options.GetFreeMailDomains());
                matched = await _messageRepository.FindContactedByAddressOrDomainAsync(businessId, fromAddress, isFreeMail ? null : domain);
                if (matched != null)
                    matchKind = InboundMatchKind.AddressOrDomain;
            }
        }

        // ---- Plan the automatic outcome before anything is stored, so the evidence says what happened.
        var outcome = matchKind == InboundMatchKind.MessageId ? classification.AutoOutcome : InboundAutoOutcome.None;
        DeliveryFailureRule? rule = null;
        var needsRuleAlert = false;
        var evidence = classification.Evidence;
        if (outcome == InboundAutoOutcome.HardBounce && facts.DeliveryStatus != null)
        {
            var text = $"{facts.DeliveryStatus.Status} {facts.DeliveryStatus.DiagnosticCode}";
            var ruleMatch = DeliveryFailureService.Classify(rules, null, text);
            rule = ruleMatch.Rule is { FailureClass: DeliveryFailureClass.PermanentRecipient } ? ruleMatch.Rule : null;
            if (rule == null)
            {
                // A class 5 failure that is not a bad recipient (policy, content, reputation) must not suppress the prospect.
                outcome = InboundAutoOutcome.None;
                evidence = Limit((classification.Evidence ?? "5.x.x") + " no recipient rule: record by hand");
                needsRuleAlert = true;
            }
        }

        var finalClassification = matchKind == InboundMatchKind.None && classification.Classification is InboundClassification.Reply or InboundClassification.AutoReply
            ? InboundClassification.Unmatched
            : classification.Classification;

        // Only a matched message keeps the sender address (data minimisation); an unrelated message keeps identifiers only.
        var inbound = new InboundMessage
        {
            BusinessId = businessId,
            ReplyMailboxId = mailbox.Id,
            FolderName = mailbox.FolderName,
            UidValidity = uidValidity,
            Uid = fetched.Uid,
            InboundMessageIdHeader = Clean(facts.MessageId),
            ReceivedAtUtc = ReceivedAt(facts, nowUtc),
            FromAddress = matched != null ? fromAddress : null,
            Classification = finalClassification,
            MatchKind = matchKind,
            OutreachMessageId = matched?.Id,
            Evidence = evidence
        };

        var inboundId = await _inboundRepository.InsertIfNewAsync(inbound);
        if (inboundId == null)
            return MessageEffect.None; // already applied

        if (needsRuleAlert && matched is { IsDryRun: false })
            await SafeAlertAsync($"inbox-dsn-rule:{mailbox.Id}", businessId,
                $"A delivery failure report for sender account {mailbox.SenderAccountId} is not a bad recipient (for example a policy block or a full mailbox), so no outcome was recorded. Check the Delivery problems list and the sender.");

        // ---- Effects. Only a certain match has any (R34.11); a dry-run email never has (R34.18).
        if (matched == null || matchKind != InboundMatchKind.MessageId || matched.IsDryRun)
            return MessageEffect.None;

        // An email in Unknown status that got an answer or a report: evidence for the Operator, never resolved here (R34.25).
        if (matched.Status == OutreachMessageStatus.Unknown)
            await _messageRepository.MarkDeliveryEvidenceAsync(matched.Id, businessId);

        if (outcome != InboundAutoOutcome.None)
        {
            var type = outcome switch
            {
                InboundAutoOutcome.HardBounce => OutcomeType.HardBounce,
                InboundAutoOutcome.TemporaryDeliveryFailure => OutcomeType.TemporaryDeliveryFailure,
                _ => OutcomeType.OutOfOffice
            };
            var note = Limit("Recorded automatically from the reply mailbox: " + (evidence ?? type.ToString()));

            var recorded = await _outcomeService.RecordAsync(businessId, matched.ProspectId, matched.ProspectCampaignId, type, note,
                rule?.Id, SystemUserId, nowUtc, new AutoOutcomeContext(matched, inboundId.Value));
            if (recorded.Success && recorded.Data != null)
            {
                await _inboundRepository.SetOutcomeAsync(inboundId.Value, businessId, recorded.Data.OutcomeRecordId);
                return MessageEffect.AutoOutcome;
            }

            return MessageEffect.None;
        }

        // Any other certain match from the prospect: a reply (R34.15). Reports without an outcome are not replies.
        if (finalClassification == InboundClassification.Reply)
        {
            await _messageRepository.MarkReplyReceivedAsync(matched.Id, businessId, inbound.ReceivedAtUtc);
            await _messageRepository.CancelUnsentFollowUpsForProspectAsync(businessId, matched.ProspectId, "Reply received");
            return MessageEffect.Reply;
        }

        return MessageEffect.None;
    }

    private static DateTime ReceivedAt(InboundMessageFacts facts, DateTime nowUtc) =>
        facts.ReceivedAtUtc == default ? nowUtc : facts.ReceivedAtUtc;

    private static string? Clean(string? messageId)
    {
        var trimmed = messageId?.Trim().Trim('<', '>');
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static string Limit(string value) => value.Length <= 200 ? value : value[..200];

    private async Task SafeAlertAsync(string key, int businessId, string message)
    {
        try
        {
            await _adminAlert.RaiseAsync(key, message, businessId);
        }
        catch (Exception ex)
        {
            // An alert that cannot be sent must not stop the reader.
        }
    }
}
