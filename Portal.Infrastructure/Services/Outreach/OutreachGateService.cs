using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Plan_Gate plus Business_Grant for the cold outreach module (R1).</summary>
public interface IOutreachGateService
{
    /// <summary>
    /// True only when the business's plan includes cold_outreach (tenant-less check, safe for
    /// workers) and an enabled Business_Grant exists (R1.4, R1.5).
    /// </summary>
    Task<bool> IsEntitledAsync(int businessId);

    Task<BusinessEnhancedModule?> GetGrantAsync(int businessId);

    Task<List<BusinessEnhancedModule>> GetAllGrantsAsync();

    Task<ServiceResult> CreateGrantAsync(int businessId, string actorUserId, bool isSuperAdmin);

    Task<ServiceResult> RecordTermsAcceptanceAsync(int businessId, string actorUserId, bool isSuperAdmin);

    Task<ServiceResult> SetEnabledAsync(int businessId, bool isEnabled, string actorUserId, bool isSuperAdmin);

    Task<ServiceResult> SetPlatformSmtpAllowedAsync(int businessId, bool isAllowed, string actorUserId, bool isSuperAdmin);
}

/// <summary>
/// Gate and grant management. Every grant change is Super_Admin only (R1.12) and audited.
/// The controller also restricts these actions to the SuperAdmin role; the check here is the
/// second line of defence.
/// </summary>
public class OutreachGateService : IOutreachGateService
{
    public const string NotAvailableMessage = "Cold email outreach is not available for this business.";
    private const string ModuleKey = PortalModules.ColdOutreach;
    private const string AuditEntity = "BusinessGrant";

    private readonly IPlanCheckService _planCheckService;
    private readonly BusinessEnhancedModuleRepository _grantRepository;
    private readonly AuditEntryRepository _auditRepository;

    public OutreachGateService(
        IPlanCheckService planCheckService,
        BusinessEnhancedModuleRepository grantRepository,
        AuditEntryRepository auditRepository)
    {
        _planCheckService = planCheckService;
        _grantRepository = grantRepository;
        _auditRepository = auditRepository;
    }

    public async Task<bool> IsEntitledAsync(int businessId)
    {
        try
        {
            if (businessId <= 0)
                return false;

            var grant = await _grantRepository.GetAsync(businessId, ModuleKey);
            if (grant is not { IsEnabled: true })
                return false;

            return await _planCheckService.IsModuleInPlanAsync(businessId, ModuleKey);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<BusinessEnhancedModule?> GetGrantAsync(int businessId)
    {
        try
        {
            return await _grantRepository.GetAsync(businessId, ModuleKey);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<BusinessEnhancedModule>> GetAllGrantsAsync()
    {
        try
        {
            return await _grantRepository.GetAllForModuleAsync(ModuleKey);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> CreateGrantAsync(int businessId, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can grant this module.");

            var created = await _grantRepository.InsertGrantAsync(businessId, ModuleKey, actorUserId);
            if (!created)
                return ServiceResult.Fail("This business already has a grant for cold email outreach.");

            await AuditAsync(businessId, "GrantCreated", actorUserId, "Grant created, disabled, terms not accepted.");
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> RecordTermsAcceptanceAsync(int businessId, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can record terms acceptance.");

            if (!await _grantRepository.RecordTermsAcceptanceAsync(businessId, ModuleKey, actorUserId))
                return ServiceResult.Fail("No grant exists for this business.");

            await AuditAsync(businessId, "TermsAccepted", actorUserId, "Terms acceptance recorded.");
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> SetEnabledAsync(int businessId, bool isEnabled, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can enable or disable this module.");

            var grant = await _grantRepository.GetAsync(businessId, ModuleKey);
            if (grant == null)
                return ServiceResult.Fail("No grant exists for this business.");

            if (isEnabled && (grant.TermsAcceptedAtUtc == null || string.IsNullOrEmpty(grant.TermsAcceptedByUserId)))
                return ServiceResult.Fail("Terms acceptance must be recorded before the module can be enabled.");

            if (!await _grantRepository.SetEnabledAsync(businessId, ModuleKey, isEnabled))
                return ServiceResult.Fail("The grant could not be changed. Please reload and try again.");

            // Disabling: the dispatcher cancels unsent messages within one cycle (R1.13).
            await AuditAsync(businessId, isEnabled ? "GrantEnabled" : "GrantDisabled", actorUserId,
                $"IsEnabled {grant.IsEnabled} -> {isEnabled}.");
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> SetPlatformSmtpAllowedAsync(int businessId, bool isAllowed, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can change this setting.");

            if (!await _grantRepository.SetPlatformSmtpAllowedAsync(businessId, ModuleKey, isAllowed))
                return ServiceResult.Fail("No grant exists for this business.");

            await AuditAsync(businessId, "PlatformSmtpAllowedChanged", actorUserId, $"IsPlatformSmtpAllowed -> {isAllowed}.");
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private Task<int> AuditAsync(int businessId, string action, string actorUserId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            ActionType = action,
            ActedByUserId = actorUserId,
            Detail = detail
        });
}
