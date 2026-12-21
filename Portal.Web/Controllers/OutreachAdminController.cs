using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Controllers;

/// <summary>Approve a sender account of a business.</summary>
public record OutreachSenderApproveRequest(int BusinessId, int SenderAccountId);

/// <summary>Create a Draft policy for a market (a new version when the market has one).</summary>
public record OutreachPolicyCreateRequest(int BusinessId, string? MarketCode, string? DocumentRefs, string? Note);

/// <summary>Edit the document references and note of a Draft policy.</summary>
public record OutreachPolicyUpdateRequest(int BusinessId, int PolicyId, string? DocumentRefs, string? Note);

/// <summary>
/// Approve a policy. The three confirmations are the external launch gates of R32.4; all three
/// must be true, checked here as well as in the dialog.
/// </summary>
public record OutreachPolicyApproveRequest(int BusinessId, int PolicyId, bool IsLegalOpinionInPlace, bool IsPrivacyNoticePublished,
    bool IsInterestsAssessmentComplete);

/// <summary>Suspend or supersede a policy.</summary>
public record OutreachPolicyActionRequest(int BusinessId, int PolicyId);

/// <summary>The posted live settings, keyed by setting key ("Outreach.MaxDailyCap" and so on).</summary>
public record OutreachSettingsSaveRequest(Dictionary<string, string?>? Values);

/// <summary>Pause or resume all outreach sending, with the required reason.</summary>
public record OutreachPauseRequest(string? Reason);

/// <summary>
/// Super_Admin administration of cold email outreach (R1.15, mockup tab 10): the sender accounts
/// of every business that wait for approval (later also the compliance policies and the live
/// settings). Business_Grants are not managed here: they are records in
/// [outreach].[BusinessEnhancedModule] (R1.8). Tenant-less: each action names its business, and
/// the services check the Super_Admin rule a second time.
/// </summary>
[Authorize(Roles = "SuperAdmin")]
[Route("Admin/Outreach")]
public class OutreachAdminController : Controller
{
    private readonly OutreachAdminService _adminService;
    private readonly SenderAccountService _senderService;
    private readonly CompliancePolicyService _policyService;
    private readonly OutreachSettingsService _settingsService;
    private readonly Portal.Infrastructure.Services.UserNameResolver _userNameResolver;
    private readonly OutreachMarketService _marketService;
    private readonly ILogger<OutreachAdminController> _logger;

    public OutreachAdminController(
        OutreachAdminService adminService,
        SenderAccountService senderService,
        CompliancePolicyService policyService,
        OutreachSettingsService settingsService,
        Portal.Infrastructure.Services.UserNameResolver userNameResolver,
        OutreachMarketService marketService,
        ILogger<OutreachAdminController> logger)
    {
        _marketService = marketService;
        _settingsService = settingsService;
        _userNameResolver = userNameResolver;
        _policyService = policyService;
        _adminService = adminService;
        _senderService = senderService;
        _logger = logger;
    }

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    private bool IsSuperAdmin => User.IsInRole("SuperAdmin");

    // GET /Admin/Outreach
    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        try
        {
            var model = await _adminService.GetOverviewAsync();
            ViewData["OutreachMarkets"] = (await _marketService.GetActiveAsync())
                .Select(market => new { code = market.Code, name = market.Name })
                .ToList();

            // The settings section must never hide the rest of the page.
            try
            {
                var settings = await _settingsService.GetPageAsync();
                ViewData["OutreachSettings"] = settings;
                ViewData["OutreachSettingsNames"] = await _userNameResolver.ResolveNamesAsync(new[]
                {
                    settings.Pause.PausedByUserId, settings.Pause.ResumedByUserId
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load the live outreach settings");
            }

            return View(model);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the cold outreach administration page");
            TempData["Error"] = "The cold outreach administration page could not be loaded. Please try again.";
            return RedirectToAction("Index", "Home");
        }
    }

    // POST /Admin/Outreach/ApproveSender
    [HttpPost("ApproveSender")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostApproveSender([FromBody] OutreachSenderApproveRequest request)
    {
        try
        {
            var result = await _senderService.ApproveAsync(request.BusinessId, request.SenderAccountId, UserId, IsSuperAdmin);
            return Json(new { success = result.Success, message = result.Success ? "Sender account approved. It is now Active." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to approve sender account {SenderAccountId} of business {BusinessId}",
                request?.SenderAccountId, request?.BusinessId);
            return Json(new { success = false, message = "The sender account could not be approved. Please try again." });
        }
    }

    // ================================================================== compliance policies (R32, task 14.4)

    // POST /Admin/Outreach/CreatePolicy
    [HttpPost("CreatePolicy")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostCreatePolicy([FromBody] OutreachPolicyCreateRequest request)
    {
        try
        {
            var market = request.MarketCode?.Trim().ToUpperInvariant();
            var result = await _policyService.CreateDraftAsync(request.BusinessId, market, request.DocumentRefs, request.Note, UserId, IsSuperAdmin);
            return Json(new
            {
                success = result.Success,
                message = result.Success ? $"Draft policy for {market} created. Nothing real is sent to this market until a policy is approved." : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create a compliance policy for business {BusinessId}", request?.BusinessId);
            return Json(new { success = false, message = "The policy could not be created. Please try again." });
        }
    }

    // POST /Admin/Outreach/UpdatePolicy
    [HttpPost("UpdatePolicy")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostUpdatePolicy([FromBody] OutreachPolicyUpdateRequest request)
    {
        try
        {
            var result = await _policyService.UpdateDraftAsync(request.BusinessId, request.PolicyId, request.DocumentRefs, request.Note, UserId, IsSuperAdmin);
            return Json(new { success = result.Success, message = result.Success ? "Draft policy saved." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update compliance policy {PolicyId}", request?.PolicyId);
            return Json(new { success = false, message = "The policy could not be saved. Please try again." });
        }
    }

    // POST /Admin/Outreach/ApprovePolicy
    [HttpPost("ApprovePolicy")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostApprovePolicy([FromBody] OutreachPolicyApproveRequest request)
    {
        try
        {
            var isConfirmed = request.IsLegalOpinionInPlace && request.IsPrivacyNoticePublished && request.IsInterestsAssessmentComplete;
            var result = await _policyService.ApproveAsync(request.BusinessId, request.PolicyId, isConfirmed, UserId, IsSuperAdmin);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? "Policy approved with your name and the time. Go-live item 1 is complete for the campaigns of this market; an earlier approved version is superseded."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to approve compliance policy {PolicyId}", request?.PolicyId);
            return Json(new { success = false, message = "The policy could not be approved. Please try again." });
        }
    }

    // POST /Admin/Outreach/SuspendPolicy
    [HttpPost("SuspendPolicy")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSuspendPolicy([FromBody] OutreachPolicyActionRequest request)
    {
        try
        {
            var result = await _policyService.SuspendAsync(request.BusinessId, request.PolicyId, UserId, IsSuperAdmin);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? "Policy suspended. Real emails to this market stop from the next dispatcher cycle; queued emails wait and are not cancelled."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to suspend compliance policy {PolicyId}", request?.PolicyId);
            return Json(new { success = false, message = "The policy could not be suspended. Please try again." });
        }
    }

    // POST /Admin/Outreach/SupersedePolicy
    [HttpPost("SupersedePolicy")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSupersedePolicy([FromBody] OutreachPolicyActionRequest request)
    {
        try
        {
            var result = await _policyService.SupersedeAsync(request.BusinessId, request.PolicyId, UserId, IsSuperAdmin);
            return Json(new { success = result.Success, message = result.Success ? "Policy retired (Superseded). It stays in the list for the record." : result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to supersede compliance policy {PolicyId}", request?.PolicyId);
            return Json(new { success = false, message = "The policy could not be retired. Please try again." });
        }
    }

    // ================================================================== live settings and platform pause (R36, task 14.5)

    // POST /Admin/Outreach/SaveSettings
    [HttpPost("SaveSettings")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveSettings([FromBody] OutreachSettingsSaveRequest request)
    {
        try
        {
            var values = request?.Values ?? new Dictionary<string, string?>();
            var result = await _settingsService.SaveAsync(values, UserId, IsSuperAdmin);
            if (!result.Success)
                return Json(new { success = false, message = "Nothing was saved. Correct these fields:", errors = result.Errors });

            return Json(new
            {
                success = true,
                message = result.ChangedCount == 0
                    ? "Nothing changed."
                    : $"{result.ChangedCount} setting(s) saved with your name and the time. They apply from the next dispatcher cycle, without a restart."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save the live outreach settings");
            return Json(new { success = false, message = "The settings could not be saved. Nothing was changed. Please try again." });
        }
    }

    // POST /Admin/Outreach/PauseSending
    [HttpPost("PauseSending")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostPauseSending([FromBody] OutreachPauseRequest request)
    {
        try
        {
            var result = await _settingsService.PauseAsync(request?.Reason, UserId, IsSuperAdmin);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? "All outreach sending is paused from the next dispatcher cycle. Nothing was cancelled: approved and queued emails wait until you resume."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to pause all outreach sending");
            return Json(new { success = false, message = "Sending could not be paused. Please try again." });
        }
    }

    // POST /Admin/Outreach/ResumeSending
    [HttpPost("ResumeSending")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostResumeSending([FromBody] OutreachPauseRequest request)
    {
        try
        {
            var result = await _settingsService.ResumeAsync(request?.Reason, UserId, IsSuperAdmin);
            return Json(new
            {
                success = result.Success,
                message = result.Success
                    ? "Outreach sending resumes from the next dispatcher cycle. Every other sending condition still applies."
                    : result.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resume outreach sending");
            return Json(new { success = false, message = "Sending could not be resumed. Please try again." });
        }
    }
}
