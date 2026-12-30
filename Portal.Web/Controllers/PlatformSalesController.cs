using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Services;
using Portal.Web.Models;
using Portal.Web.Security;
using Portal.Web.Services;

namespace Portal.Web.Controllers;

/// <summary>
/// Platform Sales: review the sales imported from external platforms, per platform and period.
/// Read-only. Uses the same record set (active records of this business) as Profit &amp; Loss, Cash Flow
/// and the VAT detail page, so the totals reconcile. Not tied to the Z-report (POS) setting.
/// </summary>
[Authorize]
[ModuleAccess(PortalModules.ExternalPlatformImport)]
public class PlatformSalesController : Controller
{
    private const string FilterCookie = "platform_sales_filter_qs";
    private const int PageSize = 15;

    private readonly IPlatformSalesService _platformSalesService;
    private readonly IExternalPlatformService _externalPlatformService;
    private readonly VatSubmissionPeriodRepository _vatPeriodRepository;
    private readonly IBusinessService _businessService;
    private readonly ICurrentTenantService _tenantService;
    private readonly ILogger<PlatformSalesController> _logger;

    public PlatformSalesController(
        IPlatformSalesService platformSalesService,
        IExternalPlatformService externalPlatformService,
        VatSubmissionPeriodRepository vatPeriodRepository,
        IBusinessService businessService,
        ICurrentTenantService tenantService,
        ILogger<PlatformSalesController> logger)
    {
        _platformSalesService = platformSalesService;
        _externalPlatformService = externalPlatformService;
        _vatPeriodRepository = vatPeriodRepository;
        _businessService = businessService;
        _tenantService = tenantService;
        _logger = logger;
    }

    // ─── Filters ─────────────────────────────────────────────────────────────

    /// <summary>Filter values resolved from the query string (period names turned into dates).</summary>
    private sealed record ResolvedFilter(
        PlatformSalesFilter Filter, string Platform, string Range, DateOnly? DateFrom, DateOnly? DateTo, string Search);

    private async Task<ResolvedFilter> ResolveFilterAsync(
        string? platform, string? range, DateOnly? dateFrom, DateOnly? dateTo, int? vatPeriodId, string? search)
    {
        var period = await _platformSalesService.ResolvePeriodAsync(range, dateFrom, dateTo);

        var filter = new PlatformSalesFilter
        {
            DateFrom = period.From,
            DateTo = period.To,
            VatPeriodId = vatPeriodId,
            Search = search
        };

        // "platform" is a platform id, the word "other" (records with no platform) or empty (all).
        var platformKey = string.Empty;
        if (string.Equals(platform, "other", StringComparison.OrdinalIgnoreCase))
        {
            filter.OtherSources = true;
            platformKey = "other";
        }
        else if (int.TryParse(platform, NumberStyles.Integer, CultureInfo.InvariantCulture, out var platformId) && platformId > 0)
        {
            filter.PlatformId = platformId;
            platformKey = platformId.ToString(CultureInfo.InvariantCulture);
        }

        var cleanSearch = string.IsNullOrWhiteSpace(search) ? string.Empty : search.Trim();
        if (cleanSearch.Length > 200) cleanSearch = cleanSearch[..200];
        filter.Search = cleanSearch.Length == 0 ? null : cleanSearch;

        return new ResolvedFilter(filter, platformKey, period.Range, period.From, period.To, cleanSearch);
    }

    private static string BuildQuery(ResolvedFilter r, int? vatPeriodId)
    {
        var parts = new List<string>();
        if (r.Platform.Length > 0) parts.Add("platform=" + Uri.EscapeDataString(r.Platform));
        parts.Add("range=" + Uri.EscapeDataString(r.Range));
        if (r.DateFrom.HasValue) parts.Add("dateFrom=" + r.DateFrom.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (r.DateTo.HasValue) parts.Add("dateTo=" + r.DateTo.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (vatPeriodId.HasValue) parts.Add("vatPeriodId=" + vatPeriodId.Value.ToString(CultureInfo.InvariantCulture));
        if (r.Search.Length > 0) parts.Add("search=" + Uri.EscapeDataString(r.Search));
        return string.Join("&", parts);
    }

    private async Task<string> CurrencySymbolAsync()
    {
        var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);
        return string.IsNullOrEmpty(profile?.CurrencySymbol) ? "€" : profile!.CurrencySymbol;
    }

    // ─── Pages ───────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> Index(
        string? platform, string? range, DateOnly? dateFrom, DateOnly? dateTo,
        int? vatPeriodId, string? search, int page = 1)
    {
        // Remember the user's filters between visits (open a record, come back: still filtered).
        var restoreUrl = ListFilterMemory.Apply(HttpContext, FilterCookie, "/PlatformSales");
        if (restoreUrl != null)
            return Redirect(restoreUrl);

        // First visit (or after Clear): open on the default period. The target has a value, so it is
        // saved by the memory helper on arrival and no redirect loop occurs.
        if (string.IsNullOrEmpty(Request.QueryString.Value))
            return Redirect("/PlatformSales?range=this_month");

        var resolved = await ResolveFilterAsync(platform, range, dateFrom, dateTo, vatPeriodId, search);

        var pageDto = await _platformSalesService.GetPageAsync(resolved.Filter, page, PageSize);

        var platforms = await _externalPlatformService.GetAllAsync(includeInactive: true);
        var vatPeriods = (await _vatPeriodRepository.GetAllByBusinessIdAsync(_tenantService.CurrentBusinessId))
            .OrderByDescending(p => p.PeriodStartDate).ToList();

        var model = new PlatformSalesIndexViewModel
        {
            Page = pageDto,
            Platform = resolved.Platform,
            Range = resolved.Range,
            DateFrom = resolved.DateFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
            DateTo = resolved.DateTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
            VatPeriodId = vatPeriodId,
            Search = resolved.Search,
            Platforms = platforms.OrderBy(p => p.Name).ToList(),
            VatPeriods = vatPeriods,
            HasOtherSources = resolved.Platform == "other" || await _platformSalesService.HasOtherSourcesAsync(),
            CurrencySymbol = await CurrencySymbolAsync(),
            ExportQuery = BuildQuery(resolved, vatPeriodId),
            ActiveFilterCount =
                (resolved.Platform.Length > 0 ? 1 : 0)
                + (resolved.Range != "all" && resolved.Range != "this_month" ? 1 : 0)
                + (vatPeriodId.HasValue ? 1 : 0)
                + (resolved.Search.Length > 0 ? 1 : 0)
        };

        return View(model);
    }

    [HttpGet]
    public async Task<IActionResult> Detail(int id)
    {
        var detail = await _platformSalesService.GetDetailAsync(id);
        if (detail == null) return NotFound();

        return View(new PlatformSaleDetailViewModel
        {
            Detail = detail,
            CurrencySymbol = await CurrencySymbolAsync()
        });
    }

    // ─── Export ──────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> ExportCsv(
        string? platform, string? range, DateOnly? dateFrom, DateOnly? dateTo, int? vatPeriodId, string? search)
    {
        var resolved = await ResolveFilterAsync(platform, range, dateFrom, dateTo, vatPeriodId, search);
        var rows = await _platformSalesService.GetAllAsync(resolved.Filter);

        var sb = new StringBuilder();
        sb.AppendLine("Platform,Code,Invoice #,Date,Customer,Description,Payment,VAT Period,Net,VAT,Total");
        foreach (var r in rows)
        {
            sb.Append(Csv(r.SourceName)).Append(',')
              .Append(Csv(r.PlatformCode)).Append(',')
              .Append(Csv(r.InvoiceNumber)).Append(',')
              .Append(r.TransactionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
              .Append(Csv(r.CustomerName)).Append(',')
              .Append(Csv(r.Description)).Append(',')
              .Append(Csv(r.PaymentMethod)).Append(',')
              .Append(Csv(r.VatPeriodLabel)).Append(',')
              .Append(r.Net.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
              .Append(r.Vat.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
              .Append(r.Total.ToString("0.00", CultureInfo.InvariantCulture))
              .AppendLine();
        }

        // UTF-8 with BOM so Excel reads accented names correctly.
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return File(bytes, "text/csv", $"platform-sales-{DateTime.UtcNow:yyyyMMdd}.csv");
    }

    /// <summary>
    /// Quotes a CSV field and neutralises spreadsheet formula injection: a text value that starts with
    /// =, +, - or @ (or a tab/CR) would be executed as a formula by Excel, so it is prefixed with a quote.
    /// Applied to text columns only; numbers are written separately.
    /// </summary>
    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var text = value;
        if (text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            text = "'" + text;

        if (text.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0)
            text = "\"" + text.Replace("\"", "\"\"") + "\"";

        return text;
    }

    // ─── AJAX ────────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> AxGetMonthlyTrend(
        string? platform, string? range, DateOnly? dateFrom, DateOnly? dateTo, string? search)
    {
        try
        {
            // The trend follows the platform and search filters; the page's VAT period is ignored on purpose.
            var resolved = await ResolveFilterAsync(platform, range, dateFrom, dateTo, null, search);
            var trend = await _platformSalesService.GetTrendAsync(resolved.Filter);

            return Json(new
            {
                success = true,
                data = new
                {
                    labels = trend.Labels,
                    series = trend.Series.Select(s => new { name = s.Name, data = s.Data })
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the platform sales monthly trend");
            return Json(new { success = false, message = "Could not load the monthly trend." });
        }
    }
}
