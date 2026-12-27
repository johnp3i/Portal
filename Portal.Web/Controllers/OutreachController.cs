using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Services;
using Portal.Infrastructure.Services.Outreach;
using Portal.Web.Models.Outreach;
using Portal.Web.Security;

namespace Portal.Web.Controllers;

/// <summary>
/// Cold email outreach operator pages (task 11). Gated by the Sales module and the outreach
/// Plan_Gate plus Business_Grant (R1.4 to R1.7). Controllers handle HTTP only; every rule lives in
/// the outreach services. Passwords are write-only: no action returns one (R3.3).
/// </summary>
[Authorize]
[ModuleAccess(PortalModules.Sales)]
[OutreachAccess]
public class OutreachController : Controller
{
    private readonly SenderAccountService _senderService;
    private readonly OutreachProfileService _profileService;
    private readonly CampaignOutreachService _campaignService;
    private readonly CompliancePolicyService _policyService;
    private readonly ReadinessService _readinessService;
    private readonly OutreachMessageService _messageService;
    private readonly EligibilityService _eligibilityService;
    private readonly ColdOutreachAssistantService _assistantService;
    private readonly ICurrentTenantService _tenantService;
    private readonly OutreachOptions _options;
    private readonly UserNameResolver _userNameResolver;
    private readonly Portal.Web.Services.Outreach.EmailLogService _emailLogService;
    private readonly SuppressionListService _suppressionListService;
    private readonly SuppressionService _suppressionService;
    private readonly OutcomeService _outcomeService;
    private readonly DeliveryProblemService _deliveryProblemService;
    private readonly ReviewQueueService _reviewQueueService;
    private readonly ColdOutreachLimitsService _limitsService;
    private readonly OutreachNavigationService _navigationService;
    private readonly FollowUpReviewService _followUpReviewService;
    private readonly OutreachReportService _reportService;
    private readonly OutreachMarketService _marketService;
    private readonly SubjectAccessService _subjectAccessService;
    private readonly OutreachRetentionService _retentionService;
    private readonly ReplyMailboxService _replyMailboxService;
    private readonly OutcomeReviewService _outcomeReviewService;
    private readonly AutoApprovalService _autoApprovalService;
    private readonly DeliveryFailureRuleService _failureRuleService;
    private readonly Portal.Infrastructure.Services.Sales.ITeamMemberService _teamMemberService;
    private readonly ILogger<OutreachController> _logger;

    public OutreachController(
        SenderAccountService senderService,
        OutreachProfileService profileService,
        CampaignOutreachService campaignService,
        CompliancePolicyService policyService,
        ReadinessService readinessService,
        OutreachMessageService messageService,
        EligibilityService eligibilityService,
        ColdOutreachAssistantService assistantService,
        ICurrentTenantService tenantService,
        OutreachOptions options,
        UserNameResolver userNameResolver,
        Portal.Web.Services.Outreach.EmailLogService emailLogService,
        SuppressionListService suppressionListService,
        SuppressionService suppressionService,
        OutcomeService outcomeService,
        DeliveryProblemService deliveryProblemService,
        ReviewQueueService reviewQueueService,
        ColdOutreachLimitsService limitsService,
        OutreachNavigationService navigationService,
        FollowUpReviewService followUpReviewService,
        OutreachReportService reportService,
        OutreachMarketService marketService,
        SubjectAccessService subjectAccessService,
        OutreachRetentionService retentionService,
        ReplyMailboxService replyMailboxService,
        OutcomeReviewService outcomeReviewService,
        AutoApprovalService autoApprovalService,
        DeliveryFailureRuleService failureRuleService,
        Portal.Infrastructure.Services.Sales.ITeamMemberService teamMemberService,
        ILogger<OutreachController> logger)
    {
        _failureRuleService = failureRuleService;
        _autoApprovalService = autoApprovalService;
        _outcomeReviewService = outcomeReviewService;
        _teamMemberService = teamMemberService;
        _replyMailboxService = replyMailboxService;
        _subjectAccessService = subjectAccessService;
        _retentionService = retentionService;
        _marketService = marketService;
        _reportService = reportService;
        _followUpReviewService = followUpReviewService;
        _navigationService = navigationService;
        _limitsService = limitsService;
        _reviewQueueService = reviewQueueService;
        _outcomeService = outcomeService;
        _deliveryProblemService = deliveryProblemService;
        _emailLogService = emailLogService;
        _suppressionListService = suppressionListService;
        _suppressionService = suppressionService;
        _userNameResolver = userNameResolver;
        _assistantService = assistantService;
        _messageService = messageService;
        _eligibilityService = eligibilityService;
        _senderService = senderService;
        _profileService = profileService;
        _campaignService = campaignService;
        _policyService = policyService;
        _readinessService = readinessService;
        _tenantService = tenantService;
        _options = options;
        _logger = logger;
    }

    private int BusinessId => _tenantService.CurrentBusinessId;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    private bool IsSuperAdmin => User.IsInRole("SuperAdmin");

    // ================================================================== senders and profiles (mockup tab 1)

    [HttpGet]
    public async Task<IActionResult> Senders()
    {
        var senders = await _senderService.GetAllAsync(BusinessId);
        var profiles = await _profileService.GetAllAsync(BusinessId);

        var profileRows = new List<OutreachProfileRow>();
        foreach (var profile in profiles)
        {
            var (senderCount, campaignCount) = await _profileService.GetUsageAsync(BusinessId, profile.Id);
            profileRows.Add(new OutreachProfileRow(profile, senderCount, campaignCount, OutreachProfileService.FindMissingForActivation(profile)));
        }

        return View(new OutreachSendersViewModel
        {
            Senders = senders.Select(sender => new SenderAccountRow(sender)).ToList(),
            Profiles = profileRows,
            RegistrationNumber = await _profileService.GetRegistrationNumberAsync(BusinessId),
            IsSuperAdmin = IsSuperAdmin,
            MaxDailyCap = _options.MaxDailyCap
        });
    }

    /// <summary>One sender account for the edit form. The password is never returned (R3.3).</summary>
    [HttpGet]
    public async Task<IActionResult> AxGetSenderAccount(int id)
    {
        try
        {
            var sender = await _senderService.GetAsync(BusinessId, id);
            if (sender == null)
                return Json(new { success = false, message = "Sender account not found." });

            return Json(new
            {
                success = true,
                data = new
                {
                    sender.Id,
                    sender.DisplayName,
                    sender.FromAddress,
                    sender.ReplyToAddress,
                    sender.Host,
                    sender.Port,
                    SecurityMode = (byte)sender.SecurityMode,
                    sender.Username,
                    HasPassword = !string.IsNullOrEmpty(sender.PasswordCipher),
                    sender.TimeZoneId,
                    sender.SendDaysMask,
                    WindowStart = sender.SendWindowStartLocal.ToString("HH:mm", CultureInfo.InvariantCulture),
                    WindowEnd = sender.SendWindowEndLocal.ToString("HH:mm", CultureInfo.InvariantCulture),
                    sender.DailyCap,
                    sender.Signature
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load sender account {SenderAccountId}", id);
            return Json(new { success = false, message = "The sender account could not be loaded." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveSenderAccount([FromBody] SaveSenderAccountRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Nothing to save." });

            if (!TryParseTime(request.WindowStart, out var start) || !TryParseTime(request.WindowEnd, out var end))
                return Json(new { success = false, message = "Enter the send window as HH:mm, for example 09:00." });

            var input = new SenderAccountInput
            {
                Host = request.Host,
                Port = request.Port,
                SecurityMode = (SmtpSecurityMode)request.SecurityMode,
                Username = request.Username,
                Password = request.Password,
                FromAddress = request.FromAddress,
                DisplayName = request.DisplayName,
                ReplyToAddress = request.ReplyToAddress,
                DailyCap = request.DailyCap,
                SendDaysMask = request.SendDaysMask,
                SendWindowStartLocal = start,
                SendWindowEndLocal = end,
                TimeZoneId = request.TimeZoneId,
                Signature = request.Signature
            };

            var result = request.Id.HasValue
                ? await _senderService.UpdateAsync(BusinessId, request.Id.Value, input, UserId)
                : await _senderService.CreateAsync(BusinessId, input, UserId);

            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? (request.Id.HasValue ? "Sender account saved." : "Sender account created. It needs Super Admin approval before it can send.")
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save sender account {SenderAccountId}", request?.Id);
            return Json(new { success = false, message = "The sender account could not be saved. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostTestSenderAccount([FromBody] SenderAccountActionRequest request)
    {
        try
        {
            var result = await _senderService.TestConnectionAsync(BusinessId, request.Id);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? "Connected, the certificate is valid and the login was accepted. Nothing was sent."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Connection test of sender account {SenderAccountId} failed unexpectedly", request?.Id);
            return Json(new { success = false, message = "The connection test could not be run. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostApproveSenderAccount([FromBody] SenderAccountActionRequest request)
    {
        try
        {
            var result = await _senderService.ApproveAsync(BusinessId, request.Id, UserId, IsSuperAdmin);
            return Json(new { success = result.Success, message = result.Success ? "Sender account approved." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to approve sender account {SenderAccountId}", request?.Id);
            return Json(new { success = false, message = "The sender account could not be approved. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostPauseSenderAccount([FromBody] SenderAccountActionRequest request)
    {
        try
        {
            var result = await _senderService.PauseAsync(BusinessId, request.Id, request.Reason, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Sender account paused. Its unsent emails were cancelled." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to pause sender account {SenderAccountId}", request?.Id);
            return Json(new { success = false, message = "The sender account could not be paused. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostResumeSenderAccount([FromBody] SenderAccountActionRequest request)
    {
        try
        {
            var result = await _senderService.ResumeAsync(BusinessId, request.Id, request.Reason, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Sender account resumed." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resume sender account {SenderAccountId}", request?.Id);
            return Json(new { success = false, message = "The sender account could not be resumed. Please try again." });
        }
    }

    // ------------------------------------------------------------------ failure rules admin (R33.10, Super Admin)

    [HttpGet]
    public async Task<IActionResult> FailureRules()
    {
        if (!IsSuperAdmin)
            return RedirectToAction(nameof(DeliveryProblems));

        try
        {
            return View(await _failureRuleService.GetAllAsync());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the failure rules page");
            TempData["Error"] = "The failure rules could not be loaded. Please try again.";
            return RedirectToAction(nameof(DeliveryProblems));
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveFailureRule([FromBody] SaveFailureRuleRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Nothing to save." });

            var result = await _failureRuleService.SaveAsync(new DeliveryFailureRuleInput
            {
                Id = request.Id,
                ReasonName = request.ReasonName,
                EnhancedStatusCode = request.EnhancedStatusCode,
                SmtpReplyCode = request.SmtpReplyCode,
                ResponseTextPattern = request.ResponseTextPattern,
                FailureClass = (DeliveryFailureClass)request.FailureClass,
                RetryCount = request.RetryCount,
                InitialBackoffSeconds = request.InitialBackoffSeconds,
                Action = (DeliveryFailureAction)request.Action,
                IsHardBounce = request.IsHardBounce,
                Priority = request.Priority,
                IsActive = request.IsActive
            }, UserId, IsSuperAdmin);

            return Json(new { success = result.Success, message = result.Success ? "Rule saved. It applies from the next dispatcher cycle." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save failure rule {RuleId}", request?.Id);
            return Json(new { success = false, message = "The rule could not be saved. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSetFailureRuleActive([FromBody] SetFailureRuleActiveRequest request)
    {
        try
        {
            var result = await _failureRuleService.SetActiveAsync(request.Id, request.IsActive, UserId, IsSuperAdmin);
            return Json(new { success = result.Success, message = result.Success ? "Rule updated. It applies from the next dispatcher cycle." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to switch failure rule {RuleId}", request?.Id);
            return Json(new { success = false, message = "The rule could not be changed. Please try again." });
        }
    }

    // ------------------------------------------------------------------ auto-approve (R5.20 to R5.22, R11.11)

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSetAutoApprove([FromBody] SetAutoApproveRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Nothing to save." });

            var result = await _autoApprovalService.SetAutoApproveAsync(BusinessId, request.CampaignId, request.IsOn, UserId);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? (request.IsOn ? "Auto-approve is on. Clean first emails are approved at the next dispatcher cycle." : "Auto-approve is off. Automatic approvals that were not sending yet were revoked.")
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to change auto-approve of campaign {CampaignId}", request?.CampaignId);
            return Json(new { success = false, message = "The setting could not be saved. Please try again." });
        }
    }

    // ------------------------------------------------------------------ outcome review (R34.19 to R34.24, mockup tab 9)

    [HttpGet]
    public async Task<IActionResult> OutcomeReview(int page = 1)
    {
        try
        {
            return await OutcomeReviewPageAsync(page);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the outcome review page");
            TempData["Error"] = "The outcome review page could not be loaded. Please try again.";
            return RedirectToAction(nameof(Assistant));
        }
    }

    private async Task<IActionResult> OutcomeReviewPageAsync(int page)
    {
        var pending = await _outcomeReviewService.GetPendingPageAsync(BusinessId, page);
        var replies = await _outcomeReviewService.GetRepliesAsync(BusinessId);
        var reviewers = (await _outcomeReviewService.GetReviewersAsync(BusinessId)).Select(r => r.UserId).ToHashSet(StringComparer.Ordinal);
        var members = await _teamMemberService.GetActiveAsync();
        var mailboxes = await _replyMailboxService.GetAllAsync(BusinessId);
        var active = mailboxes.Where(m => m.Mode != ReplyMailboxMode.None).ToList();

        string state;
        if (active.Count == 0) state = "Not set up";
        else if (active.Any(m => m.Status == ReplyMailboxStatus.Approved)) state = "Reading";
        else if (active.Any(m => m.Status == ReplyMailboxStatus.Failing)) state = "Failing";
        else state = "Pending approval";

        var canReview = await _outcomeReviewService.CanReviewAsync(BusinessId, UserId, IsSuperAdmin);
        var isFounder = !string.IsNullOrEmpty(_options.FounderUserId) && string.Equals(_options.FounderUserId, UserId, StringComparison.Ordinal);

        return View(new OutcomeReviewViewModel
        {
            Pending = pending,
            Replies = replies,
            ReviewerOptions = members
                .Where(member => !string.IsNullOrEmpty(member.UserId))
                .Select(member => new ReviewerOption(member.UserId!, member.DisplayName, reviewers.Contains(member.UserId!)))
                .OrderBy(option => option.DisplayName)
                .ToList(),
            MailboxState = state,
            LastReadAtUtc = active.Where(m => m.LastReadAtUtc.HasValue).Select(m => m.LastReadAtUtc).Max(),
            CanReview = canReview,
            CanEditReviewers = IsSuperAdmin || isFounder,
            EscalationHours = _options.OutcomeEscalationHours,
            DigestMinutes = _options.OutcomeDigestMinutes
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostConfirmOutcome([FromBody] OutcomeReviewRequest request)
    {
        try
        {
            var result = await _outcomeReviewService.ConfirmAsync(BusinessId, request.Id, UserId, IsSuperAdmin);
            return Json(new { success = result.Success, message = result.Success ? "Outcome confirmed." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to confirm outcome {OutcomeRecordId}", request?.Id);
            return Json(new { success = false, message = "The outcome could not be confirmed. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostRejectOutcome([FromBody] OutcomeReviewRequest request)
    {
        try
        {
            var result = await _outcomeReviewService.RejectAsync(BusinessId, request.Id, request.Reason, UserId, IsSuperAdmin);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? "Outcome rejected. Its suppression was removed; emails it cancelled stay cancelled, so create and approve them again if you want them sent."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reject outcome {OutcomeRecordId}", request?.Id);
            return Json(new { success = false, message = "The outcome could not be rejected. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveOutcomeReviewers([FromBody] SaveOutcomeReviewersRequest request)
    {
        try
        {
            // Only people of this business's team who have a portal user can be designated.
            var allowed = (await _teamMemberService.GetActiveAsync())
                .Where(member => !string.IsNullOrEmpty(member.UserId))
                .Select(member => member.UserId!)
                .ToHashSet(StringComparer.Ordinal);
            var chosen = (request?.UserIds ?? new List<string>()).Where(allowed.Contains).ToList();

            var result = await _outcomeReviewService.SaveReviewersAsync(BusinessId, chosen, UserId, IsSuperAdmin);
            return Json(new { success = result.Success, message = result.Success ? "Reviewers saved." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save the outcome reviewers");
            return Json(new { success = false, message = "The reviewers could not be saved. Please try again." });
        }
    }

    // ------------------------------------------------------------------ reply mailbox (R34)

    /// <summary>The reply mailbox of a sender for the edit form. The password is never returned.</summary>
    [HttpGet]
    public async Task<IActionResult> AxGetReplyMailbox(int senderAccountId)
    {
        try
        {
            var mailbox = await _replyMailboxService.GetForSenderAsync(BusinessId, senderAccountId);
            if (mailbox == null)
                return Json(new { success = true, data = new { exists = false } });

            var isTestPassed = ReplyMailboxService.IsTestPassedAfterLastChange(mailbox);
            return Json(new
            {
                success = true,
                data = new
                {
                    exists = true,
                    mode = (byte)mailbox.Mode,
                    mailbox.ImapHost,
                    mailbox.ImapPort,
                    securityMode = mailbox.SecurityMode.HasValue ? (byte)mailbox.SecurityMode.Value : (byte)1,
                    mailbox.FolderName,
                    mailbox.ReplyAddress,
                    mailbox.Username,
                    hasPassword = !string.IsNullOrEmpty(mailbox.PasswordCipher),
                    mailbox.IsBounceAddress,
                    status = mailbox.Status.ToString(),
                    statusLabel = mailbox.Status switch
                    {
                        ReplyMailboxStatus.Approved => "Approved",
                        ReplyMailboxStatus.Failing => "Failing",
                        _ => "Pending approval"
                    },
                    mailbox.LastError,
                    lastTestResult = mailbox.LastTestResult,
                    lastTestAtUtc = mailbox.LastTestAtUtc?.ToString("dd MMM HH:mm", CultureInfo.InvariantCulture),
                    isTestPassed,
                    lastReadAtUtc = mailbox.LastReadAtUtc?.ToString("dd MMM HH:mm", CultureInfo.InvariantCulture)
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the reply mailbox of sender account {SenderAccountId}", senderAccountId);
            return Json(new { success = false, message = "The reply mailbox could not be loaded." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveReplyMailbox([FromBody] SaveReplyMailboxRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Nothing to save." });

            var result = await _replyMailboxService.SaveAsync(BusinessId, request.SenderAccountId, new ReplyMailboxInput
            {
                Mode = (ReplyMailboxMode)request.Mode,
                ImapHost = request.ImapHost,
                ImapPort = request.ImapPort,
                SecurityMode = (SmtpSecurityMode)request.SecurityMode,
                FolderName = request.FolderName,
                ReplyAddress = request.ReplyAddress,
                Username = request.Username,
                Password = request.Password,
                IsBounceAddress = request.IsBounceAddress
            }, UserId);

            return Json(new
            {
                success = result.Success,
                message = result.Success ? "Reply mailbox saved. It needs a passing test and Super Admin approval before replies are read." : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save the reply mailbox of sender account {SenderAccountId}", request?.SenderAccountId);
            return Json(new { success = false, message = "The reply mailbox could not be saved. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostTestReplyMailbox([FromBody] SenderAccountActionRequest request)
    {
        try
        {
            var result = await _replyMailboxService.TestConnectionAsync(BusinessId, request.Id);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? "Connected, the certificate is valid, the login was accepted and the folder opened read-only. Nothing was changed."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reply mailbox test of sender account {SenderAccountId} failed unexpectedly", request?.Id);
            return Json(new { success = false, message = "The connection test could not be run. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostApproveReplyMailbox([FromBody] SenderAccountActionRequest request)
    {
        try
        {
            var result = await _replyMailboxService.ApproveAsync(BusinessId, request.Id, UserId, IsSuperAdmin);
            return Json(new { success = result.Success, message = result.Success ? "Reply mailbox approved." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to approve the reply mailbox of sender account {SenderAccountId}", request?.Id);
            return Json(new { success = false, message = "The reply mailbox could not be approved. Please try again." });
        }
    }

    [HttpGet]
    public async Task<IActionResult> AxGetOutreachProfile(int id)
    {
        try
        {
            var profile = await _profileService.GetAsync(BusinessId, id);
            if (profile == null)
                return Json(new { success = false, message = "Profile not found." });

            return Json(new
            {
                success = true,
                data = new
                {
                    profile.Id,
                    profile.ProfileName,
                    profile.PlatformName,
                    profile.ProductUrl,
                    profile.LegalEntityName,
                    profile.RegistrationJurisdiction,
                    profile.RegisteredOfficeAddress,
                    profile.PrivacyNoticeUrl,
                    profile.ContactEmail,
                    profile.OptOutWording,
                    profile.OptOutBaseUrl
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load outreach profile {ProfileId}", id);
            return Json(new { success = false, message = "The profile could not be loaded." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveOutreachProfile([FromBody] SaveOutreachProfileRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Nothing to save." });

            var input = new OutreachProfileInput
            {
                ProfileName = request.ProfileName,
                PlatformName = request.PlatformName,
                ProductUrl = request.ProductUrl,
                LegalEntityName = request.LegalEntityName,
                RegistrationJurisdiction = request.RegistrationJurisdiction,
                RegisteredOfficeAddress = request.RegisteredOfficeAddress,
                PrivacyNoticeUrl = request.PrivacyNoticeUrl,
                ContactEmail = request.ContactEmail,
                OptOutWording = request.OptOutWording,
                OptOutBaseUrl = request.OptOutBaseUrl
            };

            if (!request.Id.HasValue)
            {
                var created = await _profileService.CreateAsync(BusinessId, input, UserId);
                return Json(new { success = created.Success, message = created.Success ? "Profile created." : created.Message });
            }

            var updated = await _profileService.UpdateAsync(BusinessId, request.Id.Value, input, UserId);
            if (!updated.Success)
                return Json(new { success = false, message = updated.Message });

            var revoked = updated.Data?.RevokedApprovals ?? 0;
            return Json(new
            {
                success = true,
                message = revoked == 0
                    ? "Profile saved."
                    : $"Profile saved. {revoked} approval(s) of unsent emails were cancelled because their footer changed; approve them again."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save outreach profile {ProfileId}", request?.Id);
            return Json(new { success = false, message = "The profile could not be saved. Please try again." });
        }
    }

    // ================================================================== campaign email settings (mockup tab 3)

    [HttpGet]
    public async Task<IActionResult> Campaign(int id)
    {
        var campaign = await _campaignService.GetCampaignAsync(BusinessId, id);
        if (campaign == null)
            return NotFound();

        var senders = await _senderService.GetAllAsync(BusinessId);
        var profiles = await _profileService.GetAllAsync(BusinessId);
        var limits = await _campaignService.GetLimitsAsync(BusinessId, id);
        var sender = senders.FirstOrDefault(s => s.Id == campaign.SenderAccountId);
        var policies = await _policyService.GetAllAsync(BusinessId);
        var marketPolicy = policies
            .Where(p => p.MarketCode == campaign.MarketCode)
            .OrderByDescending(p => p.Status == CompliancePolicyStatus.Approved)
            .ThenByDescending(p => p.VersionNumber)
            .FirstOrDefault();

        var checklist = await _readinessService.GetChecklistAsync(BusinessId, id);
        var goLiveUserNames = checklist == null
            ? new Dictionary<string, string>()
            : await _userNameResolver.ResolveNamesAsync(checklist.Items.Append(checklist.DkimNote).Select(item => item.CompletedByUserId));

        return View(new CampaignEmailSettingsViewModel
        {
            Campaign = campaign,
            Senders = senders.Where(s => s.Status != SenderAccountStatus.Paused || s.Id == campaign.SenderAccountId).ToList(),
            Profiles = profiles,
            Limits = limits,
            EffectiveDailyLimit = OutreachSchedule.EffectiveDailyLimit(sender?.DailyCap ?? _options.MaxDailyCap, limits.EmailDailyLimit, _options.MaxDailyCap),
            SenderDailyCap = sender?.DailyCap,
            MarketPolicy = marketPolicy,
            Markets = await _marketService.GetChoicesAsync(campaign.MarketCode),
            TestMailboxes = (await _campaignService.GetTestMailboxesAsync(BusinessId, id)).Select(m => m.EmailAddress).ToList(),
            ActivationProblems = campaign.OutreachChannel == OutreachChannel.Email
                ? await _campaignService.FindActivationProblemsAsync(BusinessId, campaign)
                : new List<string> { "Set the channel to Email and save first." },
            Checklist = checklist,
            CanRecordGoLive = _readinessService.CanRecord(UserId, IsSuperAdmin),
            GoLiveUserNames = goLiveUserNames,
            RegistrationNumber = await _profileService.GetRegistrationNumberAsync(BusinessId),
            MaxDailyCap = _options.MaxDailyCap,
            MaxTestMailboxes = CampaignOutreachService.MaxTestMailboxes,
            OptOutStats = await TryGetOptOutStatsAsync(id)
        });
    }

    // ================================================================== Review queue (task 15.1, mockup tab 7)

    /// <summary>
    /// "Review emails" in the menu and the strip (mockup tab 15, A1): straight to the queue when only
    /// one campaign has something waiting, otherwise a short chooser of every open email campaign.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> ReviewEmails()
    {
        try
        {
            var counts = await _navigationService.GetCountsAsync(BusinessId);
            var waiting = counts.Campaigns.Where(campaign => campaign.Total > 0).ToList();
            if (waiting.Count == 1)
                return waiting[0].FirstEmails == 0
                    ? RedirectToAction(nameof(ReviewFollowUps), new { id = waiting[0].CampaignId })
                    : RedirectToAction(nameof(Review), new { id = waiting[0].CampaignId });

            return View(counts);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the review chooser");
            TempData["Error"] = "The review list could not be loaded. Please try again.";
            return RedirectToAction("Campaigns", "Prospecting");
        }
    }

    /// <summary>
    /// Draft initial messages of an email campaign, one at a time with its position, the exact
    /// preview and the approval checks, plus the drafts that cannot be approved now (R10.6 to R10.10).
    /// Approve and Edit post to the same endpoints as the prospect page.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Review(int id, int? messageId)
    {
        try
        {
            var campaign = await _campaignService.GetCampaignAsync(BusinessId, id);
            if (campaign == null)
                return NotFound();
            if (campaign.OutreachChannel != OutreachChannel.Email)
            {
                TempData["Error"] = "This campaign does not use email.";
                return RedirectToAction(nameof(Campaign), new { id });
            }

            var queue = await _reviewQueueService.GetAsync(BusinessId, campaign, messageId);
            var counts = await _navigationService.GetCountsAsync(BusinessId);
            return View(new ReviewQueueViewModel
            {
                Campaign = campaign,
                Queue = queue,
                FollowUpsDue = counts.Campaigns.FirstOrDefault(item => item.CampaignId == id)?.FollowUpsDue ?? 0,
                TestMailboxes = campaign.IsDryRun
                    ? (await _campaignService.GetTestMailboxesAsync(BusinessId, id)).Select(m => m.EmailAddress).ToList()
                    : new List<string>()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the review queue of campaign {CampaignId}", id);
            TempData["Error"] = "The review queue could not be loaded. Please try again.";
            return RedirectToAction("Campaigns", "Prospecting");
        }
    }

    // ================================================================== Follow-up review (task 22.1, mockup tab 14)

    /// <summary>
    /// The follow-up mode of the review queue: follow-ups Due for review one at a time, with the two
    /// confirmations, the exact preview and subject, the blocked ones and those not due yet (R22.10 to R22.15).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> ReviewFollowUps(int id, int? messageId)
    {
        try
        {
            var campaign = await _campaignService.GetCampaignAsync(BusinessId, id);
            if (campaign == null)
                return NotFound();
            if (campaign.OutreachChannel != OutreachChannel.Email)
            {
                TempData["Error"] = "This campaign does not use email.";
                return RedirectToAction(nameof(Campaign), new { id });
            }

            return View(new FollowUpReviewViewModel
            {
                Campaign = campaign,
                Queue = await _followUpReviewService.GetQueueAsync(BusinessId, campaign, messageId, DateTime.UtcNow),
                TestMailboxes = campaign.IsDryRun
                    ? (await _campaignService.GetTestMailboxesAsync(BusinessId, id)).Select(m => m.EmailAddress).ToList()
                    : new List<string>()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the follow-up review of campaign {CampaignId}", id);
            TempData["Error"] = "The follow-up review could not be loaded. Please try again.";
            return RedirectToAction("Campaigns", "Prospecting");
        }
    }

    /// <summary>Approves one follow-up after both confirmations; every condition is checked again (R22.11 to R22.14).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostApproveFollowUp([FromBody] FollowUpApproveRequest request)
    {
        try
        {
            if (!TryReadRowVersion(request?.RowVersion, out var rowVersion))
                return Json(new { success = false, message = "Please reload the page and try again." });

            var result = await _followUpReviewService.ApproveAsync(BusinessId, request!.MessageId, rowVersion,
                request.IsMailboxSynchronised, request.IsOutcomesRecorded, UserId, DateTime.UtcNow);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? "Follow-up approved. It is sent today within the send window and daily limit, or it returns to Due for review at midnight."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to approve follow-up {MessageId}", request?.MessageId);
            return Json(new { success = false, message = "The follow-up could not be approved. Please try again." });
        }
    }

    // ================================================================== Reporting (task 23.3, mockup tabs 6 and 16)

    /// <summary>Adds a campaign note from the campaign Overview page (R27.10, R27.11).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostAddCampaignNote([FromBody] CampaignNoteRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Please reload the page and try again." });

            var result = await _reportService.AddCampaignNoteAsync(BusinessId, request.CampaignId, request.Category, request.NoteText, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Note saved with your name and the time." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add a note to campaign {CampaignId}", request?.CampaignId);
            return Json(new { success = false, message = "The note could not be saved. Please try again." });
        }
    }

    /// <summary>Saves the trials and paid subscriptions of a prospect; blank stays Unknown (R27.2 to R27.4).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveProspectAttribution([FromBody] ProspectAttributionRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Please reload the page and try again." });

            var result = await _reportService.SaveAttributionAsync(BusinessId, request.ProspectId, request.TrialRegistrations,
                request.ActivatedTrials, request.PaidSubscriptions, request.Note, UserId, DateTime.UtcNow);
            return Json(new
            {
                success = result.Success,
                message = result.Success ? "Saved with your name and the time. Blank fields stay Unknown." : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save the attribution of prospect {ProspectId}", request?.ProspectId);
            return Json(new { success = false, message = "The results could not be saved. Please try again." });
        }
    }

    /// <summary>The evaluation groups of the business, 15 per page, with their headline figures (mockup tab 16 C).</summary>
    [HttpGet]
    public async Task<IActionResult> EvaluationGroups(int page = 1)
    {
        try
        {
            var (rows, total, currentPage) = await _reportService.GetGroupsPageAsync(BusinessId, Math.Max(page, 1), DateOnly.FromDateTime(DateTime.UtcNow));
            return View(new EvaluationGroupsViewModel
            {
                Rows = rows,
                TotalCount = total,
                Page = currentPage,
                PageSize = Portal.Infrastructure.Repositories.Outreach.EvaluationGroupRepository.DefaultPageSize
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the evaluation groups");
            TempData["Error"] = "The evaluation groups could not be loaded. Please try again.";
            return RedirectToAction("Campaigns", "Prospecting");
        }
    }

    /// <summary>Create (name, market, region) or edit a group with its campaign memberships (mockup tab 16 D).</summary>
    [HttpGet]
    public async Task<IActionResult> EvaluationGroupEdit(int? id)
    {
        try
        {
            var form = await _reportService.GetGroupFormAsync(BusinessId, id);
            if (form == null)
                return NotFound();
            return View(form);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the evaluation group form {GroupId}", id);
            TempData["Error"] = "The evaluation group could not be loaded. Please try again.";
            return RedirectToAction(nameof(EvaluationGroups));
        }
    }

    /// <summary>Saves a group and its memberships in one transaction; every change is audited (R27.14 to R27.18).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveEvaluationGroup([FromBody] SaveEvaluationGroupRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Please reload the page and try again." });

            var memberships = new List<GroupMembershipInput>();
            foreach (var item in request.Memberships ?? new List<GroupMembershipRequest>())
            {
                if (!Enum.TryParse<GroupMembership>(item.Membership, true, out var membership) || !Enum.IsDefined(membership))
                    return Json(new { success = false, message = "A campaign has no valid choice. Reload the page and try again." });
                memberships.Add(new GroupMembershipInput(item.CampaignId, membership, item.ExclusionNote));
            }

            var result = await _reportService.SaveGroupAsync(BusinessId, request.GroupId, request.Name, request.MarketCode,
                request.RegionLabel, memberships, UserId);
            return Json(new
            {
                success = result.Success,
                message = result.Success ? "Saved. Each change is logged and applies to the next report; campaign results do not change." : result.Message,
                groupId = result.Success ? result.Id : null
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save evaluation group {GroupId}", request?.GroupId);
            return Json(new { success = false, message = "The evaluation group could not be saved. Please try again." });
        }
    }

    // ================================================================== Data requests (task 25.1, mockup tab 17)

    /// <summary>A business owner or a Super Admin may record an objection or erase; the services check it again.</summary>
    private async Task<bool> CanActOnDataRequestsAsync() => IsSuperAdmin || await _userNameResolver.IsBusinessOwnerAsync(UserId);

    /// <summary>The subject access search and the retention card. Any operator can search and export.</summary>
    [HttpGet]
    public async Task<IActionResult> DataRequests(string? email, int page = 1)
    {
        try
        {
            var now = DateTime.UtcNow;
            return View(new DataRequestsViewModel
            {
                SearchAddress = email?.Trim() ?? string.Empty,
                Search = string.IsNullOrWhiteSpace(email) ? null : await _subjectAccessService.SearchAsync(BusinessId, email),
                Retention = await _retentionService.GetOverviewAsync(BusinessId, now, Math.Max(page, 1)),
                CanAct = await CanActOnDataRequestsAsync(),
                IsSuperAdmin = IsSuperAdmin
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the data requests page");
            TempData["Error"] = "The data requests page could not be loaded. Please try again.";
            return RedirectToAction("Campaigns", "Prospecting");
        }
    }

    /// <summary>Exports the prospect's data as a file; audited with a request reference (R26.7).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostExportSubjectData([FromBody] SubjectRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Please reload the page and try again." });

            var result = await _subjectAccessService.ExportAsync(BusinessId, request.ProspectId, UserId, DateTime.UtcNow);
            return result.Success
                ? Json(new { success = true, fileName = result.Data!.FileName, content = result.Data.Json, reference = result.Data.Reference })
                : Json(new { success = false, message = result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export the data of prospect {ProspectId}", request?.ProspectId);
            return Json(new { success = false, message = "The export could not be created. Please try again." });
        }
    }

    /// <summary>Records an objection: suppresses the address and cancels unsent emails (R26.10).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostRecordObjection([FromBody] SubjectRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Please reload the page and try again." });

            var result = await _subjectAccessService.RecordObjectionAsync(BusinessId, request.ProspectId, UserId, await CanActOnDataRequestsAsync(), DateTime.UtcNow);
            return result.Success
                ? Json(new { success = true, reference = result.Data!.Reference, cancelled = result.Data.CancelledMessages })
                : Json(new { success = false, message = result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record an objection for prospect {ProspectId}", request?.ProspectId);
            return Json(new { success = false, message = "The objection could not be recorded. Nothing was changed. Please try again." });
        }
    }

    /// <summary>Erases the prospect: one transaction, suppression kept, rolled back on any failure (R26.8, R26.9).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostEraseProspect([FromBody] SubjectRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Please reload the page and try again." });

            var result = await _subjectAccessService.EraseAsync(BusinessId, request.ProspectId, request.TypedAddress, UserId,
                await CanActOnDataRequestsAsync(), DateTime.UtcNow);
            return result.Success
                ? Json(new { success = true, reference = result.Data!.Reference, cancelled = result.Data.CancelledMessages })
                : Json(new { success = false, message = result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to erase prospect {ProspectId}", request?.ProspectId);
            return Json(new { success = false, message = "The prospect could not be erased. Nothing was changed. Please try again." });
        }
    }

    /// <summary>Sets or removes the retention hold of a prospect (R26.4).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSetRetentionHold([FromBody] RetentionHoldRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Please reload the page and try again." });

            var result = await _retentionService.SetHoldAsync(BusinessId, request.ProspectId, request.IsHold, UserId);
            return Json(new { success = result.Success, message = result.Success ? (request.IsHold ? "Retention hold set." : "Retention hold removed.") : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to set the retention hold of prospect {ProspectId}", request?.ProspectId);
            return Json(new { success = false, message = "The hold could not be saved. Please try again." });
        }
    }

    /// <summary>Switches the retention job on or back to preview mode; Super Admin only.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSetRetentionEnforcement([FromBody] RetentionEnforcementRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Please reload the page and try again." });

            var result = await _retentionService.SetEnforcedAsync(request.IsEnforced, UserId, IsSuperAdmin);
            return Json(new { success = result.Success, message = result.Success ? null : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to change the retention setting");
            return Json(new { success = false, message = "The retention setting could not be changed. Please try again." });
        }
    }

    /// <summary>The group report: totals, per-campaign comparison and excluded candidates (mockup tab 6, R27.19 to R27.25).</summary>
    [HttpGet]
    public async Task<IActionResult> EvaluationGroup(int id)
    {
        try
        {
            var report = await _reportService.GetGroupReportAsync(BusinessId, id, DateOnly.FromDateTime(DateTime.UtcNow));
            if (report == null)
                return NotFound();
            return View(report);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the report of evaluation group {GroupId}", id);
            TempData["Error"] = "The group report could not be loaded. Please try again.";
            return RedirectToAction(nameof(EvaluationGroups));
        }
    }

    /// <summary>The campaign opt-out figure; a failure here never hides the rest of the page.</summary>
    private async Task<Portal.Infrastructure.Repositories.Outreach.CampaignOptOutStats?> TryGetOptOutStatsAsync(int campaignId)
    {
        try
        {
            return await _suppressionListService.GetCampaignOptOutStatsAsync(BusinessId, campaignId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the opt-out figure of campaign {CampaignId}", campaignId);
            return null;
        }
    }

    // ================================================================== Suppression list (task 18.2, mockup tab 12)

    /// <summary>
    /// Every suppressed address and domain of the business, newest first, 15 per page, with the
    /// prospect and campaign it came from. Filters come from the query string (bookmarkable) and are
    /// all parameterised.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Suppressions(string? source, string? keyType, int? campaignId,
        DateOnly? from, DateOnly? to, string? search, int page = 1)
    {
        try
        {
            var filter = new Portal.Infrastructure.Repositories.Outreach.SuppressionListFilter
            {
                Source = Enum.TryParse<Portal.Infrastructure.Repositories.Outreach.SuppressionSourceGroup>(source, true, out var group)
                    ? group : Portal.Infrastructure.Repositories.Outreach.SuppressionSourceGroup.All,
                KeyType = keyType switch { "address" => SuppressionKeyType.Address, "domain" => SuppressionKeyType.Domain, _ => null },
                CampaignId = campaignId,
                FromDate = from,
                ToDate = to,
                Search = string.IsNullOrWhiteSpace(search) ? null : search.Trim()[..Math.Min(search.Trim().Length, 100)]
            };

            var result = await _suppressionListService.GetPageAsync(BusinessId, filter, Math.Max(page, 1), DateTime.UtcNow);
            var names = await _userNameResolver.ResolveNamesAsync(result.Rows.Select(row => row.CreatedByUserId));
            return View(new SuppressionListViewModel
            {
                Result = result,
                Filter = filter,
                Source = filter.Source == Portal.Infrastructure.Repositories.Outreach.SuppressionSourceGroup.All ? "" : filter.Source.ToString().ToLowerInvariant(),
                KeyType = keyType is "address" or "domain" ? keyType : "",
                UserNames = names,
                IsSuperAdmin = IsSuperAdmin
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the suppression list");
            TempData["Error"] = "The suppression list could not be loaded. Please try again.";
            return RedirectToAction("Campaigns", "Prospecting");
        }
    }

    // ================================================================== Delivery problems (task 18.1, mockup tab 8)

    /// <summary>
    /// Failed and Unknown emails of the business with the reason, codes and last server reply, 15 per
    /// page, plus the read-only failure rules. Retry, correct address and reconcile call the same
    /// endpoints as the prospect page, which re-check every condition.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> DeliveryProblems(int? campaignId, string? status, string? reason, int page = 1)
    {
        try
        {
            var filter = new Portal.Infrastructure.Repositories.Outreach.DeliveryProblemFilter
            {
                CampaignId = campaignId,
                Status = status switch { "failed" => OutreachMessageStatus.Failed, "unknown" => OutreachMessageStatus.Unknown, _ => null },
                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()[..Math.Min(reason.Trim().Length, 100)]
            };

            var result = await _deliveryProblemService.GetPageAsync(BusinessId, filter, Math.Max(page, 1));
            return View(new DeliveryProblemsViewModel
            {
                Result = result,
                Filter = filter,
                Status = status is "failed" or "unknown" ? status : ""
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the delivery problems");
            TempData["Error"] = "The delivery problems could not be loaded. Please try again.";
            return RedirectToAction("Campaigns", "Prospecting");
        }
    }

    // ================================================================== outcomes (task 16, mockup tab 4)

    /// <summary>Records one outcome with its activity and cascades (R22); everything rolls back on failure (R22.3).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostRecordOutcome([FromBody] RecordOutcomeRequest request)
    {
        try
        {
            if (request == null || !Enum.IsDefined(typeof(OutcomeType), request.OutcomeType))
                return Json(new { success = false, message = "Choose an outcome." });

            var type = (OutcomeType)request.OutcomeType;
            var result = await _outcomeService.RecordAsync(BusinessId, request.ProspectId, request.CampaignId, type,
                request.Note, request.DeliveryFailureRuleId, UserId, DateTime.UtcNow);
            if (!result.Success)
                return Json(new { success = false, message = result.Message });

            var data = result.Data!;
            var parts = new List<string> { OutcomeService.Label(type) + " recorded and added to the timeline." };
            if (data.IsAddressSuppressed)
                parts.Add("The address is now on the suppression list, so no campaign emails it again.");
            if (data.CancelledMessages > 0)
                parts.Add($"{data.CancelledMessages} unsent email(s) were cancelled.");
            if (data.IsCampaignPaused)
                parts.Add("The campaign email was paused: 2 hard bounces in the first 20 sends. An alert was raised.");
            return Json(new { success = true, message = string.Join(" ", parts) });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record an outcome for prospect {ProspectId}", request?.ProspectId);
            return Json(new { success = false, message = "The outcome could not be recorded. Nothing was changed. Please try again." });
        }
    }

    /// <summary>Super_Admin removal with a required reason and an audit entry (R21.12, R21.13).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostRemoveSuppression([FromBody] RemoveSuppressionRequest request)
    {
        try
        {
            var result = await _suppressionService.RemoveAsync(BusinessId, request.Id, request.Reason, UserId, IsSuperAdmin);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? "The entry was removed. Your name, the time and the reason are recorded. Emails cancelled because of it stay cancelled."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove suppression entry {SuppressionId}", request?.Id);
            return Json(new { success = false, message = "The entry could not be removed. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveCampaignEmailSettings([FromBody] SaveCampaignEmailSettingsRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Nothing to save." });

            var result = await _campaignService.SaveEmailSettingsAsync(BusinessId, request.CampaignId, new CampaignEmailSettingsInput
            {
                Channel = (OutreachChannel)request.Channel,
                SenderAccountId = request.SenderAccountId,
                OutreachProfileId = request.OutreachProfileId,
                MarketCode = request.MarketCode,
                RegionLabel = request.RegionLabel,
                WeeklyTarget = request.WeeklyTarget
            }, UserId);

            return Json(new { success = result.Success, message = result.Success ? "Email settings saved." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save email settings of campaign {CampaignId}", request?.CampaignId);
            return Json(new { success = false, message = "The email settings could not be saved. Please try again." });
        }
    }

    // ================================================================== Email log (R35, mockup tab 11)

    /// <summary>
    /// Read-only list of every campaign email of the business, newest change first, 15 per page.
    /// Filters come from the query string so a filtered view can be bookmarked; all are parameterised.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> EmailLog(int? campaignId, string? status, int? senderId, string? type,
        DateOnly? from, DateOnly? to, string? search, int page = 1)
    {
        try
        {
            var filter = new Portal.Infrastructure.Repositories.Outreach.EmailLogFilter
            {
                CampaignId = campaignId,
                Status = Enum.TryParse<Portal.Infrastructure.Repositories.Outreach.EmailLogStatusGroup>(status, true, out var group)
                    ? group : Portal.Infrastructure.Repositories.Outreach.EmailLogStatusGroup.All,
                SenderAccountId = senderId,
                IsDryRun = type switch { "real" => false, "dryrun" => true, _ => null },
                FromDate = from,
                ToDate = to,
                Search = string.IsNullOrWhiteSpace(search) ? null : search.Trim()
            };

            var result = await _emailLogService.GetPageAsync(BusinessId, filter, Math.Max(page, 1), DateTime.UtcNow);
            return View(new EmailLogViewModel
            {
                Result = result,
                Filter = filter,
                Status = filter.Status == Portal.Infrastructure.Repositories.Outreach.EmailLogStatusGroup.All ? "" : filter.Status.ToString().ToLowerInvariant(),
                Type = type is "real" or "dryrun" ? type : ""
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the email log");
            TempData["Error"] = "The email log could not be loaded. Please try again.";
            return RedirectToAction("Campaigns", "Prospecting");
        }
    }

    /// <summary>Details of one email (R35.5): recipients, Message-ID, approval, history and every send attempt.</summary>
    [HttpGet]
    public async Task<IActionResult> AxGetEmailLogDetail(int messageId)
    {
        try
        {
            var detail = await _emailLogService.GetDetailAsync(BusinessId, messageId, DateTime.UtcNow);
            if (detail == null)
                return Json(new { success = false, message = "Email not found." });

            return Json(new
            {
                success = true,
                data = new
                {
                    detail.MessageId,
                    detail.ProspectId,
                    detail.Status,
                    detail.StatusReason,
                    detail.From,
                    detail.To,
                    detail.IsDryRun,
                    detail.Subject,
                    detail.MessageIdHeader,
                    detail.ApprovedBy,
                    detail.ApprovedAtUtc,
                    detail.ApprovalKind,
                    detail.ApprovedPolicyVersion,
                    detail.LastServerResponse,
                    detail.AttemptCount,
                    waiting = detail.Waiting?.Lines,
                    history = detail.History.Select(step => new { step.Label, step.AtUtc, step.Detail }),
                    attempts = detail.Attempts.Select(attempt => new
                    {
                        attempt.AttemptNumber,
                        attempt.AttemptedAtUtc,
                        step = attempt.Step.ToString(),
                        attempt.SmtpReplyCode,
                        attempt.EnhancedStatusCode,
                        attempt.ResponseText,
                        rule = attempt.IsUnclassified ? "Unclassified" : attempt.DeliveryFailureRuleId.HasValue ? "Rule " + attempt.DeliveryFailureRuleId : null,
                        decision = attempt.Decision.ToString()
                    })
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load email log detail {MessageId}", messageId);
            return Json(new { success = false, message = "The details could not be loaded. Please try again." });
        }
    }

    /// <summary>
    /// Records a go-live item (R24.3): items 2 and 3 and the DKIM note on the campaign's current
    /// sender, item 4 on the campaign. Super_Admin or founder user only (checked in the service).
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostRecordGoLiveItem([FromBody] GoLiveItemRequest request)
    {
        try
        {
            if (request == null || !Enum.IsDefined(typeof(ReadinessItemKey), request.ItemKey))
                return Json(new { success = false, message = "Unknown go-live item." });

            var key = (ReadinessItemKey)request.ItemKey;
            var campaign = await _campaignService.GetCampaignAsync(BusinessId, request.CampaignId);
            if (campaign == null)
                return Json(new { success = false, message = "Campaign not found." });

            ServiceResult result;
            if (key == ReadinessItemKey.DryRunPassed)
                result = await _readinessService.CompleteDryRunItemAsync(BusinessId, campaign.Id, request.Note, UserId, IsSuperAdmin);
            else if (campaign.SenderAccountId is not int senderId)
                return Json(new { success = false, message = "Choose a sender account for this campaign first." });
            else
                result = await _readinessService.CompleteSenderItemAsync(BusinessId, senderId, key, request.Note, UserId, IsSuperAdmin);

            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? (key == ReadinessItemKey.DryRunPassed
                        ? "Recorded with your name and the time, for this campaign."
                        : "Recorded with your name and the time. It applies to every campaign that uses this sender.")
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record go-live item {ItemKey} of campaign {CampaignId}", request?.ItemKey, request?.CampaignId);
            return Json(new { success = false, message = "The item could not be recorded. Please try again." });
        }
    }

    /// <summary>
    /// Clears a completed go-live item with a 1 to 500 character reason (R24.7, R24.8). Real sends
    /// that depend on it stop before their next attempt, because the claim re-reads the checklist.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostClearGoLiveItem([FromBody] GoLiveItemRequest request)
    {
        try
        {
            if (request == null || !Enum.IsDefined(typeof(ReadinessItemKey), request.ItemKey))
                return Json(new { success = false, message = "Unknown go-live item." });

            var key = (ReadinessItemKey)request.ItemKey;
            var campaign = await _campaignService.GetCampaignAsync(BusinessId, request.CampaignId);
            if (campaign == null)
                return Json(new { success = false, message = "Campaign not found." });

            ServiceResult result;
            if (key == ReadinessItemKey.DryRunPassed)
                result = await _readinessService.ClearDryRunItemAsync(BusinessId, campaign.Id, request.Reason, UserId, IsSuperAdmin);
            else if (campaign.SenderAccountId is not int senderId)
                return Json(new { success = false, message = "This campaign has no sender account." });
            else
                result = await _readinessService.ClearSenderItemAsync(BusinessId, senderId, key, request.Reason, UserId, IsSuperAdmin);

            return Json(new
            {
                success = result.Success,
                message = result.Success ? "Item cleared. The reason, your name and the time are recorded." : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to clear go-live item {ItemKey} of campaign {CampaignId}", request?.ItemKey, request?.CampaignId);
            return Json(new { success = false, message = "The item could not be cleared. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostActivateCampaign([FromBody] CampaignActionRequest request)
    {
        try
        {
            var result = await _campaignService.ActivateAsync(BusinessId, request.CampaignId, UserId);
            if (!result.Success)
                return Json(new { success = false, message = result.Message });

            return Json(new
            {
                success = true,
                message = result.Data?.IsRegistrationNumberMissing == true
                    ? "Campaign activated. Note: the company registration number is empty in My Business, so it is left out of the footer."
                    : "Campaign activated for email. Approved emails can now be picked by the dispatcher."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to activate campaign {CampaignId}", request?.CampaignId);
            return Json(new { success = false, message = "The campaign could not be activated. Please try again." });
        }
    }

    /// <summary>Kill switch (R25): stops this campaign's email and cancels its unsent emails.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostPauseCampaignEmail([FromBody] CampaignPauseRequest request)
    {
        try
        {
            var result = await _campaignService.PauseCampaignAsync(BusinessId, request.CampaignId, request.Reason, UserId);
            if (!result.Success)
                return Json(new { success = false, message = result.Message });

            return Json(new
            {
                success = true,
                message = $"Campaign email paused. {result.Data} unsent email(s) were cancelled. Mail already submitted to the mail server cannot be recalled."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to pause the email of campaign {CampaignId}", request?.CampaignId);
            return Json(new { success = false, message = "The campaign could not be paused. Nothing was changed. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostResumeCampaignEmail([FromBody] CampaignPauseRequest request)
    {
        try
        {
            var result = await _campaignService.ResumeCampaignAsync(BusinessId, request.CampaignId, request.Reason, UserId);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? "Campaign email resumed. Emails cancelled by the pause stay cancelled; import the workbook again to create new drafts for them, then approve them."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resume the email of campaign {CampaignId}", request?.CampaignId);
            return Json(new { success = false, message = "The campaign could not be resumed. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveTestMailboxes([FromBody] SaveTestMailboxesRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Nothing to save." });

            var addresses = (request.Addresses ?? new List<string?>()).Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
            var result = await _campaignService.SaveTestMailboxesAsync(BusinessId, request.CampaignId, addresses, UserId);
            return Json(new { success = result.Success, message = result.Success ? $"{addresses.Count} test mailbox(es) saved." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save test mailboxes of campaign {CampaignId}", request?.CampaignId);
            return Json(new { success = false, message = "The test mailboxes could not be saved. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostEnableDryRun([FromBody] CampaignActionRequest request)
    {
        try
        {
            var result = await _campaignService.EnableDryRunAsync(BusinessId, request.CampaignId, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Dry run is on. Emails go only to the test mailboxes." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to switch dry run on for campaign {CampaignId}", request?.CampaignId);
            return Json(new { success = false, message = "Dry run could not be switched on. Please try again." });
        }
    }

    /// <summary>What switching dry run off would do, shown before the confirmation (R23.9, R23.11).</summary>
    [HttpGet]
    public async Task<IActionResult> AxGetDryRunOffPreview(int campaignId)
    {
        try
        {
            var result = await _campaignService.PreviewDryRunOffAsync(BusinessId, campaignId);
            if (!result.Success || result.Data == null)
                return Json(new { success = false, message = result.Message });

            return Json(new
            {
                success = true,
                data = new
                {
                    result.Data.CanSwitch,
                    result.Data.IncompleteItems,
                    result.Data.RealMessagesToCreate,
                    result.Data.ApprovalsToCarryOver
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to preview the dry-run switch of campaign {CampaignId}", campaignId);
            return Json(new { success = false, message = "The switch could not be checked. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostDisableDryRun([FromBody] CampaignActionRequest request)
    {
        try
        {
            var result = await _campaignService.DisableDryRunAsync(BusinessId, request.CampaignId, UserId);
            if (!result.Success || result.Data == null)
                return Json(new { success = false, message = result.Message });

            return Json(new
            {
                success = true,
                message = $"Dry run is off. {result.Data.RealMessagesCreated} real email(s) created, " +
                          $"{result.Data.ApprovalsCarriedOver} approval(s) carried over, {result.Data.DryRunMessagesCancelled} unsent dry-run email(s) cancelled."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to switch dry run off for campaign {CampaignId}", request?.CampaignId);
            return Json(new { success = false, message = "Dry run could not be switched off. Please try again." });
        }
    }

    // ================================================================== Cold Outreach assistant page (task 17.1, mockup tab 2)

    /// <summary>
    /// The assistant switch, today's figures per sender, the limits of every open email campaign and
    /// the activity log from the outreach audit trail (15 per page, area filter in the query string).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Assistant(string? area, int page = 1)
    {
        try
        {
            var activityArea = Enum.TryParse<AssistantActivityArea>(area, true, out var parsed) ? parsed : AssistantActivityArea.All;
            var activity = await _limitsService.GetActivityAsync(BusinessId, activityArea, Math.Max(page, 1));

            // The reply mailbox figures of the card (R34.19, R34.26).
            ViewData["PendingOutcomeReviews"] = await _outcomeReviewService.CountPendingAsync(BusinessId);
            var readingMailboxes = (await _replyMailboxService.GetAllAsync(BusinessId)).Where(m => m.Mode != ReplyMailboxMode.None).ToList();
            ViewData["ReplyMailboxFailing"] = readingMailboxes.Count(m => m.Status == ReplyMailboxStatus.Failing || m.ConsecutiveFailureCount >= _options.InboxFailureThreshold);
            ViewData["ReplyMailboxCount"] = readingMailboxes.Count;

            return View(new AssistantPageViewModel
            {
                Status = await _assistantService.GetStatusAsync(BusinessId),
                Overview = await _limitsService.GetOverviewAsync(BusinessId, DateTime.UtcNow),
                Limits = await _limitsService.GetLimitRowsAsync(BusinessId),
                Activity = activity,
                Area = activityArea == AssistantActivityArea.All ? "" : activityArea.ToString().ToLowerInvariant(),
                UserNames = await _userNameResolver.ResolveNamesAsync(activity.Rows.Select(row => row.ActedByUserId)),
                PlatformCeiling = _options.MaxDailyCap,
                MaxFollowUpDelay = _options.MaxFollowUpDelayBusinessDays
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the Cold Outreach assistant page");
            TempData["Error"] = "The Cold Outreach assistant page could not be loaded. Please try again.";
            return RedirectToAction("Index", "Assistants");
        }
    }

    /// <summary>Saves every limit or none (R28.15, R28.16); one audit entry per changed value (R28.17).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveAssistantLimits([FromBody] SaveAssistantLimitsRequest request)
    {
        try
        {
            if (request == null)
                return Json(new { success = false, message = "Nothing to save." });

            var result = await _limitsService.SaveLimitsAsync(BusinessId,
                (request.Campaigns ?? new()).Select(item => new CampaignLimitInput(item.CampaignId, item.EmailDailyLimit, item.FollowUpDelayBusinessDays)).ToList(),
                (request.Senders ?? new()).Select(item => new SenderCapInput(item.SenderId, item.DailyCap)).ToList(),
                UserId);
            if (!result.Success)
                return Json(new { success = false, message = "Nothing was saved and your saved limits stay as they are. Fix these values:\n" + result.Message });

            return Json(new
            {
                success = true,
                message = result.Data == 0
                    ? "Nothing changed."
                    : $"{result.Data} value(s) changed. Each change is in the activity log below with your name and the time.\nThe dispatcher uses the new limits from its next cycle."
            });
        }
        catch (Exception ex)
        {
            // One transaction: a failure leaves every previous value in place.
            _logger.LogError(ex, "Failed to save the Cold Outreach limits");
            return Json(new { success = false, message = "The limits were not saved and every previous value is kept. Please try again." });
        }
    }

    // ================================================================== Cold Outreach assistant card (task 11.3)

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostEnableColdOutreachAssistant()
    {
        try
        {
            var result = await _assistantService.EnableAsync(BusinessId, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Cold Outreach assistant enabled. Approved emails can now be sent within the limits." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enable the Cold Outreach assistant");
            return Json(new { success = false, message = "The assistant could not be enabled. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostDisableColdOutreachAssistant([FromBody] DisableAssistantRequest request)
    {
        try
        {
            var result = await _assistantService.DisableAsync(BusinessId, request?.Reason, UserId);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? $"Cold Outreach assistant disabled. {result.Data} unsent email(s) were cancelled. Mail already submitted is not recalled."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            // The switch and the cancellations are one transaction, so nothing changed (R28.8).
            _logger.LogError(ex, "Failed to disable the Cold Outreach assistant");
            return Json(new { success = false, message = "The assistant was not disabled and no email was changed. Please try again." });
        }
    }

    // ================================================================== prospect email section (mockup tab 4)

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveProspectEligibility([FromBody] ProspectEligibilityRequest request)
    {
        try
        {
            var result = await _eligibilityService.SaveEligibilityFieldsAsync(BusinessId, request.ProspectId, request.CorporateLegalStatus, request.EvidenceUrl);
            return Json(new { success = result.Success, message = result.Success ? "Legal status saved." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save eligibility fields of prospect {ProspectId}", request?.ProspectId);
            return Json(new { success = false, message = "The legal status could not be saved. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostVerifyProspectEmail([FromBody] ProspectEligibilityRequest request)
    {
        try
        {
            var result = await _eligibilityService.VerifyAsync(BusinessId, request.ProspectId, request.VerifiedPageUrl, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Address verified. Recorded with your name, the time and the page." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to verify the address of prospect {ProspectId}", request?.ProspectId);
            return Json(new { success = false, message = "The verification could not be recorded. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveOutreachDraft([FromBody] OutreachMessageActionRequest request)
    {
        try
        {
            if (!TryReadRowVersion(request?.RowVersion, out var rowVersion))
                return Json(new { success = false, message = "Please reload the page and try again." });

            var result = await _messageService.EditAsync(BusinessId, request!.MessageId, request.Subject, request.Body, rowVersion, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Email saved. Any approval was cleared; approve it again when ready." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save outreach message {MessageId}", request?.MessageId);
            return Json(new { success = false, message = "The email could not be saved. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostApproveOutreachMessage([FromBody] OutreachMessageActionRequest request)
    {
        try
        {
            if (!TryReadRowVersion(request?.RowVersion, out var rowVersion))
                return Json(new { success = false, message = "Please reload the page and try again." });

            var result = await _messageService.ApproveAsync(BusinessId, request!.MessageId, rowVersion, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Email approved. It is queued once every sending condition holds." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to approve outreach message {MessageId}", request?.MessageId);
            return Json(new { success = false, message = "The email could not be approved. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostRevokeOutreachMessage([FromBody] OutreachMessageActionRequest request)
    {
        try
        {
            var result = await _messageService.RevokeAsync(BusinessId, request.MessageId, request.Reason, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Approval revoked. The email is a Draft again." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to revoke outreach message {MessageId}", request?.MessageId);
            return Json(new { success = false, message = "The approval could not be revoked. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostResolveUnknownMessage([FromBody] OutreachMessageActionRequest request)
    {
        try
        {
            var result = await _messageService.ResolveUnknownAsync(BusinessId, request.MessageId, (UnknownResolution)request.Resolution, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Resolution recorded." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve outreach message {MessageId}", request?.MessageId);
            return Json(new { success = false, message = "The resolution could not be recorded. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostRetryOutreachMessage([FromBody] OutreachMessageActionRequest request)
    {
        try
        {
            var result = await _messageService.RetryAsync(BusinessId, request.MessageId, UserId);
            return Json(new { success = result.Success, message = result.Success ? "The email is back in the queue with its approval." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retry outreach message {MessageId}", request?.MessageId);
            return Json(new { success = false, message = "The email could not be retried. Please try again." });
        }
    }

    /// <summary>Retries every eligible Failed email of one campaign with the single-retry rules; Unknown emails are never touched (R33.14).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostRetryAllEligible([FromBody] RetryAllRequest request)
    {
        try
        {
            if (request == null || request.CampaignId <= 0)
                return Json(new { success = false, message = "Choose a campaign first." });

            var result = await _messageService.RetryAllEligibleAsync(BusinessId, request.CampaignId, UserId);
            if (!result.Success)
                return Json(new { success = false, message = result.Message });

            var data = result.Data!;
            var text = $"{data.Requeued} email(s) went back to the queue. {data.Skipped} were skipped.";
            if (data.SkippedReasons.Count > 0)
                text += " Skipped: " + string.Join("; ", data.SkippedReasons.Take(5)) + ".";
            return Json(new { success = true, message = text });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retry the eligible emails of campaign {CampaignId}", request?.CampaignId);
            return Json(new { success = false, message = "The emails could not be retried. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostCorrectOutreachAddress([FromBody] OutreachMessageActionRequest request)
    {
        try
        {
            var result = await _messageService.CorrectAddressAsync(BusinessId, request.MessageId, request.Address, UserId);
            return Json(new { success = result.Success, message = result.Success ? "Address corrected. The email is a Draft again and needs a new approval; verify the new address first." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to correct the address of outreach message {MessageId}", request?.MessageId);
            return Json(new { success = false, message = "The address could not be corrected. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostResendOutreachMessage([FromBody] OutreachMessageActionRequest request)
    {
        try
        {
            var result = await _messageService.ResendAsync(BusinessId, request.MessageId, UserId);
            return Json(new { success = result.Success, message = result.Success ? "The email is a Draft again and needs a new approval." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to re-send outreach message {MessageId}", request?.MessageId);
            return Json(new { success = false, message = "The email could not be moved back to Draft. Please try again." });
        }
    }

    private static bool TryReadRowVersion(string? value, out byte[] rowVersion)
    {
        rowVersion = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(value))
            return false;
        try
        {
            rowVersion = Convert.FromBase64String(value);
            return rowVersion.Length == 8;
        }
        catch (FormatException ex)
        {
            return false;
        }
    }

    private static bool TryParseTime(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value?.Trim(), new[] { "HH:mm", "H:mm", "HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
}
