using System.Globalization;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories;

namespace Portal.Infrastructure.Services;

/// <summary>
/// Business logic for the Platform Sales review page. The repository does the filtering, aggregation and
/// paging in SQL; this class resolves periods, adds the inactive flag and share of net, appends registered
/// platforms that have no sales in the filter, and zero-fills the monthly trend.
/// </summary>
public class PlatformSalesService : IPlatformSalesService
{
    private const int TrendMonths = 6;

    private readonly PlatformSalesRepository _repository;
    private readonly IExternalPlatformService _platformService;
    private readonly ICurrentTenantService _tenantService;
    private readonly IBusinessTimeZoneService _timeZoneService;

    public PlatformSalesService(
        PlatformSalesRepository repository,
        IExternalPlatformService platformService,
        ICurrentTenantService tenantService,
        IBusinessTimeZoneService timeZoneService)
    {
        _repository = repository;
        _platformService = platformService;
        _tenantService = tenantService;
        _timeZoneService = timeZoneService;
    }

    private async Task<DateOnly> TodayLocalAsync(int businessId)
    {
        var tz = await _timeZoneService.GetTimeZoneAsync(businessId);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz));
    }

    public async Task<(DateOnly? From, DateOnly? To, string Range)> ResolvePeriodAsync(
        string? range, DateOnly? dateFrom, DateOnly? dateTo)
    {
        var businessId = _tenantService.CurrentBusinessId;
        var today = await TodayLocalAsync(businessId);
        return PeriodRangeResolver.Resolve(range, dateFrom, dateTo, today, emptyDefault: "this_month");
    }

    public async Task<PlatformSalesPageDto> GetPageAsync(PlatformSalesFilter filter, int page, int pageSize = 15)
    {
        var businessId = _tenantService.CurrentBusinessId;
        if (pageSize < 1 || pageSize > 100) pageSize = 15;
        if (page < 1) page = 1;

        var result = new PlatformSalesPageDto { CurrentPage = page, PageSize = pageSize };
        if (businessId <= 0) return result;

        filter ??= new PlatformSalesFilter();

        var summary = await _repository.GetSummaryAsync(businessId, filter);
        var rawBySource = await _repository.GetBySourceAsync(businessId, filter);
        var platforms = await _platformService.GetAllAsync(includeInactive: true);

        var inactiveIds = platforms.Where(p => !p.IsActive).Select(p => p.Id).ToHashSet();

        var bySource = rawBySource.Select(r => new PlatformSalesBySourceDto
        {
            PlatformId = r.PlatformId,
            RevenueSourceId = r.RevenueSourceId,
            SourceName = r.SourceName,
            Code = r.Code,
            RecordCount = r.RecordCount,
            Net = r.Net,
            Vat = r.Vat,
            Total = r.Total,
            IsInactive = r.PlatformId.HasValue && inactiveIds.Contains(r.PlatformId.Value),
            SharePercent = summary.Net > 0 ? Math.Round(r.Net / summary.Net * 100m, 1) : 0m
        }).ToList();

        result.PlatformCount = bySource.Count(r => r.RecordCount > 0);

        // With the platform filter on "all", also list registered platforms that have no sales in this
        // filter (muted row), so a platform that went quiet is visible. With one platform selected, only
        // that platform is shown.
        if (!filter.PlatformId.HasValue && !filter.OtherSources)
        {
            var present = bySource.Where(r => r.PlatformId.HasValue).Select(r => r.PlatformId!.Value).ToHashSet();
            foreach (var platform in platforms.Where(p => !present.Contains(p.Id)).OrderBy(p => p.Name))
            {
                bySource.Add(new PlatformSalesBySourceDto
                {
                    PlatformId = platform.Id,
                    SourceName = platform.Name,
                    Code = platform.PlatformCode,
                    IsInactive = !platform.IsActive
                });
            }
        }

        result.Summary = summary;
        result.BySource = bySource;

        // A page past the end (for example a remembered page after records were cancelled) falls back to page 1.
        if (summary.RecordCount > 0 && (page - 1) * pageSize >= summary.RecordCount)
        {
            page = 1;
            result.CurrentPage = 1;
        }

        result.Rows = summary.RecordCount == 0
            ? new List<PlatformSalesRowDto>()
            : await _repository.GetPageAsync(businessId, filter, (page - 1) * pageSize, pageSize);

        return result;
    }

    public async Task<List<PlatformSalesRowDto>> GetAllAsync(PlatformSalesFilter filter)
    {
        var businessId = _tenantService.CurrentBusinessId;
        if (businessId <= 0) return new List<PlatformSalesRowDto>();
        return await _repository.GetAllAsync(businessId, filter ?? new PlatformSalesFilter());
    }

    public async Task<PlatformSalesTrendDto> GetTrendAsync(PlatformSalesFilter filter)
    {
        var result = new PlatformSalesTrendDto();
        var businessId = _tenantService.CurrentBusinessId;
        if (businessId <= 0) return result;

        filter ??= new PlatformSalesFilter();

        // Window: the 6 calendar months ending in the month of the period end (this month when the period has no end).
        var endRef = filter.DateTo ?? await TodayLocalAsync(businessId);
        var endMonth = new DateOnly(endRef.Year, endRef.Month, 1);
        var months = Enumerable.Range(0, TrendMonths).Select(i => endMonth.AddMonths(-(TrendMonths - 1 - i))).ToList();

        result.Labels = months.Select(m => m.ToString("MMM yy", CultureInfo.InvariantCulture)).ToList();

        var windowStart = months.First();
        var windowEnd = endMonth.AddMonths(1).AddDays(-1);
        var rows = await _repository.GetTrendAsync(businessId, filter, windowStart, windowEnd);

        foreach (var group in rows.GroupBy(r => (r.PlatformId, r.RevenueSourceId)))
        {
            var series = new PlatformSalesTrendSeries { Name = group.First().SourceName };
            foreach (var month in months)
            {
                series.Data.Add(group.Where(r => r.Year == month.Year && r.Month == month.Month).Sum(r => r.Net));
            }
            result.Series.Add(series);
        }

        // Biggest source first so the legend and stacking read from the main contributor down.
        result.Series = result.Series.OrderByDescending(s => s.Data.Sum()).ThenBy(s => s.Name).ToList();
        return result;
    }

    public async Task<bool> HasOtherSourcesAsync()
    {
        var businessId = _tenantService.CurrentBusinessId;
        return businessId > 0 && await _repository.HasOtherSourcesAsync(businessId);
    }

    public async Task<PlatformSaleDetailDto?> GetDetailAsync(int id)
    {
        var businessId = _tenantService.CurrentBusinessId;
        if (businessId <= 0 || id <= 0) return null;

        var raw = await _repository.GetDetailAsync(businessId, id);
        if (raw == null) return null;

        var tz = await _timeZoneService.GetTimeZoneAsync(businessId);
        return new PlatformSaleDetailDto
        {
            Record = raw,
            ImportedAtLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(raw.CreatedAtUtc, DateTimeKind.Utc), tz),
            DerivedVatRate = raw.Net > 0 ? Math.Round(raw.Vat / raw.Net * 100m, 2) : null
        };
    }
}
