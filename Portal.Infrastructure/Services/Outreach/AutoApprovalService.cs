using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>What one automatic approval pass did.</summary>
/// <param name="FailedCampaigns">Campaigns whose pass stopped with an error; the next cycle tries them again.</param>
/// <param name="LastError">The type of the last error, for the log; never its text, which can hold addresses.</param>
public record AutoApprovalSummary(int Campaigns, int Approved, int LeftInDraft, int FailedCampaigns = 0, string? LastError = null);

/// <summary>
/// Auto_Approve (R5.20 to R5.22, R11.11 to R11.15). A per-campaign setting, off by default, that approves clean first
/// emails without an Operator. It can be switched on only after the business has 30 manual approvals, and switching it
/// off revokes the automatic approvals that are not yet sending. A message is approved automatically only when every check
/// of a manual approval passes AND the market policy is Approved AND the sender has a signature; otherwise it stays a Draft
/// with each failed condition recorded for the review queue. A follow-up, an edited message, a message whose approval was ever
/// revoked and a dry-run message are never approved automatically. The approval stores the same values as a manual one, marked
/// automatic, with the id of the user who switched the setting on.
/// </summary>
public class AutoApprovalService
{
    public const int RequiredManualApprovals = ReviewQueueService.AutoApproveUnlockCount;
    public const string AuditEntity = "AutoApprove";
    private const int BatchPerCampaign = 100;

    private readonly OutreachMessageRepository _messageRepository;
    private readonly ProspectCampaignRepository _campaignRepository;
    private readonly SenderAccountRepository _senderRepository;
    private readonly ApprovalCheckService _approvalCheckService;
    private readonly CompliancePolicyService _policyService;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;

    public AutoApprovalService(
        OutreachMessageRepository messageRepository,
        ProspectCampaignRepository campaignRepository,
        SenderAccountRepository senderRepository,
        ApprovalCheckService approvalCheckService,
        CompliancePolicyService policyService,
        AuditEntryRepository auditRepository,
        OutreachTransaction transaction)
    {
        _messageRepository = messageRepository;
        _campaignRepository = campaignRepository;
        _senderRepository = senderRepository;
        _approvalCheckService = approvalCheckService;
        _policyService = policyService;
        _auditRepository = auditRepository;
        _transaction = transaction;
    }

    /// <summary>The manual approvals of the business that count towards the unlock (R5.21).</summary>
    public Task<int> CountManualApprovalsAsync(int businessId) => _messageRepository.CountManualApprovalsAsync(businessId);

    /// <summary>
    /// Switches Auto_Approve on or off. On needs 30 manual approvals in the business (R5.21). Both directions record the user,
    /// the previous value and the time; off also revokes the automatic approvals not yet sending (R5.22).
    /// </summary>
    public async Task<ServiceResult> SetAutoApproveAsync(int businessId, int campaignId, bool isOn, string userId)
    {
        try
        {
            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId);
            if (campaign == null)
                return ServiceResult.Fail("Campaign not found.");
            if (campaign.OutreachChannel != OutreachChannel.Email)
                return ServiceResult.Fail("Auto-approve is only for email campaigns.");
            if (campaign.IsAutoApprove == isOn)
                return ServiceResult.Ok(campaignId);

            if (isOn)
            {
                var count = await _messageRepository.CountManualApprovalsAsync(businessId);
                if (count < RequiredManualApprovals)
                    return ServiceResult.Fail(
                        $"Auto-approve needs {RequiredManualApprovals} emails approved by hand first. This business has {count}. Approve {RequiredManualApprovals - count} more in the review queue.");
            }

            var revoked = 0;
            var changed = await _transaction.RunAsync(async () =>
            {
                if (!await _campaignRepository.SetAutoApproveAsync(campaignId, businessId, isOn))
                    return false;

                if (!isOn)
                {
                    // Each revoked message gets its own entry (R11.9), and counts as revoked for any later pass.
                    var automatic = (await _messageRepository.GetForCampaignAsync(businessId, campaignId,
                            new[] { OutreachMessageStatus.Approved, OutreachMessageStatus.Queued }, messageSequence: 1))
                        .Where(message => message.ApprovalKind == ApprovalKind.Auto)
                        .ToList();
                    revoked = await _messageRepository.RevokeAutoApprovedForCampaignAsync(businessId, campaignId, "Auto-approve switched off");
                    foreach (var message in automatic)
                        await AuditMessageAsync(businessId, message.Id, "ApprovalRevoked", userId, "Revoked: auto-approve switched off.");
                }

                await _auditRepository.InsertAsync(new AuditEntry
                {
                    BusinessId = businessId,
                    EntityType = AuditEntity,
                    EntityId = campaignId,
                    ActionType = isOn ? "SwitchedOn" : "SwitchedOff",
                    ActedByUserId = userId,
                    Detail = $"Auto-approve {(isOn ? "on" : "off")} (was {(isOn ? "off" : "on")})"
                        + (isOn ? "." : $"; {revoked} automatic approval(s) revoked.")
                });
                return true;
            });

            return changed ? ServiceResult.Ok(campaignId) : ServiceResult.Fail("The setting changed in the meantime. Please reload.");
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// One pass over every live email campaign with Auto_Approve on: approves the clean Draft first emails and records why the
    /// others stay Drafts (R11.11, R11.13). Run by the dispatcher cycle, so it covers new imports within one cycle.
    /// One campaign failing never stops the others.
    /// </summary>
    public async Task<AutoApprovalSummary> ApproveEligibleAsync()
    {
        try
        {
            int campaigns = 0, approved = 0, left = 0, failed = 0;
            string? lastError = null;
            foreach (var campaign in await _campaignRepository.GetAutoApproveCampaignsUnfilteredAsync())
            {
                try
                {
                    var result = await ApproveCampaignAsync(campaign);
                    if (result == null)
                        continue;
                    campaigns++;
                    approved += result.Value.Approved;
                    left += result.Value.Left;
                }
                catch (Exception ex)
                {
                    // One campaign never stops the others; the caller logs the count and the type, and the next cycle tries again.
                    failed++;
                    lastError = $"campaign {campaign.Id}: {ex.GetType().Name}";
                }
            }

            return new AutoApprovalSummary(campaigns, approved, left, failed, lastError);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Null when the campaign is skipped before any message is looked at.</summary>
    private async Task<(int Approved, int Left)?> ApproveCampaignAsync(ProspectCampaign campaign)
    {
        var businessId = campaign.BusinessId;

        // The user who switched it on is the approver of record (R11.12). No record means the switch did not go
        // through this service, so nothing is approved on its authority.
        var approver = await FindSwitchOnUserAsync(businessId, campaign.Id);
        if (approver == null)
            return null;

        // The unlock count is re-checked: manual approvals revoked later could take the business below it.
        if (await _messageRepository.CountManualApprovalsAsync(businessId) < RequiredManualApprovals)
            return null;

        var candidates = await _messageRepository.GetAutoApproveCandidatesAsync(businessId, campaign.Id, BatchPerCampaign);
        if (candidates.Count == 0)
            return (0, 0);

        var policy = await _policyService.GetApprovedAsync(businessId, campaign.MarketCode);
        var sender = campaign.SenderAccountId.HasValue ? await _senderRepository.GetByIdAsync(campaign.SenderAccountId.Value, businessId) : null;

        int approved = 0, left = 0;
        foreach (var message in candidates)
        {
            var failed = new List<string>();
            if (policy == null)
                failed.Add($"The compliance policy of market {campaign.MarketCode ?? "(none)"} is not approved.");
            if (sender == null || string.IsNullOrWhiteSpace(sender.Signature))
                failed.Add("The sender account has no signature.");

            var check = await _approvalCheckService.CheckAsync(businessId, message, isManualApproval: false);
            failed.AddRange(check.Problems);

            if (failed.Count > 0)
            {
                var text = string.Join(" | ", failed.Distinct());
                if (!string.Equals(message.FailedConditions, text.Length > 1000 ? text[..1000] : text, StringComparison.Ordinal))
                    await _messageRepository.RecordFailedConditionsAsync(message.Id, businessId, text);
                left++;
                continue;
            }

            // The row version makes a concurrent edit win: an edited message is no longer a candidate.
            if (!await _messageRepository.ApproveAsync(message.Id, businessId, check.ContentHash, approver, ApprovalKind.Auto,
                    policy!.VersionNumber, message.RowVersion))
            {
                left++;
                continue;
            }

            await AuditMessageAsync(businessId, message.Id, "AutoApproved", approver,
                $"Approved automatically (sequence 1, policy v{policy.VersionNumber}, auto-approve switched on by that user).", check.ContentHash);
            approved++;
        }

        return (approved, left);
    }

    private async Task<string?> FindSwitchOnUserAsync(int businessId, int campaignId)
    {
        var entries = await _auditRepository.GetForEntityAsync(businessId, AuditEntity, campaignId);
        // Newest first: the latest switch decides, so a campaign switched off is never approved on an old authority.
        var latest = entries.FirstOrDefault(entry => entry.ActionType == "SwitchedOn" || entry.ActionType == "SwitchedOff");
        return latest is { ActionType: "SwitchedOn" } ? latest.ActedByUserId : null;
    }

    private Task<int> AuditMessageAsync(int businessId, int messageId, string action, string userId, string detail, string? contentHash = null) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = OutreachMessageService.ApprovalAuditEntity,
            EntityId = messageId,
            ActionType = action,
            ActedByUserId = userId,
            ContentHash = contentHash,
            Detail = detail
        });
}
