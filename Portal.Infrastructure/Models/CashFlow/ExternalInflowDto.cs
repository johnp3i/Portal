namespace Portal.Infrastructure.Models.CashFlow;

/// <summary>
/// Projected inflow from one external sales source (platform or revenue source).
/// </summary>
public class ExternalInflowDto
{
    public string SourceName { get; set; } = string.Empty;

    /// <summary>6-month average of TotalAmount per month with data. 0 when the source has no run-rate.</summary>
    public decimal AverageMonthlyAmount { get; set; }

    public int MonthsOfData { get; set; }

    /// <summary>Run-rate amount over the selected horizon: Round(average / 30 * daysAhead, 2).</summary>
    public decimal ProjectedAmount { get; set; }

    /// <summary>Sum of TotalAmount of records dated within the horizon (today onward).</summary>
    public decimal DatedAmount { get; set; }
}
