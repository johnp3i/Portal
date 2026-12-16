using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>A sender account waiting for Super_Admin approval, with its business.</summary>
public record OutreachPendingSenderRow(SenderAccount Sender, string BusinessName);

/// <summary>The compliance policies of one business that has a grant row (R32), newest version first per market.</summary>
public record OutreachPolicyGroup(int BusinessId, string BusinessName, bool IsGrantEnabled, List<CompliancePolicy> Policies);

/// <summary>Everything the Super_Admin administration page shows (mockup tab 10).</summary>
public record OutreachAdminOverview
{
    public List<OutreachPendingSenderRow> PendingSenders { get; init; } = new();
    public List<OutreachPolicyGroup> PolicyGroups { get; init; } = new();

    /// <summary>Display names of approvers, by user id.</summary>
    public Dictionary<string, string> UserNames { get; init; } = new();
}

/// <summary>
/// Read side of the Super_Admin administration page (R1.15). Tenant-less: every business is
/// named explicitly. Business_Grants are not shown or edited here: they are records in
/// [outreach].[BusinessEnhancedModule] maintained in the database (R1.8). Approval stays in
/// <see cref="SenderAccountService"/>, which checks the Super_Admin rule a second time.
/// </summary>
public class OutreachAdminService
{
    private readonly BusinessRepository _businessRepository;
    private readonly SenderAccountRepository _senderRepository;
    private readonly IOutreachGateService _gateService;
    private readonly CompliancePolicyService _policyService;
    private readonly UserNameResolver _userNameResolver;

    public OutreachAdminService(
        BusinessRepository businessRepository,
        SenderAccountRepository senderRepository,
        IOutreachGateService gateService,
        CompliancePolicyService policyService,
        UserNameResolver userNameResolver)
    {
        _businessRepository = businessRepository;
        _senderRepository = senderRepository;
        _gateService = gateService;
        _policyService = policyService;
        _userNameResolver = userNameResolver;
    }

    /// <summary>
    /// The sender accounts of every business that wait for approval, oldest change first, and the
    /// compliance policies of every business that has a grant row (enabled or not).
    /// </summary>
    public async Task<OutreachAdminOverview> GetOverviewAsync()
    {
        try
        {
            var businessNames = (await _businessRepository.GetAllAsync()).ToDictionary(business => business.Id, business => business.Name);
            string NameOf(int businessId) => businessNames.TryGetValue(businessId, out var name) ? name : $"Business {businessId}";

            var pending = await _senderRepository.GetPendingApprovalAllBusinessesAsync();

            var groups = new List<OutreachPolicyGroup>();
            foreach (var grant in (await _gateService.GetAllGrantsAsync()).OrderBy(grant => NameOf(grant.BusinessId), StringComparer.OrdinalIgnoreCase))
            {
                var policies = (await _policyService.GetAllAsync(grant.BusinessId))
                    .OrderBy(policy => policy.MarketCode).ThenByDescending(policy => policy.VersionNumber).ToList();
                groups.Add(new OutreachPolicyGroup(grant.BusinessId, NameOf(grant.BusinessId), grant.IsEnabled, policies));
            }

            // Names are resolved within the Super_Admin's own business; others show "Unknown user".
            var names = await _userNameResolver.ResolveNamesAsync(groups.SelectMany(group => group.Policies).Select(policy => policy.ApprovedByUserId));

            return new OutreachAdminOverview
            {
                PendingSenders = pending.Select(sender => new OutreachPendingSenderRow(sender, NameOf(sender.BusinessId))).ToList(),
                PolicyGroups = groups,
                UserNames = names
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
