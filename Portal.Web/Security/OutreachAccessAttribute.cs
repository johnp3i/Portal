using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Security;

/// <summary>
/// Gates every cold outreach operator page and endpoint (R1.4, R1.6). Apply it together with
/// [ModuleAccess(PortalModules.Sales)], which covers the Sales access check (R1.7). The business
/// must pass the Plan_Gate and hold an enabled Business_Grant; a Super_Admin is not exempt, because
/// the gate is about the business, not the user. Ax* actions get a JSON failure, pages get the
/// "not available" view. Nothing executes when the gate fails.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class OutreachAccessAttribute : Attribute, IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var user = context.HttpContext.User;
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<OutreachAccessAttribute>>();

        var businessIdClaim = user.FindFirst("BusinessId");
        var hasBusiness = businessIdClaim != null && int.TryParse(businessIdClaim.Value, out var parsed) && parsed > 0;
        var businessId = hasBusiness ? int.Parse(businessIdClaim!.Value) : 0;

        var isEntitled = false;
        if (hasBusiness)
        {
            try
            {
                var gate = context.HttpContext.RequestServices.GetRequiredService<IOutreachGateService>();
                isEntitled = await gate.IsEntitledAsync(businessId);
            }
            catch (Exception ex)
            {
                // Fail closed: a gate that cannot be evaluated denies access.
                logger.LogError(ex, "Outreach gate could not be evaluated. BusinessId={BusinessId}", businessId);
            }
        }

        if (isEntitled)
            return;

        logger.LogWarning("Outreach access denied. UserId={UserId}, BusinessId={BusinessId}",
            user.FindFirstValue(ClaimTypes.NameIdentifier), businessId);

        var actionName = context.RouteData.Values["action"]?.ToString() ?? string.Empty;
        if (actionName.StartsWith("Ax", StringComparison.Ordinal))
        {
            // Same shape as every Ax* failure in the app, so the page's SweetAlert2 handler shows it.
            context.Result = new JsonResult(new { success = false, message = OutreachGateService.NotAvailableMessage });
            return;
        }

        context.Result = new ViewResult
        {
            ViewName = "~/Views/Shared/OutreachNotAvailable.cshtml",
            StatusCode = StatusCodes.Status403Forbidden
        };
    }
}
