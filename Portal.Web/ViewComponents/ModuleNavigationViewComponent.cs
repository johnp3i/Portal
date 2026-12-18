using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Services;

namespace Portal.Web.ViewComponents;

public class ModuleNavigationViewComponent : ViewComponent
{
    private readonly IPermissionService _permissionService;
    private readonly ICurrentTenantService _currentTenantService;
    private readonly IBusinessService _businessService;
    private readonly IPlanCheckService _planCheckService;

    private readonly Portal.Infrastructure.Services.Outreach.IOutreachGateService _outreachGate;
    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _cache;
    private readonly Portal.Infrastructure.Services.Outreach.OutreachNavigationService _outreachNavigation;
    private readonly ILogger<ModuleNavigationViewComponent> _logger;

    public ModuleNavigationViewComponent(
        IPermissionService permissionService,
        ICurrentTenantService currentTenantService,
        IBusinessService businessService,
        IPlanCheckService planCheckService,
        Portal.Infrastructure.Services.Outreach.IOutreachGateService outreachGate,
        Microsoft.Extensions.Caching.Memory.IMemoryCache cache,
        Portal.Infrastructure.Services.Outreach.OutreachNavigationService outreachNavigation,
        ILogger<ModuleNavigationViewComponent> logger)
    {
        _outreachNavigation = outreachNavigation;
        _outreachGate = outreachGate;
        _cache = cache;
        _logger = logger;
        _permissionService = permissionService;
        _currentTenantService = currentTenantService;
        _businessService = businessService;
        _planCheckService = planCheckService;
    }

    public async Task<IViewComponentResult> InvokeAsync()
    {
        var userId = UserClaimsPrincipal.FindFirstValue(ClaimTypes.NameIdentifier);
        var isSuperAdmin = UserClaimsPrincipal.IsInRole("SuperAdmin");
        var demoInvitationIdClaim = UserClaimsPrincipal.FindFirstValue("DemoInvitationId");

        Dictionary<string, string> permissions;

        if (isSuperAdmin)
        {
            // SuperAdmin sees everything
            permissions = PortalModules.All.ToDictionary(m => m, _ => AccessLevels.Full);
        }
        else if (!string.IsNullOrEmpty(demoInvitationIdClaim) && int.TryParse(demoInvitationIdClaim, out var invitationId))
        {
            // Demo session — load permissions from DemoInvitationPermission
            permissions = await _permissionService.GetDemoPermissionsAsync(invitationId);
        }
        else if (!string.IsNullOrEmpty(userId))
        {
            // Check if user is the business owner
            var isOwner = await _planCheckService.IsOwnerAsync(userId);

            if (isOwner)
            {
                // Owner sees all modules included in their plan with full access
                var planModules = await _planCheckService.GetPlanModulesAsync();
                permissions = planModules.ToDictionary(m => m, _ => AccessLevels.Full);
            }
            else
            {
                // Team members see only explicitly granted modules
                permissions = await _permissionService.GetAllAccessLevelsAsync(userId);
            }
        }
        else
        {
            permissions = new Dictionary<string, string>();
        }

        // Z-Report feature flag
        var businessId = _currentTenantService.CurrentBusinessId;
        if (businessId > 0)
        {
            var profile = await _businessService.GetBusinessProfileAsync(businessId);
            ViewData["IsZReportEnabled"] = profile?.IsZReportEnabled ?? false;
        }
        else
        {
            ViewData["IsZReportEnabled"] = false;
        }

        // Email log entry (R35.2): only for a business that passes the outreach gate. Cached for
        // 60 seconds so the menu does not query the grant and plan on every page; the pages
        // themselves are always gated without a cache.
        var isOutreachEnabled = businessId > 0 && await IsOutreachEntitledCachedAsync(businessId);
        ViewData["IsOutreachEmailEnabled"] = isOutreachEnabled;

        // Counts on Review emails and Delivery Problems (mockup tab 15, A1). Read live so they change
        // as soon as an email is approved or reconciled; a failure only hides the numbers.
        if (isOutreachEnabled)
        {
            try
            {
                ViewData["OutreachNavCounts"] = await _outreachNavigation.GetCountsAsync(businessId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Outreach menu counts could not be read for business {BusinessId}", businessId);
            }
        }

        return View(permissions);
    }

    private async Task<bool> IsOutreachEntitledCachedAsync(int businessId)
    {
        try
        {
            return await _cache.GetOrCreateAsync($"outreach-entitled:{businessId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(60);
                return await _outreachGate.IsEntitledAsync(businessId);
            });
        }
        catch (Exception ex)
        {
            // The menu must still render; the entry is simply hidden.
            _logger.LogWarning(ex, "Outreach entitlement for the menu could not be read for business {BusinessId}", businessId);
            return false;
        }
    }
}
