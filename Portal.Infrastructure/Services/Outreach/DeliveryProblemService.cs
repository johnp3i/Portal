using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>What the Delivery problems page offers for one row (task 18.1).</summary>
public enum DeliveryProblemAction
{
    /// <summary>Unknown and not yet reconciled: confirmed sent or confirmed not sent.</summary>
    Reconcile,

    /// <summary>Temporary rule, or an Unknown reconciled as not sent. The service re-checks eligibility.</summary>
    Retry,

    /// <summary>Permanent recipient rule: the address itself is wrong.</summary>
    CorrectAddress,

    /// <summary>Permanent policy or authentication: the sender was paused, fix it on the sender page.</summary>
    SenderPaused,

    /// <summary>No rule matched the reply; it is never retried until a Super Admin adds a rule.</summary>
    NoRule
}

/// <summary>One page of the Delivery problems list with its filter options and the rule table (mockup tab 8).</summary>
public record DeliveryProblemPage
{
    public List<DeliveryProblemRow> Rows { get; init; } = new();
    public int TotalCount { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = DeliveryProblemRepository.DefaultPageSize;
    public int TotalPages => TotalCount == 0 ? 1 : (int)Math.Ceiling((double)TotalCount / PageSize);
    public int FailedCount { get; init; }
    public int UnknownCount { get; init; }
    public List<EmailLogOption> Campaigns { get; init; } = new();

    /// <summary>Distinct rule reason names for the Reason filter.</summary>
    public List<string> Reasons { get; init; } = new();

    /// <summary>Every rule, read-only here; editing is task 21.3.</summary>
    public List<DeliveryFailureRule> Rules { get; init; } = new();
}

/// <summary>
/// Read side of the Delivery problems page (task 18.1, R33.12). The actions themselves (retry,
/// correct address, reconcile) stay in <see cref="OutreachMessageService"/>, which re-checks every
/// condition, so the action chosen here is only what the page offers.
/// </summary>
public class DeliveryProblemService
{
    private readonly DeliveryProblemRepository _problemRepository;
    private readonly DeliveryFailureRuleRepository _ruleRepository;

    public DeliveryProblemService(DeliveryProblemRepository problemRepository, DeliveryFailureRuleRepository ruleRepository)
    {
        _problemRepository = problemRepository;
        _ruleRepository = ruleRepository;
    }

    public async Task<DeliveryProblemPage> GetPageAsync(int businessId, DeliveryProblemFilter filter, int page)
    {
        try
        {
            var (rows, total) = await _problemRepository.GetPageAsync(businessId, filter, page);
            var pageSize = DeliveryProblemRepository.DefaultPageSize;
            var totalPages = total == 0 ? 1 : (int)Math.Ceiling((double)total / pageSize);
            var (failed, unknown) = await _problemRepository.GetCountsAsync(businessId);
            var rules = await _ruleRepository.GetAllAsync();

            return new DeliveryProblemPage
            {
                Rows = rows,
                TotalCount = total,
                Page = Math.Clamp(page, 1, totalPages),
                PageSize = pageSize,
                FailedCount = failed,
                UnknownCount = unknown,
                Campaigns = await _problemRepository.GetCampaignOptionsAsync(businessId),
                Reasons = rules.Select(rule => rule.ReasonName).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList(),
                Rules = rules
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The action the page offers for a row; the service behind it still checks everything.</summary>
    public static DeliveryProblemAction ActionFor(DeliveryProblemRow row)
    {
        if (row.Status == OutreachMessageStatus.Unknown)
            return DeliveryProblemAction.Reconcile;

        // An Unknown reconciled as "not sent" becomes Failed with no rule: retry is the next step.
        if (row.UnknownResolution == UnknownResolution.ConfirmedNotSent)
            return DeliveryProblemAction.Retry;

        return row.RuleClass switch
        {
            DeliveryFailureClass.Temporary => DeliveryProblemAction.Retry,
            DeliveryFailureClass.PermanentRecipient => DeliveryProblemAction.CorrectAddress,
            DeliveryFailureClass.PermanentPolicy or DeliveryFailureClass.Authentication => DeliveryProblemAction.SenderPaused,
            _ => DeliveryProblemAction.NoRule
        };
    }
}
