using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Plan_Gate plus Business_Grant for the cold outreach email module (R1).</summary>
public interface IOutreachGateService
{
    /// <summary>
    /// True only when the business's plan includes cold_outreach (tenant-less check, safe for
    /// workers) and an enabled row exists in [outreach].[BusinessEnhancedModule] (R1.4, R1.5).
    /// </summary>
    Task<bool> IsEntitledAsync(int businessId);

    Task<BusinessEnhancedModule?> GetGrantAsync(int businessId);

    Task<List<BusinessEnhancedModule>> GetAllGrantsAsync();
}

/// <summary>
/// Read-only gate. Business_Grants are records in [outreach].[BusinessEnhancedModule] that the
/// founder maintains directly in the database; the Portal has no screen or code path that creates
/// or changes them (founder decision, R1.8). Nothing here names a particular business. The
/// dispatcher reacts to a changed row within one cycle: a disabled or missing grant cancels the
/// business's unsent mail (R1.13), and a withdrawn platform host pauses its senders on that host
/// (R1.16).
/// </summary>
public class OutreachGateService : IOutreachGateService
{
    public const string NotAvailableMessage = "Cold email outreach is not available for this business.";
    public const string PlatformHostWithdrawnReason = "Platform mail host no longer allowed";
    private const string ModuleKey = PortalModules.ColdOutreach;

    private readonly IPlanCheckService _planCheckService;
    private readonly BusinessEnhancedModuleRepository _grantRepository;

    public OutreachGateService(IPlanCheckService planCheckService, BusinessEnhancedModuleRepository grantRepository)
    {
        _planCheckService = planCheckService;
        _grantRepository = grantRepository;
    }

    public async Task<bool> IsEntitledAsync(int businessId)
    {
        try
        {
            if (businessId <= 0)
                return false;

            // R1.9: the row is edited in the database, so terms acceptance is checked here, not on save.
            var grant = await _grantRepository.GetAsync(businessId, ModuleKey);
            if (grant is not { IsEnabled: true } || grant.TermsAcceptedAtUtc == null || string.IsNullOrWhiteSpace(grant.TermsAcceptedByUserId))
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
}
