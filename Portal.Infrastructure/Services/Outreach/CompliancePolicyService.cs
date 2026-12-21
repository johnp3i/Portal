using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// Compliance_Policy per business and market (R32). Every change is Super_Admin only (R32.3) and
/// audited with the previous status, the new status and the version (R32.9). Nothing approves a
/// policy automatically (R32.7). Status lookups are used by activation, auto-approval and the
/// dispatcher; manual approval does not need an Approved policy (R32.6).
/// </summary>
public class CompliancePolicyService
{
    public const int MaxDocumentRefsLength = 1000;
    public const int MaxNoteLength = 1000;
    private const string AuditEntity = "CompliancePolicy";

    private readonly CompliancePolicyRepository _policyRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachMarketService _marketService;

    public CompliancePolicyService(CompliancePolicyRepository policyRepository, AuditEntryRepository auditRepository,
        OutreachMarketService marketService)
    {
        _policyRepository = policyRepository;
        _auditRepository = auditRepository;
        _marketService = marketService;
    }

    public Task<List<CompliancePolicy>> GetAllAsync(int businessId) => _policyRepository.GetAllForBusinessAsync(businessId);

    /// <summary>The Approved policy of a market, or null. A null or invalid market never has one.</summary>
    public async Task<CompliancePolicy?> GetApprovedAsync(int businessId, string? marketCode)
    {
        try
        {
            // A blank market never has a policy. A market switched off later keeps its Approved
            // policy, so this lookup does not require the market to be active.
            var code = marketCode?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(code) || code.Length != 2)
                return null;
            return await _policyRepository.GetApprovedAsync(businessId, code);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> CreateDraftAsync(int businessId, string? marketCode, string? documentRefs, string? note,
        string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can create a compliance policy.");
            var market = await _marketService.FindActiveAsync(marketCode);
            if (market == null)
                return ServiceResult.Fail("Select a market from the list. It must exist and be active.");

            var lengthError = ValidateLengths(documentRefs, note);
            if (lengthError != null)
                return ServiceResult.Fail(lengthError);

            var id = await _policyRepository.InsertDraftAsync(businessId, market.Code, Clean(documentRefs), Clean(note));
            var created = await _policyRepository.GetByIdAsync(id, businessId);
            await AuditAsync(businessId, id, "Created", actorUserId, $"{market.Code} v{created?.VersionNumber}: none -> Draft.");
            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> UpdateDraftAsync(int businessId, int id, string? documentRefs, string? note,
        string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can edit a compliance policy.");

            var lengthError = ValidateLengths(documentRefs, note);
            if (lengthError != null)
                return ServiceResult.Fail(lengthError);

            if (!await _policyRepository.UpdateDraftAsync(id, businessId, Clean(documentRefs), Clean(note)))
                return ServiceResult.Fail("Only a Draft policy can be edited.");

            await AuditAsync(businessId, id, "Edited", actorUserId, "Draft document references or note changed.");
            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Approves a Draft or Suspended version. Rejected, with the status unchanged, when the document
    /// references are empty or the launch gates were not confirmed (R32.4). The previous Approved
    /// version of the market becomes Superseded in the same transaction (R32.2).
    /// </summary>
    public async Task<ServiceResult> ApproveAsync(int businessId, int id, bool isLaunchGatesConfirmed, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can approve a compliance policy.");

            var policy = await _policyRepository.GetByIdAsync(id, businessId);
            if (policy == null)
                return ServiceResult.Fail("Compliance policy not found.");
            if (policy.Status is not (CompliancePolicyStatus.Draft or CompliancePolicyStatus.Suspended))
                return ServiceResult.Fail("Only a Draft or Suspended policy can be approved.");
            if (string.IsNullOrWhiteSpace(policy.DocumentRefs))
                return ServiceResult.Fail("Document references are missing. Add the legitimate interests assessment, the legal opinion and the privacy notice references first.");
            if (!isLaunchGatesConfirmed)
                return ServiceResult.Fail("Confirm that the external launch gates are complete before approving.");

            var result = await _policyRepository.ApproveAsync(id, businessId, actorUserId);
            if (!result.IsApproved)
                return ServiceResult.Fail("The policy changed in the meantime. Please reload and try again.");

            await AuditAsync(businessId, id, "Approved", actorUserId,
                $"{policy.MarketCode} v{policy.VersionNumber}: {policy.Status} -> Approved.");
            if (result.SupersededPolicyId.HasValue)
                await AuditAsync(businessId, result.SupersededPolicyId.Value, "Superseded", actorUserId,
                    $"{policy.MarketCode}: Approved -> Superseded by v{policy.VersionNumber}.");

            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Suspends the Approved version: sending to the market stops within one cycle, Queued messages stay Queued (R32.5).</summary>
    public async Task<ServiceResult> SuspendAsync(int businessId, int id, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can suspend a compliance policy.");

            var policy = await _policyRepository.GetByIdAsync(id, businessId);
            if (policy == null || !await _policyRepository.SuspendAsync(id, businessId))
                return ServiceResult.Fail("Only an Approved policy can be suspended.");

            await AuditAsync(businessId, id, "Suspended", actorUserId, $"{policy.MarketCode} v{policy.VersionNumber}: Approved -> Suspended.");
            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> SupersedeAsync(int businessId, int id, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can supersede a compliance policy.");

            var policy = await _policyRepository.GetByIdAsync(id, businessId);
            if (policy == null || !await _policyRepository.SupersedeAsync(id, businessId))
                return ServiceResult.Fail("This policy is already superseded.");

            await AuditAsync(businessId, id, "Superseded", actorUserId, $"{policy.MarketCode} v{policy.VersionNumber}: {policy.Status} -> Superseded.");
            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static string? ValidateLengths(string? documentRefs, string? note)
    {
        if (documentRefs is { Length: > MaxDocumentRefsLength })
            return $"Document references must be at most {MaxDocumentRefsLength} characters.";
        if (note is { Length: > MaxNoteLength })
            return $"The note must be at most {MaxNoteLength} characters.";
        return null;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Task<int> AuditAsync(int businessId, int policyId, string action, string actorUserId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            EntityId = policyId,
            ActionType = action,
            ActedByUserId = actorUserId,
            Detail = detail
        });
}
