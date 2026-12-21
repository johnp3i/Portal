using System.Text;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Models.Sales;
using Portal.Infrastructure.Services.Sales;
using Portal.Web.Security;

namespace Portal.Web.Controllers;

/// <summary>
/// Prospects & Campaigns — a complementary sub-area under Opportunities that replaces the
/// prospecting Excel. A Prospect is NOT a Sales Contact; it only enters the pipeline through
/// Convert-to-Lead. Gated by the Sales module, same as the rest of Opportunities.
/// </summary>
[Authorize]
[ModuleAccess(PortalModules.Sales)]
public class ProspectingController : Controller
{
    private readonly IProspectCampaignService _campaignService;
    private readonly IProspectService _prospectService;
    private readonly IProspectActivityLogService _activityLogService;
    private readonly IProspectSelfEvaluationService _selfEvaluationService;
    private readonly IActivityTypeLookupService _activityTypeLookup;
    private readonly IProspectImportService _importService;
    private readonly ISalesProductService _productService;
    private readonly Portal.Infrastructure.Services.Outreach.IOutreachGateService _outreachGate;
    private readonly ILogger<ProspectingController> _logger;

    /// <summary>True when the business may use cold email outreach; hides the outreach links otherwise (R1.6).</summary>
    private async Task<bool> IsOutreachEntitledAsync()
    {
        try
        {
            var claim = User.FindFirstValue("BusinessId");
            return int.TryParse(claim, out var businessId) && await _outreachGate.IsEntitledAsync(businessId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Outreach entitlement could not be checked; outreach links are hidden.");
            return false;
        }
    }

    public ProspectingController(
        IProspectCampaignService campaignService,
        IProspectService prospectService,
        IProspectActivityLogService activityLogService,
        IProspectSelfEvaluationService selfEvaluationService,
        IActivityTypeLookupService activityTypeLookup,
        IProspectImportService importService,
        ISalesProductService productService,
        Portal.Infrastructure.Services.Outreach.IOutreachGateService outreachGate,
        ILogger<ProspectingController> logger)
    {
        _outreachGate = outreachGate;
        _campaignService = campaignService;
        _prospectService = prospectService;
        _activityLogService = activityLogService;
        _selfEvaluationService = selfEvaluationService;
        _activityTypeLookup = activityTypeLookup;
        _importService = importService;
        _productService = productService;
        _logger = logger;
    }

    // Fixed page size for the activity log, consistent with other list views.
    private const int ActivityPageSize = 15;

    // Maps the quick-period chip name to an inclusive [from, to] date range (business-local "today"
    // is approximated with UtcNow.Date, consistent with how other brief/period features compute it).
    private static (DateOnly? From, DateOnly? To) ResolvePeriod(string? period)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        switch ((period ?? "last_7").Trim().ToLowerInvariant())
        {
            case "today": return (today, today);
            case "yesterday": var y = today.AddDays(-1); return (y, y);
            case "this_week":
                // Week starting Monday.
                var dow = (int)today.DayOfWeek; // Sun=0..Sat=6
                var daysFromMonday = (dow + 6) % 7;
                return (today.AddDays(-daysFromMonday), today);
            case "last_7": return (today.AddDays(-6), today);
            case "this_month": return (new DateOnly(today.Year, today.Month, 1), today);
            case "all": return (null, null);
            // Default to the last 7 days (matches the page's default chip).
            default: return (today.AddDays(-6), today);
        }
    }

    // Builds the activity filter from the raw query parameters, shared by the list endpoint and the
    // CSV export so both apply identical filtering. Explicit dates win over the quick-period chip.
    private ProspectActivityFilter BuildActivityFilter(
        int? campaignId, byte? activityType, byte? sentiment, string? city, string? search,
        string? period, DateTime? dateFrom, DateTime? dateTo)
    {
        DateOnly? from, to;
        if (dateFrom.HasValue || dateTo.HasValue)
        {
            from = dateFrom.HasValue ? DateOnly.FromDateTime(dateFrom.Value) : null;
            to = dateTo.HasValue ? DateOnly.FromDateTime(dateTo.Value) : null;
        }
        else
        {
            (from, to) = ResolvePeriod(period);
        }

        return new ProspectActivityFilter
        {
            CampaignId = campaignId,
            ActivityType = activityType,
            Sentiment = sentiment,
            City = string.IsNullOrWhiteSpace(city) ? null : city,
            Search = string.IsNullOrWhiteSpace(search) ? null : search,
            DateFrom = from,
            DateTo = to
        };
    }

    // ═══════════════════════════════════════════════════════════
    // PAGE ACTIONS
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// Smart landing for the sidebar "Prospecting" link. Working a campaign's prospect list is
    /// the daily action, so if there's exactly one active campaign we jump straight to its list;
    /// with zero or several active campaigns we show the campaigns list to pick.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Go()
    {
        var campaigns = await _campaignService.GetCampaignsAsync();
        var active = campaigns.Where(c => c.Status == 2).ToList(); // 2 = Active

        if (active.Count == 1)
            return RedirectToAction(nameof(Prospects), new { campaignId = active[0].Id });

        return RedirectToAction(nameof(Campaigns));
    }

    [HttpGet]
    public async Task<IActionResult> Campaigns(
        [FromServices] Portal.Infrastructure.Services.Outreach.OutreachNavigationService outreachNavigation,
        [FromServices] Portal.Infrastructure.Services.Outreach.OutreachMarketService marketService,
        [FromServices] Portal.Infrastructure.Services.UserNameResolver userNameResolver)
    {
        var campaigns = await _campaignService.GetCampaignsAsync();
        ViewBag.CurrentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        ViewBag.Products = await _productService.GetActiveProductsAsync();

        // The market list for the campaign form and the marketer names for the table. Either one
        // failing must not hide the campaigns themselves.
        try
        {
            ViewBag.Markets = await marketService.GetAllAsync();
            ViewBag.MarketerNames = await userNameResolver.ResolveNamesAsync(campaigns.Select(campaign => campaign.OwnerUserId));
            ViewBag.BusinessUsers = await userNameResolver.GetActiveUsersAsync();
            ViewBag.IsMarketerAdmin = User.IsInRole("SuperAdmin")
                || await userNameResolver.IsBusinessOwnerAsync(User.FindFirstValue(ClaimTypes.NameIdentifier));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Markets or marketer names could not be loaded for the Campaigns page.");
        }
        var isOutreachEntitled = await IsOutreachEntitledAsync();
        ViewBag.IsOutreachEntitled = isOutreachEntitled;

        // The count badge on "Review emails" per email campaign (mockup tab 15, A1). Shares the
        // per-request result with the menu; a failure only hides the numbers.
        var reviewCounts = new Dictionary<int, int>();
        if (isOutreachEntitled && int.TryParse(User.FindFirstValue("BusinessId"), out var businessId))
        {
            try
            {
                reviewCounts = (await outreachNavigation.GetCountsAsync(businessId)).Campaigns
                    .ToDictionary(campaign => campaign.CampaignId, campaign => campaign.Total);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Outreach review counts could not be read for the Campaigns page.");
            }
        }
        ViewBag.ReviewCounts = reviewCounts;
        return View(campaigns);
    }

    [HttpGet]
    public async Task<IActionResult> CampaignDashboard(int id,
        [FromServices] Portal.Infrastructure.Services.Outreach.CampaignOutreachService outreachCampaignService,
        [FromServices] Portal.Infrastructure.Services.Outreach.OutreachReportService reportService,
        [FromServices] Portal.Infrastructure.Services.UserNameResolver userNameResolver,
        int notesPage = 1)
    {
        var dashboard = await _campaignService.GetDashboardAsync(id);
        if (dashboard == null)
            return NotFound();

        ViewBag.Products = await _productService.GetActiveProductsAsync();

        // Email results and campaign notes (task 23.3, mockup tab 16 A): email campaigns of an
        // entitled business only. A failure here hides the cards, never the Overview page.
        if (await IsOutreachEntitledAsync() && int.TryParse(User.FindFirstValue("BusinessId"), out var businessId))
        {
            try
            {
                var campaign = await outreachCampaignService.GetCampaignAsync(businessId, id);
                if (campaign is { OutreachChannel: Portal.Infrastructure.Entities.Outreach.OutreachChannel.Email })
                {
                    var reportDate = DateOnly.FromDateTime(DateTime.UtcNow);
                    var results = await reportService.GetCampaignResultsAsync(businessId, id, Math.Max(notesPage, 1), reportDate);
                    ViewBag.EmailResults = new Portal.Web.Models.Outreach.CampaignEmailResultsViewModel
                    {
                        CampaignId = id,
                        CampaignName = campaign.Name,
                        ReportDate = reportDate,
                        Results = results,
                        UserNames = await userNameResolver.ResolveNamesAsync(results.Notes.Select(note => note.CreatedByUserId))
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Email results could not be loaded for campaign {CampaignId}", id);
            }
        }

        return View(dashboard);
    }

    [HttpGet]
    public async Task<IActionResult> Prospects(int campaignId)
    {
        var dashboard = await _campaignService.GetDashboardAsync(campaignId);
        if (dashboard == null)
            return NotFound();

        return View(dashboard);
    }

    [HttpGet]
    public async Task<IActionResult> ProspectDetail(int id)
    {
        var detail = await _prospectService.GetProspectDetailAsync(id);
        if (detail == null)
            return NotFound();

        // Which of this prospect's activities already have THIS user's private reflection, so the
        // timeline can render the correct "Evaluate" vs "View Reflection" label + the lock indicator
        // on first paint (author-scoped; never reveals another user's reflections).
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var evaluatedIds = new HashSet<int>();
        if (!string.IsNullOrEmpty(userId) && detail.Activities.Count > 0)
        {
            evaluatedIds = await _selfEvaluationService.GetEvaluatedActivityIdsAsync(
                detail.Activities.Select(a => a.Id), userId);
        }
        ViewBag.EvaluatedActivityIds = evaluatedIds;

        // Activity types for the Add/Edit Activity dropdown — data-driven so new types added to
        // [sales].[ActivityType] appear without a code change.
        ViewBag.ActivityTypes = await _activityTypeLookup.GetAllAsync(activeOnly: true);

        return View(detail);
    }

    [HttpGet]
    public async Task<IActionResult> Import(int campaignId,
        [FromServices] Portal.Infrastructure.Services.Outreach.OutreachMarketService marketService)
    {
        var dashboard = await _campaignService.GetDashboardAsync(campaignId);
        if (dashboard == null)
            return NotFound();

        // The market choices of the research-prompt helper; without them it still offers "Other".
        try
        {
            ViewBag.Markets = await marketService.GetActiveAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Markets could not be loaded for the import page.");
        }

        return View(dashboard);
    }

    /// <summary>
    /// Prospect Activity log — "what did we do" across prospecting, overall or for one campaign.
    /// Read-only. The AJAX endpoint feeds the table/summary; this action renders the shell and
    /// supplies the campaign dropdown + city options for the filters.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Activity(int? campaignId)
    {
        var campaigns = await _campaignService.GetCampaignsAsync();
        var cities = await _activityLogService.GetCitiesAsync(campaignId);

        ViewBag.Campaigns = campaigns;
        ViewBag.SelectedCampaignId = campaignId;
        ViewBag.Cities = cities;
        // Activity types for the filter dropdown — data-driven from [sales].[ActivityType].
        ViewBag.ActivityTypes = await _activityTypeLookup.GetAllAsync(activeOnly: false);
        return View();
    }

    /// <summary>
    /// My Development — a PRIVATE, author-only personal-learning dashboard (Call Reflection module).
    /// Shows the current user's own reflection trends, recent lessons, review queue and practice
    /// focus. Separate from the commercial sales/pipeline views; never a team ranking. The AJAX
    /// endpoint supplies the data; this renders the shell.
    /// </summary>
    [HttpGet]
    public IActionResult MyDevelopment()
    {
        return View();
    }

    // ═══════════════════════════════════════════════════════════
    // CAMPAIGN AJAX ENDPOINTS
    // ═══════════════════════════════════════════════════════════

    /// <summary>Paged, filtered prospect activity log + period summary (read-only, tenant-scoped).</summary>
    [HttpGet]
    public async Task<IActionResult> AxGetProspectActivity(
        int? campaignId, byte? activityType, byte? sentiment, string? city, string? search,
        string? period, DateTime? dateFrom, DateTime? dateTo, int page = 1)
    {
        try
        {
            var filter = BuildActivityFilter(campaignId, activityType, sentiment, city, search, period, dateFrom, dateTo);
            var result = await _activityLogService.GetAsync(filter, page, ActivityPageSize);

            return Json(new
            {
                success = true,
                data = result.Items,
                summary = result.Summary,
                pagination = new { result.CurrentPage, result.PageSize, result.TotalCount, result.TotalPages }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load prospect activity log");
            return Json(new { success = false, message = "Could not load prospect activity." });
        }
    }

    /// <summary>Distinct prospect cities for the activity-log City filter (optional campaign scope).</summary>
    [HttpGet]
    public async Task<IActionResult> AxGetProspectActivityCities(int? campaignId)
    {
        try
        {
            var cities = await _activityLogService.GetCitiesAsync(campaignId);
            return Json(new { success = true, data = cities });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load prospect activity cities");
            return Json(new { success = false, message = "Could not load cities." });
        }
    }

    /// <summary>
    /// CSV export of the CURRENT filtered activity set (all matching rows, not just a page).
    /// PRIVACY: the next-action contact name, phone and email are intentionally excluded — the CSV
    /// mirrors the on-screen rule and only indicates whether a contact/phone/email is on file.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> ExportProspectActivityCsv(
        int? campaignId, byte? activityType, byte? sentiment, string? city, string? search,
        string? period, DateTime? dateFrom, DateTime? dateTo)
    {
        try
        {
            var filter = BuildActivityFilter(campaignId, activityType, sentiment, city, search, period, dateFrom, dateTo);
            var items = await _activityLogService.GetAllForExportAsync(filter);

            static string Esc(string? v) => "\"" + (v ?? string.Empty).Replace("\"", "\"\"") + "\"";

            var csv = new StringBuilder();
            csv.AppendLine("Occurred,Prospect,City,Segment,Campaign,Type,Outcome,Signal,Follow-up,Next action,Next action date,Next action time,Has contact,Has phone,Has email,By");
            foreach (var a in items)
            {
                var occurred = a.OccurredAtUtc.ToString("yyyy-MM-dd HH:mm");
                var naDate = a.NextActionDate?.ToString("yyyy-MM-dd") ?? string.Empty;
                var naTime = a.NextActionTime?.ToString("HH:mm") ?? string.Empty;
                csv.AppendLine(string.Join(",",
                    Esc(occurred),
                    Esc(a.ProspectName),
                    Esc(a.City),
                    Esc(a.Segment),
                    Esc(a.CampaignName),
                    Esc(a.ActivityTypeName),
                    Esc(a.Outcome),
                    Esc(a.SentimentName),
                    Esc(a.IsFollowUp ? "Yes" : "No"),
                    Esc(a.NextAction),
                    Esc(naDate),
                    Esc(naTime),
                    Esc(a.HasNextActionContact ? "Yes" : "No"),
                    Esc(a.HasNextActionPhone ? "Yes" : "No"),
                    Esc(a.HasNextActionEmail ? "Yes" : "No"),
                    Esc(a.PerformedByName)));
            }

            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
            return File(bytes, "text/csv", $"prospect-activity-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export prospect activity CSV");
            return StatusCode(500, "Could not export prospect activity.");
        }
    }

    [HttpGet]
    public async Task<IActionResult> AxGetCampaignFunnel(int campaignId)
    {
        try
        {
            var funnel = await _campaignService.GetFunnelAsync(campaignId);
            return Json(new { success = true, data = funnel });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load campaign funnel {CampaignId}", campaignId);
            return Json(new { success = false, message = "Could not load the funnel." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostCreateCampaign([FromBody] CreateProspectCampaignRequest request)
    {
        try
        {
            var result = await _campaignService.CreateCampaignAsync(request, User.FindFirstValue(ClaimTypes.NameIdentifier));
            return Json(new { success = result.Success, message = result.Message, id = result.Id });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create prospect campaign");
            return Json(new { success = false, message = "Something went wrong creating the campaign." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostUpdateCampaign([FromBody] UpdateProspectCampaignRequest request)
    {
        try
        {
            var result = await _campaignService.UpdateCampaignAsync(request, User.FindFirstValue(ClaimTypes.NameIdentifier), User.IsInRole("SuperAdmin"));
            return Json(new { success = result.Success, message = result.Message, id = result.Id });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update prospect campaign {Id}", request.Id);
            return Json(new { success = false, message = "Something went wrong updating the campaign." });
        }
    }

    // ═══════════════════════════════════════════════════════════
    // PROSPECT AJAX ENDPOINTS
    // ═══════════════════════════════════════════════════════════

    [HttpGet]
    public async Task<IActionResult> AxGetProspects(
        int campaignId, string? priority, byte? status, string? segment, string? nextAction, int page = 1, int pageSize = 15)
    {
        try
        {
            var paged = await _prospectService.GetProspectsPagedAsync(
                campaignId, priority, status, segment, nextAction, page, pageSize);
            return Json(new
            {
                success = true,
                data = paged.Items,
                pagination = new { paged.CurrentPage, paged.PageSize, paged.TotalCount, paged.TotalPages }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load prospects for campaign {CampaignId}", campaignId);
            return Json(new { success = false, message = "Could not load prospects." });
        }
    }

    [HttpGet]
    public async Task<IActionResult> AxGetProspectDetail(int id)
    {
        try
        {
            var detail = await _prospectService.GetProspectDetailAsync(id);
            if (detail == null)
                return Json(new { success = false, message = "Prospect not found." });

            return Json(new { success = true, data = detail });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load prospect {Id}", id);
            return Json(new { success = false, message = "Could not load the prospect." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostCreateProspect([FromBody] CreateProspectRequest request)
    {
        try
        {
            var result = await _prospectService.CreateProspectAsync(request);
            return Json(new { success = result.Success, message = result.Message, id = result.Id });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create prospect");
            return Json(new { success = false, message = "Something went wrong creating the prospect." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostUpdateProspect([FromBody] UpdateProspectRequest request)
    {
        try
        {
            var result = await _prospectService.UpdateProspectAsync(request);
            return Json(new { success = result.Success, message = result.Message, id = result.Id });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update prospect {Id}", request.Id);
            return Json(new { success = false, message = "Something went wrong updating the prospect." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostUpdateProspectStatus(int prospectId, byte status)
    {
        try
        {
            var result = await _prospectService.UpdateStatusAsync(prospectId, status);
            return Json(new { success = result.Success, message = result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update status for prospect {Id}", prospectId);
            return Json(new { success = false, message = "Something went wrong updating the status." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostAddActivity([FromBody] AddProspectActivityRequest request)
    {
        try
        {
            var result = await _prospectService.AddActivityAsync(request);
            return Json(new { success = result.Success, message = result.Message, id = result.Id });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add activity to prospect {Id}", request.ProspectId);
            return Json(new { success = false, message = "Something went wrong recording the activity." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostUpdateActivity([FromBody] UpdateProspectActivityRequest request)
    {
        try
        {
            var result = await _prospectService.UpdateActivityAsync(request);
            return Json(new { success = result.Success, message = result.Message, id = result.Id });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update activity {Id}", request.Id);
            return Json(new { success = false, message = "Something went wrong updating the activity." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostConvertToLead([FromBody] ConvertProspectRequest request)
    {
        try
        {
            var result = await _prospectService.ConvertToLeadAsync(request);
            return Json(new { success = result.Success, message = result.Message, id = result.Id });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to convert prospect {Id} to lead", request.ProspectId);
            return Json(new { success = false, message = "Conversion failed. No contact or lead was created." });
        }
    }

    // ═══════════════════════════════════════════════════════════
    // IMPORT AJAX ENDPOINTS
    // Stateless preview/confirm: the file is re-parsed on confirm so the client
    // never dictates the imported rows.
    // ═══════════════════════════════════════════════════════════

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostImportPreview(IFormFile file, int campaignId)
    {
        try
        {
            if (file == null || file.Length == 0)
                return Json(new { success = false, message = "Please select a file to upload." });

            using var stream = file.OpenReadStream();
            var result = await _importService.ParseAndPreviewAsync(stream, file.FileName, campaignId);

            if (!result.Success)
                return Json(new { success = false, message = result.Message });

            return Json(new { success = true, data = result.Data });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to preview prospect import for campaign {CampaignId}", campaignId);
            return Json(new { success = false, message = "Could not read the file. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostImportConfirm(IFormFile file, int campaignId)
    {
        try
        {
            if (file == null || file.Length == 0)
                return Json(new { success = false, message = "Please select a file to upload." });

            // Re-parse the file server-side to build an authoritative preview, then import.
            using var stream = file.OpenReadStream();
            var previewResult = await _importService.ParseAndPreviewAsync(stream, file.FileName, campaignId);
            if (!previewResult.Success || previewResult.Data == null)
                return Json(new { success = false, message = previewResult.Message ?? "Could not read the file." });

            var result = await _importService.ConfirmImportAsync(previewResult.Data);
            if (!result.Success)
                return Json(new { success = false, message = result.Message });

            return Json(new { success = true, message = "Import complete.", data = result.Data });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to confirm prospect import for campaign {CampaignId}", campaignId);
            return Json(new { success = false, message = "Import failed. No prospects were changed. Please try again." });
        }
    }

    /// <summary>Downloads a blank .xlsx template (correct sheet, headers, and example rows).</summary>
    [HttpGet]
    public IActionResult AxGetTemplate()
    {
        var bytes = _importService.GenerateTemplate();
        return File(bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "Prospects-Import-Template.xlsx");
    }

    // ═══════════════════════════════════════════════════════════
    // CALL REFLECTION / SELF-EVALUATION AJAX ENDPOINTS
    // Private, author-only personal-development layer on prospect activities. These endpoints never
    // touch commercial data (status, scores, conversion). The evaluator is the authenticated user.
    // ═══════════════════════════════════════════════════════════

    /// <summary>The current user's private reflection for an activity (null data if none yet).</summary>
    [HttpGet]
    public async Task<IActionResult> AxGetSelfEvaluation(int activityId)
    {
        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId))
                return Json(new { success = false, message = "Not authenticated." });

            var result = await _selfEvaluationService.GetForActivityAsync(activityId, userId);
            return Json(new { success = result.Success, message = result.Message, data = result.Data });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load self-evaluation for activity {ActivityId}", activityId);
            return Json(new { success = false, message = "Could not load the reflection." });
        }
    }

    /// <summary>Creates or updates the current user's private reflection for an activity.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveSelfEvaluation([FromBody] SaveSelfEvaluationRequest request)
    {
        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId))
                return Json(new { success = false, message = "Not authenticated." });

            var result = await _selfEvaluationService.SaveAsync(request, userId);
            return Json(new { success = result.Success, message = result.Message, data = result.Data });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save self-evaluation for activity {ActivityId}", request.ProspectActivityId);
            return Json(new { success = false, message = "Something went wrong saving the reflection." });
        }
    }

    /// <summary>Deletes the current user's private reflection for an activity.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostDeleteSelfEvaluation([FromBody] DeleteSelfEvaluationRequest request)
    {
        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId))
                return Json(new { success = false, message = "Not authenticated." });

            var result = await _selfEvaluationService.DeleteAsync(request.ProspectActivityId, userId);
            return Json(new { success = result.Success, message = result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete self-evaluation for activity {ActivityId}", request.ProspectActivityId);
            return Json(new { success = false, message = "Something went wrong deleting the reflection." });
        }
    }

    /// <summary>Private My Development dashboard data for the current user over a date window.</summary>
    [HttpGet]
    public async Task<IActionResult> AxGetMyDevelopment(string? period, DateTime? dateFrom, DateTime? dateTo)
    {
        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId))
                return Json(new { success = false, message = "Not authenticated." });

            // Resolve the window: explicit dates win, otherwise the quick-period chip (default 30 days).
            DateOnly fromDay, toDay;
            if (dateFrom.HasValue || dateTo.HasValue)
            {
                fromDay = dateFrom.HasValue ? DateOnly.FromDateTime(dateFrom.Value) : DateOnly.FromDateTime(DateTime.UtcNow.Date).AddDays(-29);
                toDay = dateTo.HasValue ? DateOnly.FromDateTime(dateTo.Value) : DateOnly.FromDateTime(DateTime.UtcNow.Date);
            }
            else
            {
                var (f, t) = ResolveDevelopmentPeriod(period);
                fromDay = f;
                toDay = t;
            }

            // Inclusive day range -> half-open UTC window [from 00:00, dayAfterTo 00:00).
            var fromUtc = fromDay.ToDateTime(TimeOnly.MinValue);
            var toUtc = toDay.AddDays(1).ToDateTime(TimeOnly.MinValue);

            var data = await _selfEvaluationService.GetMyDevelopmentAsync(userId, fromUtc, toUtc);
            return Json(new { success = true, data });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load My Development dashboard");
            return Json(new { success = false, message = "Could not load your development data." });
        }
    }

    /// <summary>Sets or clears the current user's standing practice focus.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSavePracticeFocus([FromBody] SavePracticeFocusRequest request)
    {
        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId))
                return Json(new { success = false, message = "Not authenticated." });

            var result = await _selfEvaluationService.SavePracticeFocusAsync(userId, request.Focus);
            return Json(new { success = result.Success, message = result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save practice focus");
            return Json(new { success = false, message = "Something went wrong saving your focus." });
        }
    }

    // Quick-period resolver for the My Development window. Defaults to the last 30 days (the
    // dashboard's default chip). Distinct from the activity log's ResolvePeriod (different defaults).
    private static (DateOnly From, DateOnly To) ResolveDevelopmentPeriod(string? period)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        switch ((period ?? "last_30").Trim().ToLowerInvariant())
        {
            case "last_7": return (today.AddDays(-6), today);
            case "this_quarter":
                var qStartMonth = ((today.Month - 1) / 3) * 3 + 1;
                return (new DateOnly(today.Year, qStartMonth, 1), today);
            case "all": return (new DateOnly(2000, 1, 1), today);
            case "last_30":
            default: return (today.AddDays(-29), today);
        }
    }
}
