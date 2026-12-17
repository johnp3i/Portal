using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Notification;
using Portal.Infrastructure.Repositories.Notification;
using Portal.Infrastructure.Services;
using Portal.Infrastructure.Services.Notifications;
using Portal.Web.Models.Assistants;
using Portal.Web.Security;

namespace Portal.Web.Controllers;

[Authorize]
[ModuleAccess(PortalModules.DigitalAssistants)]
public class AssistantsController : Controller
{
    private readonly PortalDbContext _dbContext;
    private readonly ICurrentTenantService _tenantService;
    private readonly BusinessAssistantSettingRepository _settingRepository;
    private readonly NotificationOutboxRepository _outboxRepository;
    private readonly NotificationOptions _notificationOptions;
    private readonly Portal.Infrastructure.Services.Outreach.IOutreachGateService _outreachGate;
    private readonly Portal.Infrastructure.Services.Outreach.ColdOutreachAssistantService _coldOutreachAssistant;
    private readonly ILogger<AssistantsController> _logger;

    public AssistantsController(
        PortalDbContext dbContext,
        ICurrentTenantService tenantService,
        BusinessAssistantSettingRepository settingRepository,
        NotificationOutboxRepository outboxRepository,
        NotificationOptions notificationOptions,
        Portal.Infrastructure.Services.Outreach.IOutreachGateService outreachGate,
        Portal.Infrastructure.Services.Outreach.ColdOutreachAssistantService coldOutreachAssistant,
        ILogger<AssistantsController> logger)
    {
        _outreachGate = outreachGate;
        _coldOutreachAssistant = coldOutreachAssistant;
        _logger = logger;
        _dbContext = dbContext;
        _tenantService = tenantService;
        _settingRepository = settingRepository;
        _outboxRepository = outboxRepository;
        _notificationOptions = notificationOptions;
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        [FromServices] Portal.Infrastructure.Services.Outreach.ColdOutreachLimitsService coldOutreachLimits)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

            // Cold Outreach has its own gated card and controller (outreach spec task 11.3); it never
            // uses the generic card, which would default it to enabled for every business.
            var assistants = await _dbContext.AssistantTypes
                .AsNoTracking()
                .Where(a => a.Key != PortalModules.ColdOutreach)
                .OrderBy(a => a.Id)
                .ToListAsync();

            var settings = await _settingRepository.GetAllForBusinessAsync(businessId);
            var settingsByType = settings.ToDictionary(s => s.AssistantTypeId);

            // The Cold Outreach card is shown only to entitled businesses (R28.1); a failing check hides it.
            var isOutreachEntitled = false;
            try
            {
                isOutreachEntitled = await _outreachGate.IsEntitledAsync(businessId);
                if (isOutreachEntitled)
                {
                    ViewBag.ColdOutreach = await _coldOutreachAssistant.GetStatusAsync(businessId);
                    // Today's figures on the card (R28.10).
                    ViewBag.ColdOutreachOverview = await coldOutreachLimits.GetOverviewAsync(businessId, DateTime.UtcNow);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Cold Outreach assistant card could not be loaded for business {BusinessId}", businessId);
            }

            // The Cold Outreach Daily Report is for entitled businesses only (R37.1).
            if (!isOutreachEntitled)
                assistants = assistants.Where(a => a.Key != DigestAssistantKeys.ColdOutreachDailyReport).ToList();

            var model = new AssistantsIndexViewModel
            {
                Assistants = assistants.Select(a =>
                {
                    settingsByType.TryGetValue(a.Id, out var s);
                    // Classify the card shape:
                    //  - customer-facing  → working hours + footer (e.g. Thank-You)
                    //  - daily brief      → send-time only + recipient (no day-of-week, no figures)
                    //  - event alert      → recipient only, no schedule (e.g. New Payment Received)
                    //  - weekly digest    → day + time + recipient (+ figures for the snapshot)
                    var isDailyBrief = a.Key == DigestAssistantKeys.DailyBrief;
                    var isOutreachReport = a.Key == DigestAssistantKeys.ColdOutreachDailyReport;
                    var isVatReminder = a.Key == DigestAssistantKeys.VatPeriodDueReminder;
                    var isTaskMeetingReminder = a.Key == DigestAssistantKeys.TaskMeetingReminder;
                    var isEventAlert = !a.IsCustomerFacing && a.Key == NotificationProducer.NewPaymentKey;
                    // Scheduled = owner-facing on a clock (weekly digests, daily brief, VAT reminder), but NOT the event alert.
                    var isScheduled = !a.IsCustomerFacing && !isEventAlert;
                    return new AssistantCardViewModel
                    {
                        AssistantTypeId = a.Id,
                        Key = a.Key,
                        Name = a.Name,
                        Description = a.Description,
                        IsCustomerFacing = a.IsCustomerFacing,
                        // Defaults when no row exists: enabled, footer on, no working-hours restriction.
                        IsEnabled = s?.IsEnabled ?? true,
                        IsBrandingFooterEnabled = s?.IsBrandingFooterEnabled ?? true,
                        WorkingHoursStart = s?.WorkingHoursStart?.ToString("HH:mm"),
                        WorkingHoursEnd = s?.WorkingHoursEnd?.ToString("HH:mm"),
                        // Digest fields (defaults: Monday 08:00, owner recipient).
                        IsScheduledDigest = isScheduled,
                        IsDailyBrief = isDailyBrief,
                        IsOutreachReport = isOutreachReport,
                        IsEmptyReportSkipped = s?.IsEmptyReportSkipped ?? false,
                        IsEventAlert = isEventAlert,
                        IsVatReminder = isVatReminder,
                        VatNoticeLeadDays = s?.VatNoticeLeadDays ?? _notificationOptions.VatDeadlineNoticeDays,
                        IsTaskMeetingReminder = isTaskMeetingReminder,
                        TaskMeetingLookAheadDays = s?.TaskMeetingLookAheadDays ?? _notificationOptions.TaskMeetingDefaultLookAheadDays,
                        SendDayOfWeek = s?.SendDayOfWeek ?? 1,
                        SendTimeLocal = s?.SendTimeLocal?.ToString("HH:mm") ?? "08:00",
                        RecipientOverride = s?.RecipientOverride,
                        IsRecipientOwnerIncluded = s?.IsRecipientOwnerIncluded ?? true,
                        HasFigureSelection = a.Key == DigestAssistantKeys.WeeklyFinancialSnapshot,
                        IncludedFigures = string.IsNullOrWhiteSpace(s?.IncludedFiguresCsv)
                            ? new List<string>()
                            : s!.IncludedFiguresCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                    };
                }).ToList()
            };

            return View(model);
        }
        catch (Exception ex)
        {
            return View(new AssistantsIndexViewModel());
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostToggleAssistant([FromBody] ToggleAssistantRequest request)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

            var assistant = await _dbContext.AssistantTypes
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Key == request.AssistantKey && a.Key != PortalModules.ColdOutreach);
            if (assistant == null)
                return Json(new { success = false, message = "Assistant not found." });

            var existing = await _settingRepository.GetAsync(businessId, assistant.Id);

            var setting = new BusinessAssistantSetting
            {
                BusinessId = businessId,
                AssistantTypeId = assistant.Id,
                IsEnabled = request.Enabled,
                // Preserve ALL other settings (or apply defaults if this is the first write) —
                // the upsert writes every column, so a toggle must carry these forward or it
                // would NULL a configured digest schedule/recipient/figures (data-loss guard).
                IsBrandingFooterEnabled = existing?.IsBrandingFooterEnabled ?? true,
                WorkingHoursStart = existing?.WorkingHoursStart,
                WorkingHoursEnd = existing?.WorkingHoursEnd,
                SendDayOfWeek = existing?.SendDayOfWeek,
                SendTimeLocal = existing?.SendTimeLocal,
                RecipientOverride = existing?.RecipientOverride,
                IsRecipientOwnerIncluded = existing?.IsRecipientOwnerIncluded ?? true,
                IncludedFiguresCsv = existing?.IncludedFiguresCsv,
                VatNoticeLeadDays = existing?.VatNoticeLeadDays,
                TaskMeetingLookAheadDays = existing?.TaskMeetingLookAheadDays,
                IsEmptyReportSkipped = existing?.IsEmptyReportSkipped ?? false
            };

            await _settingRepository.UpsertAsync(setting);

            return Json(new { success = true, message = request.Enabled ? "Assistant enabled." : "Assistant disabled." });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = "Something went wrong. Please try again." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSaveAssistantSettings([FromBody] SaveAssistantSettingsRequest request)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

            var assistant = await _dbContext.AssistantTypes
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Key == request.AssistantKey && a.Key != PortalModules.ColdOutreach);
            if (assistant == null)
                return Json(new { success = false, message = "Assistant not found." });

            var existing = await _settingRepository.GetAsync(businessId, assistant.Id);

            // Start from existing (or defaults) and preserve everything not being changed — the
            // upsert writes all columns, so partial writes must carry the rest forward.
            var setting = new BusinessAssistantSetting
            {
                BusinessId = businessId,
                AssistantTypeId = assistant.Id,
                IsEnabled = existing?.IsEnabled ?? true,
                IsBrandingFooterEnabled = existing?.IsBrandingFooterEnabled ?? true,
                WorkingHoursStart = existing?.WorkingHoursStart,
                WorkingHoursEnd = existing?.WorkingHoursEnd,
                SendDayOfWeek = existing?.SendDayOfWeek,
                SendTimeLocal = existing?.SendTimeLocal,
                RecipientOverride = existing?.RecipientOverride,
                IsRecipientOwnerIncluded = existing?.IsRecipientOwnerIncluded ?? true,
                IncludedFiguresCsv = existing?.IncludedFiguresCsv,
                VatNoticeLeadDays = existing?.VatNoticeLeadDays,
                TaskMeetingLookAheadDays = existing?.TaskMeetingLookAheadDays,
                IsEmptyReportSkipped = existing?.IsEmptyReportSkipped ?? false
            };

            var isDailyBrief = assistant.Key == DigestAssistantKeys.DailyBrief;
            var isOutreachReport = assistant.Key == DigestAssistantKeys.ColdOutreachDailyReport;
            if (isOutreachReport && !await _outreachGate.IsEntitledAsync(businessId))
                return Json(new { success = false, message = "Assistant not found." });
            var isVatReminder = assistant.Key == DigestAssistantKeys.VatPeriodDueReminder;
            var isTaskMeetingReminder = assistant.Key == DigestAssistantKeys.TaskMeetingReminder;
            var isEventAlert = !assistant.IsCustomerFacing && assistant.Key == NotificationProducer.NewPaymentKey;

            if (assistant.IsCustomerFacing)
            {
                // Customer-facing assistant: working hours + branding footer.
                TimeOnly? start = null, end = null;
                if (!string.IsNullOrWhiteSpace(request.WorkingHoursStart) && !string.IsNullOrWhiteSpace(request.WorkingHoursEnd))
                {
                    if (!TimeOnly.TryParse(request.WorkingHoursStart, out var s) || !TimeOnly.TryParse(request.WorkingHoursEnd, out var e))
                        return Json(new { success = false, message = "Invalid working hours format." });
                    if (e <= s)
                        return Json(new { success = false, message = "End time must be after start time." });
                    start = s;
                    end = e;
                }
                setting.IsBrandingFooterEnabled = request.IsBrandingFooterEnabled;
                setting.WorkingHoursStart = start;
                setting.WorkingHoursEnd = end;
            }
            else
            {
                // Owner-facing assistants. Validate the recipient override (shared by all owner types).
                if (!string.IsNullOrWhiteSpace(request.RecipientOverride))
                {
                    var addresses = request.RecipientOverride
                        .Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim())
                        .Where(x => x.Length > 0);
                    foreach (var addr in addresses)
                    {
                        try { _ = new System.Net.Mail.MailAddress(addr); }
                        catch { return Json(new { success = false, message = $"Invalid email address: {addr}" }); }
                    }
                }
                setting.RecipientOverride = string.IsNullOrWhiteSpace(request.RecipientOverride) ? null : request.RecipientOverride.Trim();
                setting.IsRecipientOwnerIncluded = request.IsRecipientOwnerIncluded;

                if (isEventAlert)
                {
                    // Event alert (e.g. New Payment): recipient only — no schedule, no figures.
                    // (setting.SendDayOfWeek / SendTimeLocal / IncludedFiguresCsv carried forward unchanged.)
                }
                else
                {
                    // Scheduled owner assistant: parse the send time (shared by weekly + daily).
                    TimeOnly? sendTime = null;
                    if (!string.IsNullOrWhiteSpace(request.SendTimeLocal))
                    {
                        if (!TimeOnly.TryParse(request.SendTimeLocal, out var t))
                            return Json(new { success = false, message = "Invalid send time format." });
                        sendTime = t;
                    }
                    setting.SendTimeLocal = sendTime;

                    if (isDailyBrief)
                    {
                        // Daily: no day-of-week (ignored); no figures.
                        setting.SendDayOfWeek = null;
                    }
                    else if (isOutreachReport)
                    {
                        // Cold Outreach Daily Report (R37): daily, plus the "skip days with nothing to report" switch.
                        setting.SendDayOfWeek = null;
                        setting.IsEmptyReportSkipped = request.IsEmptyReportSkipped;
                    }
                    else if (isVatReminder)
                    {
                        // VAT reminder: daily-style (no day-of-week), plus a per-business notice lead time.
                        setting.SendDayOfWeek = null;
                        if (request.VatNoticeLeadDays.HasValue)
                        {
                            if (request.VatNoticeLeadDays.Value is < 1 or > 90)
                                return Json(new { success = false, message = "Notice lead time must be between 1 and 90 days." });
                            setting.VatNoticeLeadDays = request.VatNoticeLeadDays.Value;
                        }
                        else
                        {
                            // Empty ⇒ fall back to the global default.
                            setting.VatNoticeLeadDays = null;
                        }
                    }
                    else if (isTaskMeetingReminder)
                    {
                        // Task & Meeting reminder: daily-style (no day-of-week), plus a per-business look-ahead window.
                        setting.SendDayOfWeek = null;
                        if (request.TaskMeetingLookAheadDays.HasValue)
                        {
                            if (request.TaskMeetingLookAheadDays.Value is < 1 or > 30)
                                return Json(new { success = false, message = "Look-ahead window must be between 1 and 30 days." });
                            setting.TaskMeetingLookAheadDays = request.TaskMeetingLookAheadDays.Value;
                        }
                        else
                        {
                            // Empty ⇒ fall back to the global default.
                            setting.TaskMeetingLookAheadDays = null;
                        }
                    }
                    else
                    {
                        // Weekly digest: day-of-week required + optional figures.
                        if (request.SendDayOfWeek is < 0 or > 6)
                            return Json(new { success = false, message = "Invalid send day." });
                        setting.SendDayOfWeek = request.SendDayOfWeek;
                        setting.IncludedFiguresCsv = string.IsNullOrWhiteSpace(request.IncludedFiguresCsv) ? null : request.IncludedFiguresCsv.Trim();
                    }
                }
            }

            await _settingRepository.UpsertAsync(setting);

            return Json(new { success = true, message = "Settings saved." });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = "Something went wrong. Please try again." });
        }
    }

    /// <summary>
    /// "Send a test now" for the Cold Outreach Daily Report (outreach R37.7): yesterday's report to
    /// the saved recipients at once, marked as a test; the scheduled report is not affected.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSendOutreachReportTest(
        [FromServices] Portal.Infrastructure.Services.Notifications.ColdOutreachDailyReportComposer composer,
        [FromServices] Portal.Infrastructure.Services.Notifications.IDigestEnqueuer enqueuer)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;
            if (!await _outreachGate.IsEntitledAsync(businessId))
                return Json(new { success = false, message = "Assistant not found." });

            var assistant = await _dbContext.AssistantTypes.AsNoTracking()
                .FirstOrDefaultAsync(a => a.Key == DigestAssistantKeys.ColdOutreachDailyReport);
            if (assistant == null)
                return Json(new { success = false, message = "The Cold Outreach Daily Report is not installed yet (migration 242)." });

            var setting = await _settingRepository.GetAsync(businessId, assistant.Id);
            var messages = await composer.ComposeTestAsync(businessId, assistant.Id, setting, HttpContext.RequestAborted);
            if (messages.Count == 0)
                return Json(new { success = false, message = "There is no recipient to send to. Add an address in Send to, or check the owner's email." });

            var queued = 0;
            foreach (var message in messages)
                if (await enqueuer.EnqueueAsync(message))
                    queued++;

            return Json(new
            {
                success = true,
                message = $"A test report for yesterday was queued for {queued} recipient(s): {string.Join(", ", messages.Select(m => m.RecipientEmail))}. It arrives within a minute or two."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cold Outreach Daily Report test could not be sent");
            return Json(new { success = false, message = "The test report could not be sent. Please try again." });
        }
    }

    [HttpGet]
    public async Task<IActionResult> AxGetAssistantLog(string assistantKey, int page = 1)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

            var assistant = await _dbContext.AssistantTypes
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Key == assistantKey);
            if (assistant == null)
                return Json(new { success = false, message = "Assistant not found." });

            const int pageSize = 15;
            var rows = await _outboxRepository.GetByBusinessAndAssistantPagedAsync(businessId, assistant.Id, page, pageSize);

            // Emit timestamps as explicit ISO-8601 UTC (trailing 'Z') so the browser's
            // new Date(...).toLocaleString() converts them to the user's local timezone.
            // DateTimes read from the DB have Kind=Unspecified, which would otherwise serialize
            // without a 'Z' and be parsed as local time on the client (no conversion).
            static string? ToUtcIso(DateTime? value) =>
                value.HasValue
                    ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc).ToString("o")
                    : null;

            var items = rows.Select(r => new
            {
                recipient = r.RecipientEmail,
                subject = r.Subject,
                status = StatusName(r.OutboxMessageStatusTypeId),
                scheduledForUtc = ToUtcIso(r.ScheduledForUtc),
                sentAtUtc = ToUtcIso(r.SentAtUtc),
                createdAtUtc = ToUtcIso(r.CreatedAtUtc)
            });

            return Json(new { success = true, items, page });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = "Failed to load activity log." });
        }
    }

    private static string StatusName(int statusTypeId) => statusTypeId switch
    {
        OutboxMessageStatusTypes.Pending => "Pending",
        OutboxMessageStatusTypes.Sent => "Sent",
        OutboxMessageStatusTypes.Failed => "Failed",
        _ => "Pending"
    };
}
