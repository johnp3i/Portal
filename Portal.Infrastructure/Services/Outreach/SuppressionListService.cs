using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>One page of the suppression list with its summary and filter options (mockup tab 12).</summary>
public record SuppressionListPage
{
    public List<SuppressionListRow> Rows { get; init; } = new();
    public int TotalCount { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = SuppressionListRepository.DefaultPageSize;
    public int TotalPages => TotalCount == 0 ? 1 : (int)Math.Ceiling((double)TotalCount / PageSize);
    public SuppressionSummary Summary { get; init; } = new(0, 0, 0, 0, 0);
    public List<EmailLogOption> Campaigns { get; init; } = new();
}

/// <summary>
/// Read side of the suppression list (task 18.2, R21) and the campaign opt-out figure. Removal stays
/// in <see cref="SuppressionService.RemoveAsync"/> (Super_Admin, reason, audit).
/// </summary>
public class SuppressionListService
{
    private readonly SuppressionListRepository _listRepository;

    public SuppressionListService(SuppressionListRepository listRepository)
    {
        _listRepository = listRepository;
    }

    public async Task<SuppressionListPage> GetPageAsync(int businessId, SuppressionListFilter filter, int page, DateTime nowUtc)
    {
        try
        {
            var (rows, total) = await _listRepository.GetPageAsync(businessId, filter, page);
            var pageSize = SuppressionListRepository.DefaultPageSize;
            var totalPages = total == 0 ? 1 : (int)Math.Ceiling((double)total / pageSize);

            return new SuppressionListPage
            {
                Rows = rows,
                TotalCount = total,
                Page = Math.Clamp(page, 1, totalPages),
                PageSize = pageSize,
                Summary = await _listRepository.GetSummaryAsync(businessId, nowUtc),
                Campaigns = await _listRepository.GetCampaignOptionsAsync(businessId)
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public Task<CampaignOptOutStats> GetCampaignOptOutStatsAsync(int businessId, int campaignId) =>
        _listRepository.GetCampaignOptOutStatsAsync(businessId, campaignId);
}
