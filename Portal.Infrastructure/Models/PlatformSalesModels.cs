namespace Portal.Infrastructure.Models;

// NOTE on the "...Raw" / "...Dto" split below: classes read straight from SQL with SqlQueryRaw must have
// EXACTLY the properties the query returns (a property with no matching column makes the query throw).
// So the SQL-shaped classes carry only SQL columns, and the service maps them to richer view classes.

/// <summary>
/// Filter for the Platform Sales review page. All values are optional. Dates are the already-resolved
/// period (see PeriodRangeResolver); null means unbounded.
/// </summary>
public class PlatformSalesFilter
{
    /// <summary>Restrict to one external platform.</summary>
    public int? PlatformId { get; set; }

    /// <summary>Restrict to records with no platform (POS revenue sources and other sources).</summary>
    public bool OtherSources { get; set; }

    /// <summary>Sale date lower bound, inclusive.</summary>
    public DateOnly? DateFrom { get; set; }

    /// <summary>Sale date upper bound, inclusive.</summary>
    public DateOnly? DateTo { get; set; }

    /// <summary>Restrict to the VAT period the records are assigned to.</summary>
    public int? VatPeriodId { get; set; }

    /// <summary>Contains-match on invoice number, description and customer name.</summary>
    public string? Search { get; set; }
}

/// <summary>Totals over the whole filtered set (SQL-shaped: exactly these four columns).</summary>
public class PlatformSalesSummaryDto
{
    public int RecordCount { get; set; }
    public decimal Net { get; set; }
    public decimal Vat { get; set; }
    public decimal Total { get; set; }
}

/// <summary>One "By platform" row exactly as SQL returns it.</summary>
public class PlatformSalesBySourceRaw
{
    public int? PlatformId { get; set; }
    public int? RevenueSourceId { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public string? Code { get; set; }
    public int RecordCount { get; set; }
    public decimal Net { get; set; }
    public decimal Vat { get; set; }
    public decimal Total { get; set; }
}

/// <summary>One row of the "By platform" table as shown (adds inactive flag and share of net).</summary>
public class PlatformSalesBySourceDto
{
    public int? PlatformId { get; set; }
    public int? RevenueSourceId { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public string? Code { get; set; }
    public int RecordCount { get; set; }
    public decimal Net { get; set; }
    public decimal Vat { get; set; }
    public decimal Total { get; set; }
    public bool IsInactive { get; set; }
    /// <summary>Percent of the filtered net, one decimal. 0 when the filtered net is 0.</summary>
    public decimal SharePercent { get; set; }
}

/// <summary>One record in the list / export (SQL-shaped: exactly these columns).</summary>
public class PlatformSalesRowDto
{
    public int Id { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public string? PlatformCode { get; set; }
    public string? InvoiceNumber { get; set; }
    public DateOnly TransactionDate { get; set; }
    public string? CustomerName { get; set; }
    public string? Description { get; set; }
    public string? PaymentMethod { get; set; }
    public int? VatSubmissionPeriodId { get; set; }
    public string? VatPeriodLabel { get; set; }
    public decimal Net { get; set; }
    public decimal Vat { get; set; }
    public decimal Total { get; set; }
}

public class PlatformSalesPageDto
{
    public PlatformSalesSummaryDto Summary { get; set; } = new();
    /// <summary>Number of sources that have at least one record in the filter.</summary>
    public int PlatformCount { get; set; }
    public List<PlatformSalesBySourceDto> BySource { get; set; } = new();
    public List<PlatformSalesRowDto> Rows { get; set; } = new();
    public int CurrentPage { get; set; } = 1;
    public int PageSize { get; set; } = 15;
    public int TotalCount => Summary.RecordCount;
    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(Summary.RecordCount / (double)PageSize);
    public bool HasPreviousPage => CurrentPage > 1;
    public bool HasNextPage => CurrentPage < TotalPages;
}

/// <summary>Raw monthly trend row (SQL-shaped).</summary>
public class PlatformSalesTrendRow
{
    public int Year { get; set; }
    public int Month { get; set; }
    public int? PlatformId { get; set; }
    public int? RevenueSourceId { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public decimal Net { get; set; }
}

public class PlatformSalesTrendSeries
{
    public string Name { get; set; } = string.Empty;
    public List<decimal> Data { get; set; } = new();
}

public class PlatformSalesTrendDto
{
    public List<string> Labels { get; set; } = new();
    public List<PlatformSalesTrendSeries> Series { get; set; } = new();
}

/// <summary>One record by id exactly as SQL returns it (active or cancelled).</summary>
public class PlatformSaleDetailRaw
{
    public int Id { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public string? PlatformCode { get; set; }
    public string? InvoiceNumber { get; set; }
    public DateOnly TransactionDate { get; set; }
    public string? CustomerName { get; set; }
    public string? Description { get; set; }
    public string? PaymentMethod { get; set; }
    public int? VatSubmissionPeriodId { get; set; }
    public string? VatPeriodLabel { get; set; }
    public decimal Net { get; set; }
    public decimal Vat { get; set; }
    public decimal Total { get; set; }
    public bool IsActive { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>Detail as shown (adds the local import time and the derived VAT rate).</summary>
public class PlatformSaleDetailDto
{
    public PlatformSaleDetailRaw Record { get; set; } = new();
    /// <summary>When the record was imported, in the business time zone.</summary>
    public DateTime ImportedAtLocal { get; set; }
    /// <summary>VAT divided by Net as a percentage; null when Net is 0.</summary>
    public decimal? DerivedVatRate { get; set; }
}
