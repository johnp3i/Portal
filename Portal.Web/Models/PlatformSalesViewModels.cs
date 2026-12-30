using Portal.Infrastructure.Entities;
using Portal.Infrastructure.Models;

namespace Portal.Web.Models;

/// <summary>View model for the Platform Sales review page (/PlatformSales).</summary>
public class PlatformSalesIndexViewModel
{
    public PlatformSalesPageDto Page { get; set; } = new();

    // Resolved filter values, echoed back into the filter form.
    /// <summary>"" (all platforms), "other" (records with no platform) or a platform id.</summary>
    public string Platform { get; set; } = string.Empty;
    /// <summary>Range name: this_month, last_month, last_3, last_6, this_year, last_year, all or custom.</summary>
    public string Range { get; set; } = "this_month";
    public string DateFrom { get; set; } = string.Empty;
    public string DateTo { get; set; } = string.Empty;
    public int? VatPeriodId { get; set; }
    public string Search { get; set; } = string.Empty;

    // Dropdown sources
    public List<ExternalPlatform> Platforms { get; set; } = new();
    public List<VatSubmissionPeriod> VatPeriods { get; set; } = new();
    /// <summary>Show the "Other sources (POS)" option (the business has records with no platform).</summary>
    public bool HasOtherSources { get; set; }

    public string CurrencySymbol { get; set; } = "€";

    /// <summary>Number of applied filters, for the mobile Filters badge.</summary>
    public int ActiveFilterCount { get; set; }

    /// <summary>Query string reproducing the current filters (Export CSV links), without a leading "?".</summary>
    public string ExportQuery { get; set; } = string.Empty;
}

/// <summary>View model for the read-only record detail (/PlatformSales/Detail/{id}).</summary>
public class PlatformSaleDetailViewModel
{
    public PlatformSaleDetailDto Detail { get; set; } = new();
    public string CurrencySymbol { get; set; } = "€";
}
