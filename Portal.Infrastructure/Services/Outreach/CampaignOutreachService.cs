using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Email settings of a campaign (R5).</summary>
public record CampaignEmailSettingsInput
{
    public OutreachChannel Channel { get; init; } = OutreachChannel.Call;
    public int? SenderAccountId { get; init; }
    public int? OutreachProfileId { get; init; }
    public string? MarketCode { get; init; }
    public string? RegionLabel { get; init; }

    /// <summary>Weekly outreach target, planning only; null keeps the stored value.</summary>
    public int? WeeklyTarget { get; init; }
}

/// <summary>Result of activating a campaign for email; the registration number warning never blocks (R4.12).</summary>
public record CampaignActivationResult(bool IsRegistrationNumberMissing);

/// <summary>What switching dry run off will do, shown before the Operator confirms (R23.9, R23.11).</summary>
public record DryRunSwitchPreview(bool CanSwitch, IReadOnlyList<string> IncompleteItems, int RealMessagesToCreate, int ApprovalsToCarryOver);

/// <summary>Outcome of switching dry run off.</summary>
public record DryRunSwitchResult(int RealMessagesCreated, int ApprovalsCarriedOver, int DryRunMessagesCancelled);

/// <summary>
/// Email configuration of a campaign (R5, R23, R25): channel, sender, profile and market, the
/// activation rules, Campaign_Limits, test mailboxes, the dry-run switch with approval carry-over
/// and the campaign kill switch. Auto_Approve is phase A3 and is rejected here (task 21.1).
/// </summary>
public class CampaignOutreachService
{
    public const int DefaultEmailDailyLimit = 5;
    public const int DefaultFollowUpDelayBusinessDays = 7;
    public const int MaxTestMailboxes = 5;
    public const int MaxRegionLabelLength = 100;
    public const int MaxWeeklyTarget = 1000;
    public const int MaxReasonLength = 500;
    private const string AuditEntity = "Campaign";

    private readonly ProspectCampaignRepository _campaignRepository;
    private readonly ProspectRepository _prospectRepository;
    private readonly SenderAccountRepository _senderRepository;
    private readonly OutreachProfileRepository _profileRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly CampaignLimitRepository _limitRepository;
    private readonly CampaignTestMailboxRepository _testMailboxRepository;
    private readonly CompliancePolicyService _policyService;
    private readonly ReadinessService _readinessService;
    private readonly OutreachProfileService _profileService;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;
    private readonly OutreachOptions _options;
    private readonly OutreachMarketService _marketService;
    private readonly EvaluationGroupRepository _groupRepository;

    public CampaignOutreachService(
        ProspectCampaignRepository campaignRepository,
        ProspectRepository prospectRepository,
        SenderAccountRepository senderRepository,
        OutreachProfileRepository profileRepository,
        OutreachMessageRepository messageRepository,
        CampaignLimitRepository limitRepository,
        CampaignTestMailboxRepository testMailboxRepository,
        CompliancePolicyService policyService,
        ReadinessService readinessService,
        OutreachProfileService profileService,
        AuditEntryRepository auditRepository,
        OutreachTransaction transaction,
        OutreachOptions options,
        OutreachMarketService marketService,
        EvaluationGroupRepository groupRepository)
    {
        _marketService = marketService;
        _groupRepository = groupRepository;
        _transaction = transaction;
        _campaignRepository = campaignRepository;
        _prospectRepository = prospectRepository;
        _senderRepository = senderRepository;
        _profileRepository = profileRepository;
        _messageRepository = messageRepository;
        _limitRepository = limitRepository;
        _testMailboxRepository = testMailboxRepository;
        _policyService = policyService;
        _readinessService = readinessService;
        _profileService = profileService;
        _auditRepository = auditRepository;
        _options = options;
    }

    public Task<ProspectCampaign?> GetCampaignAsync(int businessId, int campaignId) =>
        _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId);

    // ------------------------------------------------------------------ settings

    /// <summary>
    /// Saves channel, sender, profile, market and region (R5.1, R5.6, R5.12, R5.13, R5.18). A change of
    /// sender or profile moves the campaign's unsent messages to the new values and back to Draft,
    /// and clears the email activation.
    /// </summary>
    public async Task<ServiceResult> SaveEmailSettingsAsync(int businessId, int campaignId, CampaignEmailSettingsInput input, string userId)
    {
        try
        {
            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId);
            if (campaign == null)
                return ServiceResult.Fail("Campaign not found.");

            var errors = new List<string>();
            if (!Enum.IsDefined(input.Channel))
                errors.Add("Channel must be Call or Email.");

            var region = input.RegionLabel;
            if (region != null && region.Length > 0 && (region.Trim().Length == 0 || region.Trim().Length > MaxRegionLabelLength))
                errors.Add($"Region label must be 1 to {MaxRegionLabelLength} characters.");

            var market = string.IsNullOrWhiteSpace(input.MarketCode) ? null : input.MarketCode.Trim().ToUpperInvariant();
            if (market != null && market != campaign.MarketCode && await _marketService.FindActiveAsync(market) == null)
                errors.Add("Market must be a market from the list, and it must be active.");
            if (market != campaign.MarketCode && await _groupRepository.IsCampaignInAnyGroupAsync(businessId, campaignId))
                errors.Add("The market cannot change while this campaign is in an evaluation group. Remove it from the group first.");

            if (input.WeeklyTarget is < 0 or > MaxWeeklyTarget)
                errors.Add($"Weekly target must be between 0 and {MaxWeeklyTarget}.");

            if (input.Channel == OutreachChannel.Email)
            {
                if (market == null)
                    errors.Add("An email campaign needs a market.");

                if (input.SenderAccountId == null)
                    errors.Add("An email campaign needs a sender account.");
                else if (await _senderRepository.GetByIdAsync(input.SenderAccountId.Value, businessId) == null)
                    errors.Add("The selected sender account does not belong to this business.");

                if (input.OutreachProfileId == null)
                    errors.Add("An email campaign needs an outreach profile.");
                else if (await _profileRepository.GetByIdAsync(input.OutreachProfileId.Value, businessId) == null)
                    errors.Add("The selected outreach profile does not belong to this business.");
            }

            if (errors.Count > 0)
                return ServiceResult.Fail(string.Join(" ", errors));

            var senderId = input.Channel == OutreachChannel.Email ? input.SenderAccountId : campaign.SenderAccountId;
            var profileId = input.Channel == OutreachChannel.Email ? input.OutreachProfileId : campaign.OutreachProfileId;

            await _campaignRepository.UpdateOutreachSettingsAsync(campaignId, businessId, (byte)input.Channel, senderId, profileId,
                market, string.IsNullOrWhiteSpace(region) ? null : region.Trim());

            if (input.WeeklyTarget.HasValue && input.WeeklyTarget.Value != campaign.WeeklyCallTarget)
                await _campaignRepository.SetWeeklyTargetAsync(campaignId, businessId, input.WeeklyTarget.Value);

            var senderOrProfileChanged = senderId != campaign.SenderAccountId || profileId != campaign.OutreachProfileId;
            var revoked = 0;
            if (senderOrProfileChanged || input.Channel != campaign.OutreachChannel || market != campaign.MarketCode)
            {
                revoked = await _messageRepository.RevokeApprovalsForCampaignAsync(businessId, campaignId, "Campaign email settings changed");
                await _messageRepository.ReassignDraftsForCampaignAsync(businessId, campaignId, senderId, profileId);
            }

            await AuditAsync(businessId, campaignId, "EmailSettingsChanged", userId,
                $"Channel {campaign.OutreachChannel} -> {input.Channel}; sender {campaign.SenderAccountId} -> {senderId}; " +
                $"profile {campaign.OutreachProfileId} -> {profileId}; market {campaign.MarketCode ?? "none"} -> {market ?? "none"}; {revoked} approval(s) revoked.");
            return ServiceResult.Ok(campaignId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Activates an email campaign (R5.14 to R5.16): sender Active, profile complete (R4.8) and,
    /// unless the campaign is in dry run, an Approved Compliance_Policy for the market.
    /// </summary>
    public async Task<ServiceResult<CampaignActivationResult>> ActivateAsync(int businessId, int campaignId, string userId)
    {
        try
        {
            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId);
            if (campaign == null)
                return ServiceResult<CampaignActivationResult>.Fail("Campaign not found.");

            var errors = await FindActivationProblemsAsync(businessId, campaign);
            if (errors.Count > 0)
                return ServiceResult<CampaignActivationResult>.Fail(string.Join(" ", errors));

            await _campaignRepository.SetActivationAsync(campaignId, businessId, userId);
            await AuditAsync(businessId, campaignId, "EmailActivated", userId, campaign.IsDryRun ? "Activated in dry run." : "Activated.");

            var registrationNumber = await _profileService.GetRegistrationNumberAsync(businessId);
            return ServiceResult<CampaignActivationResult>.Ok(new CampaignActivationResult(registrationNumber == null));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<string>> FindActivationProblemsAsync(int businessId, ProspectCampaign campaign)
    {
        var errors = new List<string>();

        if (campaign.OutreachChannel != OutreachChannel.Email)
            errors.Add("Set the campaign channel to Email first.");

        if (campaign.StartDate.HasValue && campaign.EndDate.HasValue && campaign.EndDate < campaign.StartDate)
            errors.Add("The campaign end date is before its start date.");

        if (campaign.SenderAccountId == null)
            errors.Add("Select a sender account.");
        else
        {
            var sender = await _senderRepository.GetByIdAsync(campaign.SenderAccountId.Value, businessId);
            if (sender == null)
                errors.Add("The sender account does not belong to this business.");
            else if (sender.Status != SenderAccountStatus.Active)
                errors.Add("The sender account must be approved and active.");
        }

        if (campaign.OutreachProfileId == null)
            errors.Add("Select an outreach profile.");
        else
        {
            var profile = await _profileRepository.GetByIdAsync(campaign.OutreachProfileId.Value, businessId);
            if (profile == null)
                errors.Add("The outreach profile does not belong to this business.");
            else
            {
                var missing = OutreachProfileService.FindMissingForActivation(profile);
                if (missing.Count > 0)
                    errors.Add("The outreach profile is missing: " + string.Join(", ", missing) + ".");
            }
        }

        if (!campaign.IsDryRun && await _policyService.GetApprovedAsync(businessId, campaign.MarketCode) == null)
            errors.Add($"The compliance policy for market {campaign.MarketCode ?? "(none)"} is not approved.");

        return errors;
    }

    /// <summary>Auto_Approve is phase A3 (task 21.1); until then it stays off.</summary>
    public Task<ServiceResult> SetAutoApproveAsync(int businessId, int campaignId, bool isOn, string userId) =>
        Task.FromResult(isOn
            ? ServiceResult.Fail("Auto-approve is not available yet. Approve messages in the review queue.")
            : ServiceResult.Ok(campaignId));

    // ------------------------------------------------------------------ limits

    /// <summary>The stored limits, or the defaults of R14.10 and R5.4 when none are stored.</summary>
    public async Task<CampaignLimit> GetLimitsAsync(int businessId, int campaignId)
    {
        try
        {
            return await _limitRepository.GetAsync(businessId, campaignId) ?? new CampaignLimit
            {
                BusinessId = businessId,
                ProspectCampaignId = campaignId,
                EmailDailyLimit = DefaultEmailDailyLimit,
                FollowUpDelayBusinessDays = DefaultFollowUpDelayBusinessDays
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Saves Campaign_Limits within the platform ceilings (R5.5, R14.11) and audits old and new values.</summary>
    public async Task<ServiceResult> SaveLimitsAsync(int businessId, int campaignId, int emailDailyLimit, int followUpDelayBusinessDays, string userId)
    {
        try
        {
            if (await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId) == null)
                return ServiceResult.Fail("Campaign not found.");

            var errors = new List<string>();
            if (emailDailyLimit < 1 || emailDailyLimit > _options.MaxDailyCap)
                errors.Add($"The daily email limit must be between 1 and {_options.MaxDailyCap}.");
            if (followUpDelayBusinessDays < 1 || followUpDelayBusinessDays > _options.MaxFollowUpDelayBusinessDays)
                errors.Add($"The follow-up delay must be between 1 and {_options.MaxFollowUpDelayBusinessDays} business days.");
            if (errors.Count > 0)
                return ServiceResult.Fail(string.Join(" ", errors));

            var before = await GetLimitsAsync(businessId, campaignId);
            await _limitRepository.UpsertAsync(new CampaignLimit
            {
                BusinessId = businessId,
                ProspectCampaignId = campaignId,
                EmailDailyLimit = emailDailyLimit,
                FollowUpDelayBusinessDays = followUpDelayBusinessDays,
                UpdatedByUserId = userId
            });

            await AuditAsync(businessId, campaignId, "LimitsChanged", userId,
                $"EmailDailyLimit {before.EmailDailyLimit} -> {emailDailyLimit}; FollowUpDelay {before.FollowUpDelayBusinessDays} -> {followUpDelayBusinessDays}.");
            return ServiceResult.Ok(campaignId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ test mailboxes

    public Task<List<CampaignTestMailbox>> GetTestMailboxesAsync(int businessId, int campaignId) =>
        _testMailboxRepository.GetForCampaignAsync(businessId, campaignId);

    /// <summary>
    /// Replaces the dry-run test mailboxes: 1 to 5 valid, distinct addresses, none equal to a
    /// prospect address of the business (R23.4, R23.5). On error nothing changes.
    /// </summary>
    public async Task<ServiceResult> SaveTestMailboxesAsync(int businessId, int campaignId, IReadOnlyCollection<string?> addresses, string userId)
    {
        try
        {
            if (await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId) == null)
                return ServiceResult.Fail("Campaign not found.");

            var cleaned = addresses.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!.Trim()).ToList();
            if (cleaned.Count < 1 || cleaned.Count > MaxTestMailboxes)
                return ServiceResult.Fail($"Enter between 1 and {MaxTestMailboxes} test mailboxes.");

            var errors = new List<string>();
            var normalized = new List<string>();
            foreach (var address in cleaned)
            {
                if (!EmailAddressHelper.IsValidFormat(address))
                {
                    errors.Add($"{address} is not a valid email address.");
                    continue;
                }

                var value = EmailAddressHelper.Normalize(address)!;
                if (normalized.Contains(value))
                {
                    errors.Add($"{address} is listed twice.");
                    continue;
                }

                if ((await _prospectRepository.FindByNormalizedEmailAsync(businessId, value)).Count > 0)
                {
                    errors.Add($"{address} is a prospect address and cannot be a test mailbox.");
                    continue;
                }

                normalized.Add(value);
            }

            if (errors.Count > 0)
                return ServiceResult.Fail(string.Join(" ", errors));

            await _testMailboxRepository.ReplaceForCampaignAsync(businessId, campaignId, normalized, userId);
            await AuditAsync(businessId, campaignId, "TestMailboxesChanged", userId, $"{normalized.Count} test mailbox(es) saved.");
            return ServiceResult.Ok(campaignId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ dry run

    /// <summary>Switches dry run on. Real messages are held by the dispatcher while it is on.</summary>
    public async Task<ServiceResult> EnableDryRunAsync(int businessId, int campaignId, string userId)
    {
        try
        {
            if (!await _campaignRepository.SetDryRunAsync(campaignId, businessId, true))
                return ServiceResult.Fail("The campaign is already in dry run or does not exist.");

            await AuditAsync(businessId, campaignId, "DryRunOn", userId, "Dry run switched on.");
            return ServiceResult.Ok(campaignId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>What switching dry run off would do, for the confirmation dialog (R23.9, R23.11).</summary>
    public async Task<ServiceResult<DryRunSwitchPreview>> PreviewDryRunOffAsync(int businessId, int campaignId)
    {
        try
        {
            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId);
            if (campaign == null)
                return ServiceResult<DryRunSwitchPreview>.Fail("Campaign not found.");

            var incomplete = await GetIncompleteChecklistItemsAsync(businessId, campaignId);
            var plan = await PlanCarryOverAsync(businessId, campaign);
            return ServiceResult<DryRunSwitchPreview>.Ok(new DryRunSwitchPreview(
                campaign.IsDryRun && incomplete.Count == 0, incomplete, plan.Count(p => p.RealMessageId == null),
                plan.Count(p => p.CarriesApproval)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Switches dry run off (R23.9 to R23.11): rejected while the Go_Live_Checklist is incomplete.
    /// For each unsent dry-run message a real message is created (or the existing real Draft reused)
    /// and its manual approval carried over when Content_Hash, recipient, sender and campaign are
    /// unchanged. The unsent dry-run messages are cancelled; dry-run history stays flagged.
    /// </summary>
    public async Task<ServiceResult<DryRunSwitchResult>> DisableDryRunAsync(int businessId, int campaignId, string userId)
    {
        try
        {
            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId);
            if (campaign == null)
                return ServiceResult<DryRunSwitchResult>.Fail("Campaign not found.");
            if (!campaign.IsDryRun)
                return ServiceResult<DryRunSwitchResult>.Fail("The campaign is not in dry run.");

            var incomplete = await GetIncompleteChecklistItemsAsync(businessId, campaignId);
            if (incomplete.Count > 0)
                return ServiceResult<DryRunSwitchResult>.Fail("Complete the go-live checklist first: " + string.Join("; ", incomplete) + ".");

            var plan = await PlanCarryOverAsync(businessId, campaign);
            var created = 0;
            var carried = 0;

            foreach (var item in plan)
            {
                var realId = item.RealMessageId;
                if (realId == null)
                {
                    try
                    {
                        realId = await _messageRepository.InsertAsync(new OutreachMessage
                        {
                            BusinessId = businessId,
                            ProspectCampaignId = campaignId,
                            ProspectId = item.DryRun.ProspectId,
                            MessageSequence = item.DryRun.MessageSequence,
                            SenderAccountId = campaign.SenderAccountId,
                            OutreachProfileId = campaign.OutreachProfileId,
                            IsDryRun = false,
                            RecipientAddress = item.CurrentRecipient ?? item.DryRun.RecipientAddress,
                            Subject = item.DryRun.Subject,
                            Body = item.DryRun.Body,
                            IsManuallyEdited = item.DryRun.IsManuallyEdited,
                            OptOutToken = OptOutTokenGenerator.NewToken(),
                            FollowUpReviewState = item.DryRun.FollowUpReviewState,
                            FollowUpDueDate = item.DryRun.FollowUpDueDate
                        });
                        created++;
                    }
                    catch (DuplicateDispatchKeyException ex)
                    {
                        continue;
                    }
                }

                if (item.CarriesApproval &&
                    await _messageRepository.ApproveAsync(realId.Value, businessId, item.DryRun.ApprovedContentHash!,
                        item.DryRun.ApprovedByUserId, ApprovalKind.Manual, item.DryRun.ApprovedPolicyVersion, null))
                    carried++;
            }

            // Every unsent dry-run message stops here, including those whose real message already left Draft.
            var cancelledDryRun = 0;
            var unsentDryRuns = await _messageRepository.GetForCampaignAsync(businessId, campaignId, MessageStateGuard.UnsentStatuses, isDryRun: true);
            foreach (var dryRun in unsentDryRuns)
                if (await _messageRepository.CancelAsync(dryRun.Id, businessId, "Dry run ended"))
                    cancelledDryRun++;

            await _campaignRepository.SetDryRunAsync(campaignId, businessId, false);
            await AuditAsync(businessId, campaignId, "DryRunOff", userId,
                $"Dry run switched off: {created} real message(s) created, {carried} approval(s) carried over, {cancelledDryRun} dry-run message(s) cancelled.");

            return ServiceResult<DryRunSwitchResult>.Ok(new DryRunSwitchResult(created, carried, cancelledDryRun));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private async Task<List<string>> GetIncompleteChecklistItemsAsync(int businessId, int campaignId)
    {
        var checklist = await _readinessService.GetChecklistAsync(businessId, campaignId);
        return checklist == null
            ? new List<string> { "Campaign not found" }
            : checklist.Items.Where(i => !i.IsComplete).Select(i => $"{i.Number}. {i.Name}").ToList();
    }

    private sealed record CarryOverItem(OutreachMessage DryRun, int? RealMessageId, string? CurrentRecipient, bool CarriesApproval);

    /// <summary>Pairs each unsent dry-run message with its real counterpart and decides the carry-over.</summary>
    private async Task<List<CarryOverItem>> PlanCarryOverAsync(int businessId, ProspectCampaign campaign)
    {
        var dryRuns = await _messageRepository.GetForCampaignAsync(businessId, campaign.Id, MessageStateGuard.UnsentStatuses, isDryRun: true);
        var plan = new List<CarryOverItem>();

        foreach (var dryRun in dryRuns)
        {
            var prospect = await _prospectRepository.GetByIdUnfilteredAsync(dryRun.ProspectId, businessId);
            var currentRecipient = prospect?.NormalizedEmail;
            var existingReal = await _messageRepository.GetRealByDispatchKeyAsync(businessId, campaign.Id, dryRun.ProspectId, dryRun.MessageSequence);

            // A real message that already left Draft is kept as it is; nothing is created or carried.
            if (existingReal != null && existingReal.Status != OutreachMessageStatus.Draft)
                continue;

            var currentHash = OutreachTextRules.ComputeContentHash(dryRun.Subject, dryRun.Body);
            var realHashMatches = existingReal == null
                || OutreachTextRules.ComputeContentHash(existingReal.Subject, existingReal.Body) == currentHash;

            var carries = dryRun.Status is OutreachMessageStatus.Approved or OutreachMessageStatus.Queued
                          && dryRun.ApprovalKind == ApprovalKind.Manual
                          && dryRun.ApprovedContentHash == currentHash
                          && realHashMatches
                          && currentRecipient != null && currentRecipient == dryRun.RecipientAddress
                          && dryRun.SenderAccountId == campaign.SenderAccountId
                          && dryRun.ProspectCampaignId == campaign.Id
                          && dryRun.MessageSequence == 1;

            plan.Add(new CarryOverItem(dryRun, existingReal?.Id, currentRecipient, carries));
        }

        return plan;
    }

    // ------------------------------------------------------------------ kill switch

    /// <summary>
    /// Pauses outreach for a campaign (R25): sets IsOutreachPaused and cancels the campaign's Draft,
    /// Approved and Queued messages. A null user means the system (for example the stop trigger).
    /// Messages already in Sending finish; mail already submitted is not recalled.
    /// </summary>
    public async Task<ServiceResult<int>> PauseCampaignAsync(int businessId, int campaignId, string? reason, string? userId)
    {
        try
        {
            var trimmed = reason?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
                return ServiceResult<int>.Fail($"A reason of 1 to {MaxReasonLength} characters is required.");

            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId);
            if (campaign == null)
                return ServiceResult<int>.Fail("Campaign not found.");

            // Flag, cancellations and audit in one transaction; any failure leaves the previous state (R25.3, R25.5).
            var cancelled = await _transaction.RunAsync(async () =>
            {
                await _campaignRepository.SetOutreachPausedAsync(campaignId, businessId, true);
                var count = await _messageRepository.CancelUnsentForCampaignAsync(businessId, campaignId, "Campaign paused: " + trimmed);
                await AuditAsync(businessId, campaignId, "CampaignPaused", userId ?? "system",
                    $"Paused by {(userId == null ? "the system" : "an operator")}: {trimmed}. {count} unsent message(s) cancelled.");
                return count;
            });
            return ServiceResult<int>.Ok(cancelled);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> ResumeCampaignAsync(int businessId, int campaignId, string? reason, string userId)
    {
        try
        {
            var trimmed = reason?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
                return ServiceResult.Fail($"A reason of 1 to {MaxReasonLength} characters is required.");

            if (!await _campaignRepository.SetOutreachPausedAsync(campaignId, businessId, false))
                return ServiceResult.Fail("The campaign is not paused.");

            await AuditAsync(businessId, campaignId, "CampaignResumed", userId, "Resumed: " + trimmed);
            return ServiceResult.Ok(campaignId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private Task<int> AuditAsync(int businessId, int campaignId, string action, string userId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            EntityId = campaignId,
            ActionType = action,
            ActedByUserId = userId,
            Detail = detail
        });
}
