using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>A Draft that cannot be approved now, with every reason (the "Needs attention" list).</summary>
public record ReviewAttentionItem(int MessageId, int ProspectId, string ProspectName, string RecipientAddress, IReadOnlyList<string> Problems);

/// <summary>One screen of the Review_Queue (task 15.1, mockup tab 7).</summary>
public record ReviewQueueView
{
    /// <summary>Draft initial messages of the campaign, in stable order (R10.6).</summary>
    public int TotalCount { get; init; }

    /// <summary>1-based position of <see cref="Current"/>; 0 when the queue is empty.</summary>
    public int Position { get; init; }

    public OutreachMessage? Current { get; init; }
    public string? CurrentProspectName { get; init; }
    public ApprovalCheckResult? CurrentCheck { get; init; }

    /// <summary>The composer output, exactly what is sent; null when an element is missing.</summary>
    public ComposedOutreachMessage? Preview { get; init; }
    public IReadOnlyList<string> PreviewMissing { get; init; } = Array.Empty<string>();
    public string? FromLine { get; init; }

    /// <summary>
    /// The message after <see cref="Current"/>, wrapping to the first, for Skip and for Approve and
    /// next (an approved message leaves the queue, so the same id is next). Null when Current is the only one.
    /// </summary>
    public int? NextMessageId { get; init; }

    public List<ReviewAttentionItem> Attention { get; init; } = new();

    /// <summary>Real initial messages of the business approved by hand, towards the Auto_Approve unlock.</summary>
    public int ManualApprovals { get; init; }

    public bool IsPolicyApproved { get; init; }
}

/// <summary>
/// Read side of the Review_Queue (R10.6 to R10.10, R10.15, R11.13): Draft initial messages only,
/// one at a time, with the same approval checks and the same composer the sender uses. Approve and
/// Edit go through <see cref="OutreachMessageService"/>, which checks everything again.
/// </summary>
public class ReviewQueueService
{
    /// <summary>Manual approvals needed in the business before Auto_Approve can be switched on.</summary>
    public const int AutoApproveUnlockCount = 30;

    private readonly OutreachMessageRepository _messageRepository;
    private readonly ApprovalCheckService _approvalCheckService;
    private readonly CompliancePolicyService _policyService;
    private readonly OutreachOptions _options;

    public ReviewQueueService(OutreachMessageRepository messageRepository, ApprovalCheckService approvalCheckService,
        CompliancePolicyService policyService, OutreachOptions options)
    {
        _messageRepository = messageRepository;
        _approvalCheckService = approvalCheckService;
        _policyService = policyService;
        _options = options;
    }

    /// <summary>
    /// The queue of a campaign showing <paramref name="messageId"/>, or the first message when it is
    /// not (or no longer) in the queue. Follow-ups never appear (R10.15); in dry run only the dry-run
    /// drafts appear, as on the prospect page.
    /// </summary>
    public async Task<ReviewQueueView> GetAsync(int businessId, Portal.Infrastructure.Entities.Sales.ProspectCampaign campaign, int? messageId)
    {
        try
        {
            var drafts = await _messageRepository.GetForCampaignAsync(businessId, campaign.Id,
                new[] { OutreachMessageStatus.Draft }, messageSequence: 1, isDryRun: campaign.IsDryRun);
            var manualApprovals = await _messageRepository.CountManualApprovalsAsync(businessId);
            var isPolicyApproved = await _policyService.GetApprovedAsync(businessId, campaign.MarketCode) != null;

            if (drafts.Count == 0)
                return new ReviewQueueView { ManualApprovals = manualApprovals, IsPolicyApproved = isPolicyApproved };

            // One load per draft: the current message needs it for the preview, the rest for the attention list.
            var inputs = new List<ApprovalCheckInput>(drafts.Count);
            foreach (var draft in drafts)
                inputs.Add(await _approvalCheckService.LoadInputAsync(businessId, draft));
            var checks = inputs.Select(input => ApprovalCheckService.Check(input, _options)).ToList();

            var index = messageId.HasValue ? drafts.FindIndex(draft => draft.Id == messageId.Value) : -1;
            if (index < 0)
                index = 0;

            var current = inputs[index];
            var (preview, missing, fromLine) = BuildPreview(current);

            return new ReviewQueueView
            {
                TotalCount = drafts.Count,
                Position = index + 1,
                Current = current.Message,
                CurrentProspectName = current.Prospect?.Name,
                CurrentCheck = checks[index],
                Preview = preview,
                PreviewMissing = missing,
                FromLine = fromLine,
                NextMessageId = drafts.Count > 1 ? drafts[(index + 1) % drafts.Count].Id : null,
                Attention = inputs.Zip(checks)
                    .Where(pair => !pair.Second.CanApprove)
                    .Select(pair => new ReviewAttentionItem(pair.First.Message.Id, pair.First.Message.ProspectId,
                        pair.First.Prospect?.Name ?? "Prospect not found", pair.First.Message.RecipientAddress, pair.Second.Problems))
                    .ToList(),
                ManualApprovals = manualApprovals,
                IsPolicyApproved = isPolicyApproved
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The composer output for the preview, or the missing elements; shared with the follow-up review.</summary>
    internal static (ComposedOutreachMessage? Preview, IReadOnlyList<string> Missing, string? FromLine) BuildPreview(ApprovalCheckInput input)
    {
        if (input.Sender == null || input.Profile == null)
            return (null, new[] { input.Sender == null ? "Sender account" : "Outreach profile" }, null);

        var composeInput = OutreachComposeInputFactory.Build(input.Message, input.Sender, input.Profile, input.Prospect,
            input.CompanyRegistrationNumber, input.OptOutBaseUrl);
        var missing = OutreachMessageComposer.FindMissingElements(composeInput);
        var fromLine = $"{input.Sender.DisplayName} <{input.Sender.FromAddress}>";
        return missing.Count > 0 ? (null, missing, fromLine) : (OutreachMessageComposer.Compose(composeInput), missing, fromLine);
    }
}
