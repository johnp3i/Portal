using Microsoft.AspNetCore.Mvc;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services;
using Portal.Infrastructure.Services.Outreach;
using Portal.Web.Models.Outreach;

namespace Portal.Web.ViewComponents;

/// <summary>
/// The Email outreach section of the prospect page (task 11.2, mockup tab 4): eligibility
/// conditions, address verification, the editable draft, the exact preview from the composer,
/// approve and revoke, and the delivery status. Renders nothing for call campaigns or for
/// businesses without the outreach entitlement, so the prospect page is unchanged for them.
/// </summary>
public class ProspectEmailOutreachViewComponent : ViewComponent
{
    private readonly IOutreachGateService _gate;
    private readonly ICurrentTenantService _tenantService;
    private readonly CampaignOutreachService _campaignService;
    private readonly OutreachMessageService _messageService;
    private readonly EligibilityService _eligibilityService;
    private readonly ApprovalCheckService _approvalCheckService;
    private readonly SenderAccountService _senderService;
    private readonly OutreachProfileService _profileService;
    private readonly OutreachOptions _options;
    private readonly Portal.Web.Services.Outreach.OutreachDispatchService _dispatchService;
    private readonly OutcomeService _outcomeService;
    private readonly UserNameResolver _userNameResolver;
    private readonly OutreachReportService _reportService;
    private readonly ILogger<ProspectEmailOutreachViewComponent> _logger;

    public ProspectEmailOutreachViewComponent(
        IOutreachGateService gate,
        ICurrentTenantService tenantService,
        CampaignOutreachService campaignService,
        OutreachMessageService messageService,
        EligibilityService eligibilityService,
        ApprovalCheckService approvalCheckService,
        SenderAccountService senderService,
        OutreachProfileService profileService,
        OutreachOptions options,
        Portal.Web.Services.Outreach.OutreachDispatchService dispatchService,
        OutcomeService outcomeService,
        UserNameResolver userNameResolver,
        OutreachReportService reportService,
        ILogger<ProspectEmailOutreachViewComponent> logger)
    {
        _reportService = reportService;
        _dispatchService = dispatchService;
        _outcomeService = outcomeService;
        _userNameResolver = userNameResolver;
        _gate = gate;
        _tenantService = tenantService;
        _campaignService = campaignService;
        _messageService = messageService;
        _eligibilityService = eligibilityService;
        _approvalCheckService = approvalCheckService;
        _senderService = senderService;
        _profileService = profileService;
        _options = options;
        _logger = logger;
    }

    public async Task<IViewComponentResult> InvokeAsync(int prospectId, int campaignId)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;
            if (!await _gate.IsEntitledAsync(businessId))
                return Content(string.Empty);

            var campaign = await _campaignService.GetCampaignAsync(businessId, campaignId);
            if (campaign is not { OutreachChannel: OutreachChannel.Email })
                return Content(string.Empty);

            var messages = (await _messageService.GetForProspectAsync(businessId, prospectId))
                .Where(m => m.ProspectCampaignId == campaignId && m.IsDryRun == campaign.IsDryRun)
                .ToList();
            var initial = messages.Where(m => m.MessageSequence == 1).OrderByDescending(m => m.Id).FirstOrDefault();
            var followUp = messages.Where(m => m.MessageSequence == 2).OrderByDescending(m => m.Id).FirstOrDefault();

            var hasValidApproval = initial?.Status is OutreachMessageStatus.Approved or OutreachMessageStatus.Queued
                or OutreachMessageStatus.Sending or OutreachMessageStatus.Accepted;
            var eligibilityInput = await _eligibilityService.LoadInputAsync(businessId, prospectId) ?? new EligibilityInput();
            var eligibility = EligibilityService.Evaluate(eligibilityInput with { HasValidApproval = hasValidApproval }, _options);

            var model = new ProspectEmailOutreachViewModel
            {
                ProspectId = prospectId,
                Campaign = campaign,
                Eligibility = eligibility,
                EligibilityRecord = eligibilityInput.Eligibility,
                Email = eligibilityInput.Email,
                ResearchSourceUrl = eligibilityInput.ResearchSourceUrl,
                EligibleLegalStatuses = _options.GetEligibleLegalStatuses(),
                Initial = initial,
                FollowUp = followUp,
                TestMailboxes = campaign.IsDryRun
                    ? (await _campaignService.GetTestMailboxesAsync(businessId, campaignId)).Select(m => m.EmailAddress).ToList()
                    : new List<string>()
            };

            await LoadOutcomesAsync(model, businessId, prospectId, campaignId);
            if (model.HasSentEmail)
                await LoadAttributionAsync(model, businessId, prospectId);

            if (initial != null)
            {
                if (initial.Status == OutreachMessageStatus.Draft)
                    model.ApprovalCheck = await _approvalCheckService.CheckAsync(businessId, initial);
                model.Waiting = await DescribeWaitingAsync(businessId, initial);
                (model.Preview, model.PreviewMissing, model.FromLine) = await BuildPreviewAsync(businessId, initial, eligibilityInput);
            }

            return View(model);
        }
        catch (Exception ex)
        {
            // The prospect page must still load if this section fails.
            _logger.LogError(ex, "Email outreach section failed for prospect {ProspectId}", prospectId);
            return Content(string.Empty);
        }
    }

    /// <summary>The outcome list and the form's choices; a failure here never hides the rest of the section.</summary>
    private async Task LoadOutcomesAsync(ProspectEmailOutreachViewModel model, int businessId, int prospectId, int campaignId)
    {
        try
        {
            model.Outcomes = await _outcomeService.GetForProspectAsync(businessId, prospectId);
            model.HardBounceReasons = await _outcomeService.GetHardBounceReasonsAsync();
            model.HasSentEmail = await _outcomeService.FindSentEmailAsync(businessId, prospectId, campaignId) != null;
            model.OutcomeUserNames = await _userNameResolver.ResolveNamesAsync(model.Outcomes.Select(outcome => outcome.RecordedByUserId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not load the outcomes of prospect {ProspectId}", prospectId);
        }
    }

    /// <summary>The Results card (task 23.3, mockup tab 16 B); a failure here only hides that card.</summary>
    private async Task LoadAttributionAsync(ProspectEmailOutreachViewModel model, int businessId, int prospectId)
    {
        try
        {
            model.Attribution = await _reportService.GetAttributionAsync(businessId, prospectId);
            if (model.Attribution != null)
            {
                var names = await _userNameResolver.ResolveNamesAsync(new[] { model.Attribution.RecordedByUserId });
                model.AttributionSavedBy = names.TryGetValue(model.Attribution.RecordedByUserId, out var name) ? name : "Unknown user";
            }
            model.IsAttributionLoaded = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not load the attribution of prospect {ProspectId}", prospectId);
        }
    }

    /// <summary>The waiting line; a failure here never hides the rest of the section.</summary>
    private async Task<OutreachWaitingStatus?> DescribeWaitingAsync(int businessId, OutreachMessage message)
    {
        try
        {
            return await _dispatchService.DescribeWaitingAsync(businessId, message, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not describe why message {MessageId} is waiting", message.Id);
            return null;
        }
    }

    /// <summary>The composer output, exactly what is sent; or the missing elements when it cannot be built.</summary>
    private async Task<(ComposedOutreachMessage? Preview, IReadOnlyList<string> Missing, string? FromLine)> BuildPreviewAsync(
        int businessId, OutreachMessage message, EligibilityInput eligibilityInput)
    {
        var sender = message.SenderAccountId.HasValue ? await _senderService.GetAsync(businessId, message.SenderAccountId.Value) : null;
        var profile = message.OutreachProfileId.HasValue ? await _profileService.GetAsync(businessId, message.OutreachProfileId.Value) : null;
        if (sender == null || profile == null)
            return (null, new[] { sender == null ? "Sender account" : "Outreach profile" }, null);

        var prospect = new Portal.Infrastructure.Entities.Sales.Prospect
        {
            Id = message.ProspectId,
            Name = string.Empty,
            Email = eligibilityInput.Email,
            ResearchSourceUrl = eligibilityInput.ResearchSourceUrl
        };
        var input = OutreachComposeInputFactory.Build(message, sender, profile, prospect,
            await _profileService.GetRegistrationNumberAsync(businessId), profile.OptOutBaseUrl ?? _options.OptOutBaseUrl);

        var missing = OutreachMessageComposer.FindMissingElements(input);
        var fromLine = $"{sender.DisplayName} <{sender.FromAddress}>";
        return missing.Count > 0 ? (null, missing, fromLine) : (OutreachMessageComposer.Compose(input), missing, fromLine);
    }
}
