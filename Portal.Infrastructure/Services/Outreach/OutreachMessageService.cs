using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>The outcome of "Retry all eligible": what was requeued and, grouped, why the rest was skipped (R33.14).</summary>
public record RetryAllResult(int Requeued, int Skipped, IReadOnlyList<string> SkippedReasons);

/// <summary>
/// Operator actions on Outreach_Messages (R10, R11, R16.8, R16.9, R33.13, R33.15): edit with
/// RowVersion, manual approval, revoke, Unknown reconciliation, Retry, correct address and
/// re-send. Promotion to Queued is the dispatcher's job, never the approve action's.
/// </summary>
public class OutreachMessageService
{
    public const string ApprovalAuditEntity = "OutreachMessage";
    public const string ManualApprovalAction = "ApprovedManually";
    private const int MaxReasonLength = 500;

    private readonly OutreachMessageRepository _messageRepository;
    private readonly ProspectRepository _prospectRepository;
    private readonly ProspectCampaignRepository _campaignRepository;
    private readonly ApprovalCheckService _approvalCheckService;
    private readonly EligibilityService _eligibilityService;
    private readonly SuppressionService _suppressionService;
    private readonly CompliancePolicyService _policyService;
    private readonly DeliveryFailureRuleRepository _ruleRepository;
    private readonly AuditEntryRepository _auditRepository;

    public OutreachMessageService(
        OutreachMessageRepository messageRepository,
        ProspectRepository prospectRepository,
        ProspectCampaignRepository campaignRepository,
        ApprovalCheckService approvalCheckService,
        EligibilityService eligibilityService,
        SuppressionService suppressionService,
        CompliancePolicyService policyService,
        DeliveryFailureRuleRepository ruleRepository,
        AuditEntryRepository auditRepository)
    {
        _messageRepository = messageRepository;
        _prospectRepository = prospectRepository;
        _campaignRepository = campaignRepository;
        _approvalCheckService = approvalCheckService;
        _eligibilityService = eligibilityService;
        _suppressionService = suppressionService;
        _policyService = policyService;
        _ruleRepository = ruleRepository;
        _auditRepository = auditRepository;
    }

    public Task<OutreachMessage?> GetAsync(int businessId, int messageId) => _messageRepository.GetByIdAsync(messageId, businessId);

    /// <summary>Every outreach message of a prospect, sequence then id order.</summary>
    public Task<List<OutreachMessage>> GetForProspectAsync(int businessId, int prospectId) =>
        _messageRepository.GetForProspectAsync(businessId, prospectId);

    /// <summary>
    /// Saves edited text (R10.3, R10.4). The approval is cleared and the message marked as manually
    /// edited. A concurrent change is detected through RowVersion (R30.3).
    /// </summary>
    public async Task<ServiceResult> EditAsync(int businessId, int messageId, string? subject, string? body, byte[] rowVersion, string userId)
    {
        try
        {
            var errors = OutreachTextRules.ValidateLengths(subject, body);
            if (errors.Count > 0)
                return ServiceResult.Fail(string.Join(" ", errors));

            var message = await _messageRepository.GetByIdAsync(messageId, businessId);
            if (message == null)
                return ServiceResult.Fail("Message not found.");
            if (MessageStateGuard.IsTerminal(message.Status) || message.Status == OutreachMessageStatus.Sending)
                return ServiceResult.Fail("This message can no longer be edited.");

            var cleanBody = OutreachTextRules.NormalizeLineEndings(body).Trim('\n');
            if (!await _messageRepository.UpdateContentAsync(messageId, businessId, subject!.Trim(), cleanBody, rowVersion))
                return ServiceResult.Fail("The message was changed by someone else. Please reload it and try again.");

            if (message.Status != OutreachMessageStatus.Draft)
                await AuditAsync(businessId, messageId, "ApprovalRevoked", userId, "Approval revoked: text edited.");
            await AuditAsync(businessId, messageId, "Edited", userId, "Subject or body edited.",
                OutreachTextRules.ComputeContentHash(subject.Trim(), cleanBody));
            return ServiceResult.Ok(messageId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Manual approval of an initial message (R11, R10.15). Every check must pass; the Content_Hash
    /// and the current policy version (or none) are stored, and an audit entry is written.
    /// </summary>
    public async Task<ServiceResult<ApprovalCheckResult>> ApproveAsync(int businessId, int messageId, byte[] rowVersion, string userId)
    {
        try
        {
            var message = await _messageRepository.GetByIdAsync(messageId, businessId);
            if (message == null)
                return ServiceResult<ApprovalCheckResult>.Fail("Message not found.");

            var check = await _approvalCheckService.CheckAsync(businessId, message, isManualApproval: true);
            if (!check.CanApprove)
                return new ServiceResult<ApprovalCheckResult> { Success = false, Message = string.Join(" ", check.Problems), Data = check };

            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(message.ProspectCampaignId, businessId);
            var policy = await _policyService.GetApprovedAsync(businessId, campaign?.MarketCode);

            if (!await _messageRepository.ApproveAsync(messageId, businessId, check.ContentHash, userId, ApprovalKind.Manual,
                    policy?.VersionNumber, rowVersion))
                return ServiceResult<ApprovalCheckResult>.Fail("The message was changed by someone else. Please reload it and try again.");

            await AuditAsync(businessId, messageId, ManualApprovalAction, userId,
                $"Approved manually (sequence {message.MessageSequence}, policy {(policy == null ? "none" : "v" + policy.VersionNumber)}).",
                check.ContentHash);
            return ServiceResult<ApprovalCheckResult>.Ok(check);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Revokes the approval of an Approved or Queued message, which goes back to Draft (R11).</summary>
    public async Task<ServiceResult> RevokeAsync(int businessId, int messageId, string? reason, string userId)
    {
        try
        {
            var trimmed = reason?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
                return ServiceResult.Fail($"A reason of 1 to {MaxReasonLength} characters is required.");

            if (!await _messageRepository.RevokeApprovalAsync(messageId, businessId, "Revoked: " + trimmed))
                return ServiceResult.Fail("Only an approved or queued message can be revoked.");

            await AuditAsync(businessId, messageId, "ApprovalRevoked", userId, "Revoked: " + trimmed);
            return ServiceResult.Ok(messageId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Records the Operator's reconciliation of an Unknown message (R16.8, R16.9). Confirmed not
    /// sent becomes Failed with the same Dispatch_Key, so a new send needs an explicit action.
    /// Writing the ProspectActivity for "confirmed sent" is the dispatcher's activity writer (task 10).
    /// </summary>
    public async Task<ServiceResult> ResolveUnknownAsync(int businessId, int messageId, UnknownResolution resolution, string userId)
    {
        try
        {
            if (!Enum.IsDefined(resolution))
                return ServiceResult.Fail("Choose confirmed sent or confirmed not sent.");

            if (!await _messageRepository.ResolveUnknownAsync(messageId, businessId, resolution, userId, DateTime.UtcNow))
                return ServiceResult.Fail("Only a message with unknown status can be resolved.");

            await AuditAsync(businessId, messageId, "UnknownResolved", userId, "Resolved: " + resolution);
            return ServiceResult.Ok(messageId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Retry of one Failed message (R33.13, R33.15): only for a Temporary rule or a message resolved
    /// as confirmed not sent, and only while the approval is valid, the prospect eligible and not
    /// suppressed, and the market policy Approved. Each unmet condition is listed.
    /// </summary>
    public async Task<ServiceResult> RetryAsync(int businessId, int messageId, string userId)
    {
        try
        {
            var message = await _messageRepository.GetByIdAsync(messageId, businessId);
            if (message == null)
                return ServiceResult.Fail("Message not found.");

            var problems = await FindRetryProblemsAsync(businessId, message);
            if (problems.Count > 0)
                return ServiceResult.Fail("Retry is not possible: " + string.Join(" ", problems));

            if (!await _messageRepository.RetryAsync(messageId, businessId, DateTime.UtcNow))
                return ServiceResult.Fail("The message changed in the meantime. Please reload and try again.");

            await AuditAsync(businessId, messageId, "Retried", userId, "Returned to the queue with its approval.");
            return ServiceResult.Ok(messageId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Retries every eligible Failed message of one campaign with the rules of a single Retry (R33.14). Unknown messages are
    /// never touched. The result says how many went back to the queue and why the others were skipped.
    /// </summary>
    public async Task<ServiceResult<RetryAllResult>> RetryAllEligibleAsync(int businessId, int campaignId, string userId)
    {
        try
        {
            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId);
            if (campaign == null)
                return ServiceResult<RetryAllResult>.Fail("Campaign not found.");

            var failed = await _messageRepository.GetForCampaignAsync(businessId, campaignId, new[] { OutreachMessageStatus.Failed });
            int requeued = 0, skipped = 0;
            var reasons = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var message in failed)
            {
                var problems = await FindRetryProblemsAsync(businessId, message);
                if (problems.Count == 0)
                {
                    if (await _messageRepository.RetryAsync(message.Id, businessId, DateTime.UtcNow))
                    {
                        await AuditAsync(businessId, message.Id, "Retried", userId, "Returned to the queue with its approval (retry all).");
                        requeued++;
                        continue;
                    }

                    problems = new List<string> { "The message changed in the meantime." };
                }

                skipped++;
                reasons[problems[0]] = reasons.GetValueOrDefault(problems[0]) + 1;
            }

            return ServiceResult<RetryAllResult>.Ok(new RetryAllResult(requeued, skipped,
                reasons.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Value} x {pair.Key}").ToList()));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<string>> FindRetryProblemsAsync(int businessId, OutreachMessage message)
    {
        var problems = new List<string>();

        if (message.Status != OutreachMessageStatus.Failed)
        {
            problems.Add("Only a failed message can be retried.");
            return problems;
        }

        var isConfirmedNotSent = message.UnknownResolution == UnknownResolution.ConfirmedNotSent;
        if (!isConfirmedNotSent)
        {
            var rule = message.LastDeliveryFailureRuleId.HasValue
                ? await _ruleRepository.GetByIdAsync(message.LastDeliveryFailureRuleId.Value)
                : null;
            if (rule == null)
                problems.Add("The failure matched no delivery rule; add a rule or correct the address.");
            else if (rule.FailureClass != DeliveryFailureClass.Temporary)
                problems.Add($"\"{rule.ReasonName}\" is not a temporary failure.");
        }

        if (string.IsNullOrEmpty(message.ApprovedContentHash)
            || message.ApprovedContentHash != OutreachTextRules.ComputeContentHash(message.Subject, message.Body))
            problems.Add("The approval is no longer valid.");

        var eligibility = await _eligibilityService.EvaluateAsync(businessId, message.ProspectId);
        if (eligibility == null)
            problems.Add("The prospect no longer exists.");
        else
            problems.AddRange(eligibility.Missing.Select(condition => $"{condition.Name} is missing."));

        var campaign = await _campaignRepository.GetByIdUnfilteredAsync(message.ProspectCampaignId, businessId);
        if (!message.IsDryRun && await _policyService.GetApprovedAsync(businessId, campaign?.MarketCode) == null)
            problems.Add("The compliance policy of the market is not approved.");

        return problems;
    }

    /// <summary>
    /// Corrects the address of a prospect after a permanent recipient failure (R33.15): the prospect
    /// email changes, verification is cleared, the Failed message returns to Draft on the same row
    /// and every Draft of the prospect points at the new address. A new approval is needed.
    /// </summary>
    public async Task<ServiceResult> CorrectAddressAsync(int businessId, int messageId, string? newAddress, string userId)
    {
        try
        {
            if (!EmailAddressHelper.IsValidFormat(newAddress))
                return ServiceResult.Fail("Enter a valid email address.");

            var message = await _messageRepository.GetByIdAsync(messageId, businessId);
            if (message == null)
                return ServiceResult.Fail("Message not found.");
            if (message.Status != OutreachMessageStatus.Failed)
                return ServiceResult.Fail("Only a failed message can have its address corrected.");

            var normalized = EmailAddressHelper.Normalize(newAddress)!;
            if (normalized == message.RecipientAddress)
                return ServiceResult.Fail("The new address is the same as the old one.");
            if (await _suppressionService.IsSuppressedAsync(businessId, normalized))
                return ServiceResult.Fail("The new address is suppressed.");

            var prospect = await _prospectRepository.GetByIdUnfilteredAsync(message.ProspectId, businessId);
            if (prospect == null)
                return ServiceResult.Fail("The prospect no longer exists.");

            prospect.Email = newAddress!.Trim();
            await _prospectRepository.UpdateAsync(prospect);
            await _eligibilityService.ClearVerificationAsync(businessId, prospect.Id);

            await _messageRepository.ResendAsync(messageId, businessId);
            await _messageRepository.UpdateDraftRecipientsForProspectAsync(businessId, prospect.Id, normalized);

            await AuditAsync(businessId, messageId, "AddressCorrected", userId, "Address corrected; verification and approval cleared.");
            return ServiceResult.Ok(messageId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Re-send: a Failed message returns to Draft on the same row and needs a fresh approval.</summary>
    public async Task<ServiceResult> ResendAsync(int businessId, int messageId, string userId)
    {
        try
        {
            if (!await _messageRepository.ResendAsync(messageId, businessId))
                return ServiceResult.Fail("Only a failed message can be re-sent.");

            await AuditAsync(businessId, messageId, "Resend", userId, "Returned to Draft for a new approval.");
            return ServiceResult.Ok(messageId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private Task<int> AuditAsync(int businessId, int messageId, string action, string userId, string detail, string? contentHash = null) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = ApprovalAuditEntity,
            EntityId = messageId,
            ActionType = action,
            ActedByUserId = userId,
            ContentHash = contentHash,
            Detail = detail
        });
}
