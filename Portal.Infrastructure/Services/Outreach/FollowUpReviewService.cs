using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>A follow-up that is due but cannot be approved now, with every reason.</summary>
public record FollowUpBlockedItem(int MessageId, int ProspectId, string ProspectName, string RecipientAddress,
    IReadOnlyList<string> Reasons, bool HasUnknown);

/// <summary>A follow-up that is not due yet.</summary>
public record FollowUpNotDueItem(int MessageId, int ProspectId, string ProspectName, DateTime? FirstEmailAcceptedAtUtc, DateOnly? DueDate);

/// <summary>One screen of the follow-up review (task 22.1, mockup tab 14).</summary>
public record FollowUpQueueView
{
    /// <summary>Follow-ups Due for review in the campaign's mode, oldest first.</summary>
    public int TotalCount { get; init; }

    /// <summary>1-based position of <see cref="Current"/>; 0 when nothing is due.</summary>
    public int Position { get; init; }

    public OutreachMessage? Current { get; init; }
    public string? CurrentProspectName { get; init; }

    /// <summary>Everything that blocks approving <see cref="Current"/>; empty when it can be approved.</summary>
    public IReadOnlyList<string> CurrentBlockers { get; init; } = Array.Empty<string>();

    public ComposedOutreachMessage? Preview { get; init; }
    public IReadOnlyList<string> PreviewMissing { get; init; } = Array.Empty<string>();
    public string? FromLine { get; init; }

    /// <summary>The subject that will be sent: the first email's when it has a stored Message-ID (R19.3), otherwise the follow-up's own (R19.4).</summary>
    public string? SentSubject { get; init; }

    /// <summary>True when the follow-up will be sent in the same thread as the first email.</summary>
    public bool IsThreaded { get; init; }

    public DateTime? FirstEmailAcceptedAtUtc { get; init; }
    public IReadOnlyList<OutcomeRecord> CurrentOutcomes { get; init; } = Array.Empty<OutcomeRecord>();

    /// <summary>When an approval given now would expire (23:59:59 today in the sender's time zone).</summary>
    public DateTime? ExpiresAtUtc { get; init; }
    public string? TimeZoneId { get; init; }

    /// <summary>True when the sender's send window does not open again before the approval would expire.</summary>
    public bool IsWindowClosedForToday { get; init; }

    /// <summary>The next due follow-up, wrapping; null when <see cref="Current"/> is the only one.</summary>
    public int? NextMessageId { get; init; }

    public List<FollowUpBlockedItem> Blocked { get; init; } = new();
    public List<FollowUpNotDueItem> NotDue { get; init; } = new();
    public bool IsPolicyApproved { get; init; }

    /// <summary>Draft first emails of the campaign, for the First emails / Follow-ups switch.</summary>
    public int FirstEmailCount { get; init; }
}

/// <summary>
/// The Follow_Up_Review (task 22.1, R22.10 to R22.15, mockup tab 14): the queue of follow-ups Due
/// for review, one at a time with the exact preview and subject, the blocking reasons, and the
/// approval that needs both confirmations and expires at the end of the sender's local day. Edits
/// use <see cref="OutreachMessageService.EditAsync"/>; the dispatcher checks the approval again.
/// </summary>
public class FollowUpReviewService
{
    public const string AuditApproved = "FollowUpReviewApproved";

    private static readonly OutcomeType[] BlockingOutcomes =
    {
        OutcomeType.PositiveReply, OutcomeType.Question, OutcomeType.NeutralReply, OutcomeType.NegativeReply, OutcomeType.OptOut
    };

    private readonly OutreachMessageRepository _messageRepository;
    private readonly ApprovalCheckService _approvalCheckService;
    private readonly CompliancePolicyService _policyService;
    private readonly OutcomeRepository _outcomeRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly Portal.Infrastructure.Repositories.Sales.ProspectCampaignRepository _campaignRepository;
    private readonly OutreachOptions _options;

    public FollowUpReviewService(OutreachMessageRepository messageRepository, ApprovalCheckService approvalCheckService,
        CompliancePolicyService policyService, OutcomeRepository outcomeRepository, AuditEntryRepository auditRepository,
        Portal.Infrastructure.Repositories.Sales.ProspectCampaignRepository campaignRepository, OutreachOptions options)
    {
        _campaignRepository = campaignRepository;
        _messageRepository = messageRepository;
        _approvalCheckService = approvalCheckService;
        _policyService = policyService;
        _outcomeRepository = outcomeRepository;
        _auditRepository = auditRepository;
        _options = options;
    }

    public async Task<FollowUpQueueView> GetQueueAsync(int businessId, ProspectCampaign campaign, int? messageId, DateTime nowUtc)
    {
        try
        {
            var drafts = await _messageRepository.GetForCampaignAsync(businessId, campaign.Id,
                new[] { OutreachMessageStatus.Draft }, messageSequence: null, isDryRun: campaign.IsDryRun);
            var firstEmailCount = drafts.Count(message => message.MessageSequence == 1);
            var due = drafts.Where(message => message.MessageSequence == 2 && message.FollowUpReviewState == FollowUpReviewState.DueForReview).ToList();
            var notDue = drafts.Where(message => message.MessageSequence == 2 && message.FollowUpReviewState == FollowUpReviewState.NotDue).ToList();
            var isPolicyApproved = await _policyService.GetApprovedAsync(businessId, campaign.MarketCode) != null;

            var view = new FollowUpQueueView
            {
                IsPolicyApproved = isPolicyApproved,
                FirstEmailCount = firstEmailCount,
                NotDue = await BuildNotDueAsync(businessId, notDue)
            };
            if (due.Count == 0)
                return view;

            var items = new List<(ApprovalCheckInput Input, IReadOnlyList<string> Blockers, bool HasUnknown)>();
            foreach (var message in due)
            {
                var input = await _approvalCheckService.LoadInputAsync(businessId, message, isManualApproval: false);
                var (blockers, hasUnknown) = await FindBlockersAsync(businessId, input);
                items.Add((input, blockers, hasUnknown));
            }

            var index = messageId.HasValue ? due.FindIndex(message => message.Id == messageId.Value) : -1;
            if (index < 0)
                index = 0;

            var current = items[index].Input;
            var (preview, missing, fromLine) = ReviewQueueService.BuildPreview(current);
            var initial = await FindInitialAsync(businessId, current.Message);
            var isThreaded = !string.IsNullOrWhiteSpace(initial?.MessageIdHeader);
            var timeZoneId = current.Sender?.TimeZoneId;
            var expiresAtUtc = FollowUpScheduler.ApprovalExpiresAtUtc(nowUtc, timeZoneId);

            return view with
            {
                TotalCount = due.Count,
                Position = index + 1,
                Current = current.Message,
                CurrentProspectName = current.Prospect?.Name,
                CurrentBlockers = items[index].Blockers,
                Preview = preview,
                PreviewMissing = missing,
                FromLine = fromLine,
                SentSubject = isThreaded ? initial!.Subject : current.Message.Subject,
                IsThreaded = isThreaded,
                FirstEmailAcceptedAtUtc = initial?.AcceptedAtUtc,
                CurrentOutcomes = await _outcomeRepository.GetForProspectAsync(businessId, current.Message.ProspectId),
                ExpiresAtUtc = expiresAtUtc,
                TimeZoneId = timeZoneId,
                IsWindowClosedForToday = IsWindowClosedForToday(current.Sender, nowUtc, expiresAtUtc),
                NextMessageId = due.Count > 1 ? due[(index + 1) % due.Count].Id : null,
                Blocked = items.Where(item => item.Blockers.Count > 0)
                    .Select(item => new FollowUpBlockedItem(item.Input.Message.Id, item.Input.Message.ProspectId,
                        item.Input.Prospect?.Name ?? "Prospect not found", item.Input.Message.RecipientAddress, item.Blockers, item.HasUnknown))
                    .ToList()
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Approves one follow-up after both confirmations (R22.11, R22.12): the content hash, the
    /// reviewer, the time and an expiry at 23:59:59 of the sender's local day are stored, with an
    /// audit entry recording both confirmations. Every blocking condition is checked again here.
    /// </summary>
    public async Task<ServiceResult> ApproveAsync(int businessId, int messageId, byte[] rowVersion, bool isMailboxSynchronised,
        bool isOutcomesRecorded, string userId, DateTime nowUtc)
    {
        try
        {
            if (!isMailboxSynchronised || !isOutcomesRecorded)
                return ServiceResult.Fail("Confirm both: the mailbox is synchronised, and replies, bounces and opt-outs are recorded.");

            var message = await _messageRepository.GetByIdAsync(messageId, businessId);
            if (message == null || message.MessageSequence != 2)
                return ServiceResult.Fail("Follow-up not found.");
            if (message.Status != OutreachMessageStatus.Draft || message.FollowUpReviewState != FollowUpReviewState.DueForReview)
                return ServiceResult.Fail("This follow-up is not due for review. Reload the page.");

            var input = await _approvalCheckService.LoadInputAsync(businessId, message, isManualApproval: false);
            var (blockers, _) = await FindBlockersAsync(businessId, input);
            if (blockers.Count > 0)
                return ServiceResult.Fail(string.Join(" ", blockers));

            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(message.ProspectCampaignId, businessId);
            var policy = await _policyService.GetApprovedAsync(businessId, campaign?.MarketCode);
            var contentHash = OutreachTextRules.ComputeContentHash(message.Subject, message.Body);
            var timeZoneId = input.Sender?.TimeZoneId;
            var expiresAtUtc = FollowUpScheduler.ApprovalExpiresAtUtc(nowUtc, timeZoneId);

            if (!await _messageRepository.ApproveFollowUpAsync(messageId, businessId, contentHash, userId, policy?.VersionNumber,
                    nowUtc, expiresAtUtc, rowVersion))
                return ServiceResult.Fail("The follow-up was changed by someone else. Please reload it and try again.");

            await _auditRepository.InsertAsync(new AuditEntry
            {
                BusinessId = businessId,
                EntityType = OutreachMessageService.ApprovalAuditEntity,
                EntityId = messageId,
                ActionType = AuditApproved,
                ActedByUserId = userId,
                ContentHash = contentHash,
                Detail = $"Follow-up review approved. Confirmed: the mailbox is synchronised; replies, bounces and opt-outs are recorded. " +
                         $"Valid until {expiresAtUtc:yyyy-MM-dd HH:mm:ss} UTC (end of day, {timeZoneId ?? "UTC"}); policy " +
                         (policy == null ? "none" : "v" + policy.VersionNumber) + "."
            });
            return ServiceResult.Ok(messageId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The approval checks (R11, follow-up rules) plus the follow-up blocks of R22.14.</summary>
    private async Task<(IReadOnlyList<string> Blockers, bool HasUnknown)> FindBlockersAsync(int businessId, ApprovalCheckInput input)
    {
        var blockers = ApprovalCheckService.Check(input, _options).Problems.ToList();

        var hasUnknown = await _messageRepository.HasUnknownForProspectAsync(businessId, input.Message.ProspectId);
        if (hasUnknown)
            blockers.Add("An email to this prospect is in Unknown status. Reconcile it first.");

        var blocking = (await _outcomeRepository.GetForProspectAsync(businessId, input.Message.ProspectId))
            .Where(outcome => BlockingOutcomes.Contains(outcome.OutcomeType) && outcome.ReviewStatus != OutcomeReviewStatus.Rejected)
            .ToList();
        if (blocking.Count > 0)
            blockers.Add($"The prospect has a recorded {OutcomeService.Label(blocking[0].OutcomeType).ToLowerInvariant()} " +
                         $"({blocking[0].RecordedAtUtc:d MMM yyyy}); a follow-up is not sent after a reply or opt-out.");

        return (blockers, hasUnknown);
    }

    private async Task<OutreachMessage?> FindInitialAsync(int businessId, OutreachMessage followUp) =>
        (await _messageRepository.GetForProspectAsync(businessId, followUp.ProspectId))
        .Where(message => message.MessageSequence == 1 && message.ProspectCampaignId == followUp.ProspectCampaignId
                          && message.IsDryRun == followUp.IsDryRun)
        .OrderByDescending(message => message.Id)
        .FirstOrDefault();

    private async Task<List<FollowUpNotDueItem>> BuildNotDueAsync(int businessId, List<OutreachMessage> notDue)
    {
        var items = new List<FollowUpNotDueItem>();
        foreach (var followUp in notDue)
        {
            var initial = await FindInitialAsync(businessId, followUp);
            // Only follow-ups whose first email went out are on their way; the rest wait for it.
            if (initial?.Status != OutreachMessageStatus.Accepted)
                continue;
            var input = await _approvalCheckService.LoadInputAsync(businessId, followUp, isManualApproval: false);
            items.Add(new FollowUpNotDueItem(followUp.Id, followUp.ProspectId, input.Prospect?.Name ?? "Prospect not found",
                initial.AcceptedAtUtc, followUp.FollowUpDueDate));
        }
        return items.OrderBy(item => item.DueDate ?? DateOnly.MaxValue).ToList();
    }

    private static bool IsWindowClosedForToday(SenderAccount? sender, DateTime nowUtc, DateTime expiresAtUtc)
    {
        if (sender == null)
            return false;
        var opening = OutreachSchedule.NextWindowOpeningUtc(nowUtc, sender.SendDaysMask, sender.SendWindowStartLocal,
            sender.SendWindowEndLocal, sender.TimeZoneId);
        return opening == null || opening.Value > expiresAtUtc;
    }
}
