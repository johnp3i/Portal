using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>What recording an outcome did, for the result message.</summary>
public record OutcomeRecordResult(int OutcomeRecordId, int CancelledMessages, bool IsAddressSuppressed, bool IsCampaignPaused);

/// <summary>The inbound message and the email it matched, when the Inbox_Reader records an outcome automatically (R34.18).</summary>
public record AutoOutcomeContext(OutreachMessage Message, int InboundMessageId);

/// <summary>How one outcome type is recorded and what it cascades to (R22.4 to R22.8).</summary>
public record OutcomeTypeInfo(OutcomeType Type, string Label, bool IsReply, bool NeedsSentEmail, byte ActivityType, byte? Sentiment);

/// <summary>
/// Manual outcome recording (task 16, R22.1 to R22.8, R22.16 to R22.19, R21.9 to R21.11, R25.11,
/// R33.16). One outcome per action. The outcome, its ProspectActivity and every cascade run in one
/// transaction: a failure anywhere rolls everything back (R22.3).
///
/// Cascades:
/// - any reply (positive, question, neutral, negative): the prospect's unsent follow-ups are cancelled;
/// - negative reply: also every unsent email to the prospect, and an Objection suppression of the
///   address, so no campaign of the business emails it again (R22.5);
/// - opt-out by reply: a reason is required; a Reply suppression of the address and every unsent email cancelled;
/// - hard bounce: the reason is picked from the active Permanent recipient rules and applied through
///   <see cref="DeliveryFailureActionService"/> (suppression and the "2 hard bounces in the first 20 sends"
///   stop trigger), and every unsent email to the prospect is cancelled;
/// - temporary delivery failure, out-of-office, no response observed: recorded only.
/// Conversion and disqualification cancel unsent mail in ProspectService (R12.13), not here.
/// </summary>
public class OutcomeService
{
    public const int MaxNoteLength = 1000;
    public const int MaxOptOutReasonLength = SuppressionService.MaxReasonLength;
    public const byte ActivityTypeEmail = 3;
    public const byte ActivityTypeNote = 6;
    public const byte SentimentPositive = 1;
    public const byte SentimentNeutral = 2;
    public const byte SentimentNegative = 3;
    private const string AuditEntity = "OutcomeRecord";

    public static readonly IReadOnlyList<OutcomeTypeInfo> Types = new[]
    {
        new OutcomeTypeInfo(OutcomeType.PositiveReply, "Positive reply", true, false, ActivityTypeEmail, SentimentPositive),
        new OutcomeTypeInfo(OutcomeType.Question, "Question", true, false, ActivityTypeEmail, SentimentNeutral),
        new OutcomeTypeInfo(OutcomeType.NeutralReply, "Neutral reply", true, false, ActivityTypeEmail, SentimentNeutral),
        new OutcomeTypeInfo(OutcomeType.NegativeReply, "Negative reply", true, false, ActivityTypeEmail, SentimentNegative),
        new OutcomeTypeInfo(OutcomeType.OptOut, "Opt-out by reply", false, false, ActivityTypeEmail, SentimentNegative),
        new OutcomeTypeInfo(OutcomeType.HardBounce, "Hard bounce", false, true, ActivityTypeNote, null),
        new OutcomeTypeInfo(OutcomeType.TemporaryDeliveryFailure, "Temporary delivery failure", false, true, ActivityTypeNote, null),
        new OutcomeTypeInfo(OutcomeType.OutOfOffice, "Out-of-office", false, false, ActivityTypeEmail, null),
        new OutcomeTypeInfo(OutcomeType.NoResponseObserved, "No response observed", false, false, ActivityTypeNote, null)
    };

    public static OutcomeTypeInfo? Find(OutcomeType type) => Types.FirstOrDefault(info => info.Type == type);

    public static string Label(OutcomeType type) => Find(type)?.Label ?? type.ToString();

    private readonly OutcomeRepository _outcomeRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly ProspectRepository _prospectRepository;
    private readonly ProspectActivityRepository _activityRepository;
    private readonly DeliveryFailureRuleRepository _ruleRepository;
    private readonly SuppressionService _suppressionService;
    private readonly DeliveryFailureActionService _failureActionService;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;

    public OutcomeService(
        OutcomeRepository outcomeRepository,
        OutreachMessageRepository messageRepository,
        ProspectRepository prospectRepository,
        ProspectActivityRepository activityRepository,
        DeliveryFailureRuleRepository ruleRepository,
        SuppressionService suppressionService,
        DeliveryFailureActionService failureActionService,
        AuditEntryRepository auditRepository,
        OutreachTransaction transaction)
    {
        _outcomeRepository = outcomeRepository;
        _messageRepository = messageRepository;
        _prospectRepository = prospectRepository;
        _activityRepository = activityRepository;
        _ruleRepository = ruleRepository;
        _suppressionService = suppressionService;
        _failureActionService = failureActionService;
        _auditRepository = auditRepository;
        _transaction = transaction;
    }

    /// <summary>The outcomes of a prospect, newest first.</summary>
    public Task<List<OutcomeRecord>> GetForProspectAsync(int businessId, int prospectId) =>
        _outcomeRepository.GetForProspectAsync(businessId, prospectId);

    /// <summary>The reasons a hard bounce can be recorded with: the active Permanent recipient rules (R33.16).</summary>
    public async Task<List<DeliveryFailureRule>> GetHardBounceReasonsAsync()
    {
        try
        {
            return (await _ruleRepository.GetActiveAsync())
                .Where(rule => rule.FailureClass == DeliveryFailureClass.PermanentRecipient)
                .ToList();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// The email an outcome is about: the newest real email of the prospect in the campaign that the
    /// mail server accepted. Null when there is none (for example only dry runs so far).
    /// </summary>
    public async Task<OutreachMessage?> FindSentEmailAsync(int businessId, int prospectId, int campaignId)
    {
        try
        {
            return (await _messageRepository.GetForProspectAsync(businessId, prospectId))
                .Where(message => message.ProspectCampaignId == campaignId && !message.IsDryRun
                    && message.Status == OutreachMessageStatus.Accepted)
                .OrderByDescending(message => message.AcceptedAtUtc)
                .ThenByDescending(message => message.Id)
                .FirstOrDefault();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Validates and records one outcome with its activity and cascades, all or nothing.</summary>
    public async Task<ServiceResult<OutcomeRecordResult>> RecordAsync(int businessId, int prospectId, int campaignId,
        OutcomeType type, string? note, int? deliveryFailureRuleId, string userId, DateTime nowUtc,
        AutoOutcomeContext? auto = null)
    {
        try
        {
            var info = Find(type);
            if (info == null)
                return ServiceResult<OutcomeRecordResult>.Fail("Choose an outcome.");

            var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            if (trimmedNote is { Length: > MaxNoteLength })
                return ServiceResult<OutcomeRecordResult>.Fail($"The note can have at most {MaxNoteLength} characters.");

            // R21.9, R21.10: an opt-out by reply needs its reason; the note is that reason.
            if (type == OutcomeType.OptOut && (trimmedNote == null || trimmedNote.Length > MaxOptOutReasonLength))
                return ServiceResult<OutcomeRecordResult>.Fail($"An opt-out needs a reason of 1 to {MaxOptOutReasonLength} characters in the note, for example what the reply said.");

            var prospect = await _prospectRepository.GetByIdUnfilteredAsync(prospectId, businessId);
            if (prospect == null || prospect.ProspectCampaignId != campaignId)
                return ServiceResult<OutcomeRecordResult>.Fail("Prospect not found.");

            // An automatic outcome (R34.12 to R34.14) is about the exact email the inbound message matched.
            var sentEmail = auto != null
                ? (auto.Message.ProspectId == prospectId && auto.Message.ProspectCampaignId == campaignId && !auto.Message.IsDryRun
                    && auto.Message.Status == OutreachMessageStatus.Accepted ? auto.Message : null)
                : await FindSentEmailAsync(businessId, prospectId, campaignId);
            if (info.NeedsSentEmail && sentEmail == null)
                return ServiceResult<OutcomeRecordResult>.Fail(
                    $"A {info.Label.ToLowerInvariant()} can be recorded only for a real email the mail server accepted. Dry-run emails go to your test mailboxes, never to the prospect.");

            DeliveryFailureRule? rule = null;
            if (type == OutcomeType.HardBounce)
            {
                rule = (await GetHardBounceReasonsAsync()).FirstOrDefault(candidate => candidate.Id == deliveryFailureRuleId);
                if (rule == null)
                    return ServiceResult<OutcomeRecordResult>.Fail("Choose the hard bounce reason from the list.");
            }

            // The address the cascades act on: the one actually emailed, else the prospect's own.
            var address = EmailAddressHelper.Normalize(sentEmail?.RecipientAddress ?? prospect.Email);
            if (address == null && type is OutcomeType.OptOut or OutcomeType.NegativeReply)
                return ServiceResult<OutcomeRecordResult>.Fail("The prospect has no email address to suppress.");

            var result = await _transaction.RunAsync(async () =>
            {
                var outcomeId = await _outcomeRepository.InsertAsync(new OutcomeRecord
                {
                    BusinessId = businessId,
                    ProspectId = prospectId,
                    ProspectCampaignId = campaignId,
                    OutreachMessageId = sentEmail?.Id,
                    OutcomeType = type,
                    DeliveryFailureRuleId = rule?.Id,
                    Note = trimmedNote,
                    RecordedByUserId = auto != null ? null : userId,
                    IsAutoRecorded = auto != null,
                    ReviewStatus = auto != null ? OutcomeReviewStatus.Pending : OutcomeReviewStatus.NotRequired,
                    InboundMessageId = auto?.InboundMessageId
                });

                await _activityRepository.InsertAsync(new ProspectActivity
                {
                    BusinessId = businessId,
                    ProspectId = prospectId,
                    ActivityType = info.ActivityType,
                    OccurredAtUtc = nowUtc,
                    PerformedByUserId = userId,
                    Sentiment = info.Sentiment,
                    IsFollowUp = false,
                    Outcome = ActivityOutcome(info, rule),
                    // R22.17: nothing beyond the operator's own note.
                    Notes = trimmedNote
                });

                var cancelled = 0;
                var isSuppressed = false;
                var isCampaignPaused = false;
                var reason = "Outcome recorded: " + info.Label;

                if (info.IsReply)
                    cancelled += await _messageRepository.CancelUnsentFollowUpsForProspectAsync(businessId, prospectId, reason);

                switch (type)
                {
                    case OutcomeType.NegativeReply:
                    {
                        var suppression = await _suppressionService.SuppressAddressAsync(businessId, address!, SuppressionSource.Objection,
                            trimmedNote ?? "Negative reply", userId, outcomeId);
                        isSuppressed = suppression.IsCreated;
                        cancelled += suppression.CancelledMessages;
                        cancelled += await _messageRepository.CancelUnsentForProspectAsync(businessId, prospectId, reason);
                        break;
                    }
                    case OutcomeType.OptOut:
                    {
                        var suppression = await _suppressionService.SuppressAddressAsync(businessId, address!, SuppressionSource.Reply,
                            trimmedNote, userId, outcomeId);
                        isSuppressed = suppression.IsCreated;
                        cancelled += suppression.CancelledMessages;
                        cancelled += await _messageRepository.CancelUnsentForProspectAsync(businessId, prospectId, reason);
                        break;
                    }
                    case OutcomeType.HardBounce:
                    {
                        var applied = await _failureActionService.ApplyAsync(businessId, sentEmail!, rule!, outcomeId);
                        isSuppressed = applied.IsAddressSuppressed;
                        cancelled += applied.CancelledMessages;
                        isCampaignPaused = applied.IsCampaignPaused;
                        cancelled += await _messageRepository.CancelUnsentForProspectAsync(businessId, prospectId, reason);
                        // R25.11 counts an operator-recorded hard bounce even when its rule is not marked as one.
                        if (!rule!.IsHardBounce)
                            isCampaignPaused = await _failureActionService.EvaluateStopTriggerAsync(businessId, campaignId);
                        break;
                    }
                }

                await _auditRepository.InsertAsync(new AuditEntry
                {
                    BusinessId = businessId,
                    EntityType = AuditEntity,
                    EntityId = outcomeId,
                    ActionType = "Recorded",
                    ActedByUserId = userId,
                    Detail = $"{info.Label} recorded for prospect {prospectId}" + (rule == null ? "" : $" (reason: {rule.ReasonName})")
                        + $"; {cancelled} unsent email(s) cancelled" + (isSuppressed ? "; address suppressed" : "")
                        + (isCampaignPaused ? "; campaign paused by the stop trigger" : "") + "."
                });

                return new OutcomeRecordResult(outcomeId, cancelled, isSuppressed, isCampaignPaused);
            });

            return ServiceResult<OutcomeRecordResult>.Ok(result);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static string ActivityOutcome(OutcomeTypeInfo info, DeliveryFailureRule? rule)
    {
        var text = info.Type switch
        {
            OutcomeType.HardBounce => $"Email hard bounce: {rule?.ReasonName}",
            OutcomeType.TemporaryDeliveryFailure => "Email temporary delivery failure",
            OutcomeType.NoResponseObserved => "No response observed to the outreach email",
            OutcomeType.OutOfOffice => "Out-of-office reply to the outreach email",
            OutcomeType.OptOut => "Opted out by reply: never contact this address again",
            _ => $"Reply to the outreach email: {info.Label.ToLowerInvariant()}"
        };
        return text.Length > 200 ? text[..200] : text;
    }
}
