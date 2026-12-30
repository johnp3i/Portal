using Portal.Infrastructure.Models;

namespace Portal.Infrastructure.Services;

/// <summary>
/// Read-only service behind the Platform Sales review page: sales imported from external platforms
/// (and any other external sales records), per platform, for a period. Scoped to the current business.
/// </summary>
public interface IPlatformSalesService
{
    /// <summary>
    /// Turns a range name ("this_month", "all", "custom", ...) plus optional typed dates into concrete dates,
    /// using "today" in the business time zone. With no range and no dates it defaults to This Month.
    /// </summary>
    Task<(DateOnly? From, DateOnly? To, string Range)> ResolvePeriodAsync(string? range, DateOnly? dateFrom, DateOnly? dateTo);

    /// <summary>Summary, by-platform table and one page of records for the filter.</summary>
    Task<PlatformSalesPageDto> GetPageAsync(PlatformSalesFilter filter, int page, int pageSize = 15);

    /// <summary>Every record in the filter (CSV export).</summary>
    Task<List<PlatformSalesRowDto>> GetAllAsync(PlatformSalesFilter filter);

    /// <summary>Net per month per source for the 6 months ending in the month of the filter's end date.</summary>
    Task<PlatformSalesTrendDto> GetTrendAsync(PlatformSalesFilter filter);

    /// <summary>True when the business has active records that belong to no platform (POS / other sources).</summary>
    Task<bool> HasOtherSourcesAsync();

    /// <summary>One record of this business (active or cancelled), or null.</summary>
    Task<PlatformSaleDetailDto?> GetDetailAsync(int id);
}
