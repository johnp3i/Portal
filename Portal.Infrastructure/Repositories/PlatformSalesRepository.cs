using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Data;
using Portal.Infrastructure.Models;

namespace Portal.Infrastructure.Repositories;

/// <summary>
/// Read-only queries behind the Platform Sales review page, over [revenue].[ExternalSalesRecord].
/// Every query shares one filtered set (see <see cref="BuildFromWhere"/>) so the summary, the by-platform
/// table, the list and the export always agree, and so the figures reconcile with Profit &amp; Loss,
/// Cash Flow and the VAT detail page (all of which read the same BusinessId + IsActive set).
/// Results are read into DTOs with SqlQueryRaw; DTO property names equal the SQL aliases.
/// </summary>
public class PlatformSalesRepository : GenericStoredProcedureRepository<Entities.ExternalSalesRecord>
{
    public PlatformSalesRepository(DbContext context) : base(context) { }

    // Source name: platform name, else revenue source name, else "External" (same rule as the VAT detail page).
    private const string SourceNameExpr =
        "COALESCE([revenue].[ExternalPlatform].[Name], [revenue].[RevenueSource].[Name], 'External')";

    private const string Joins = @"
        FROM [revenue].[ExternalSalesRecord]
        LEFT JOIN [revenue].[ExternalPlatform]
            ON [revenue].[ExternalSalesRecord].[ExternalPlatformId] = [revenue].[ExternalPlatform].[Id]
        LEFT JOIN [revenue].[RevenueSource]
            ON [revenue].[ExternalSalesRecord].[RevenueSourceId] = [revenue].[RevenueSource].[Id]
        LEFT JOIN [vat].[VatSubmissionPeriod]
            ON [revenue].[ExternalSalesRecord].[VatSubmissionPeriodId] = [vat].[VatSubmissionPeriod].[Id]";

    /// <summary>
    /// Builds the FROM/JOIN/WHERE for a filter. With <paramref name="includePeriod"/> false the date range and
    /// VAT period are left out (the monthly trend uses its own window).
    /// </summary>
    private static (string Sql, List<SqlParameter> Parameters) BuildFromWhere(
        int businessId, PlatformSalesFilter filter, bool includePeriod, bool activeOnly = true)
    {
        var p = new List<SqlParameter> { new SqlParameter("@BusinessId", businessId) };
        var where = new System.Text.StringBuilder();

        where.Append(@"
        WHERE [revenue].[ExternalSalesRecord].[BusinessId] = @BusinessId");

        if (activeOnly)
            where.Append(@"
          AND [revenue].[ExternalSalesRecord].[IsActive] = 1");

        // Platform filter: chosen from a fixed set of fragments, never from user text.
        if (filter.OtherSources)
        {
            where.Append(@"
          AND [revenue].[ExternalSalesRecord].[ExternalPlatformId] IS NULL");
        }
        else if (filter.PlatformId.HasValue)
        {
            where.Append(@"
          AND [revenue].[ExternalSalesRecord].[ExternalPlatformId] = @PlatformId");
            p.Add(new SqlParameter("@PlatformId", filter.PlatformId.Value));
        }

        if (includePeriod)
        {
            where.Append(@"
          AND (@DateFrom IS NULL OR [revenue].[ExternalSalesRecord].[TransactionDate] >= @DateFrom)
          AND (@DateTo IS NULL OR [revenue].[ExternalSalesRecord].[TransactionDate] <= @DateTo)
          AND (@VatPeriodId IS NULL OR [revenue].[ExternalSalesRecord].[VatSubmissionPeriodId] = @VatPeriodId)");
            p.Add(DateParam("@DateFrom", filter.DateFrom));
            p.Add(DateParam("@DateTo", filter.DateTo));
            p.Add(new SqlParameter("@VatPeriodId", (object?)filter.VatPeriodId ?? DBNull.Value));
        }

        var search = NormaliseSearch(filter.Search);
        if (search != null)
        {
            where.Append(@"
          AND ([revenue].[ExternalSalesRecord].[InvoiceNumber] LIKE '%' + @Search + '%'
               OR [revenue].[ExternalSalesRecord].[Description] LIKE '%' + @Search + '%'
               OR [revenue].[ExternalSalesRecord].[CustomerName] LIKE '%' + @Search + '%')");
            p.Add(new SqlParameter("@Search", search));
        }

        return (Joins + where, p);
    }

    private static SqlParameter DateParam(string name, DateOnly? value) =>
        new SqlParameter(name, SqlDbType.Date)
        {
            Value = value.HasValue ? value.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value
        };

    /// <summary>Trim, cap at 200 characters and escape the LIKE wildcards. Null when empty.</summary>
    private static string? NormaliseSearch(string? search)
    {
        if (string.IsNullOrWhiteSpace(search)) return null;
        var s = search.Trim();
        if (s.Length > 200) s = s[..200];
        return s.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
    }

    /// <summary>Count and sums over the whole filtered set.</summary>
    public virtual async Task<PlatformSalesSummaryDto> GetSummaryAsync(int businessId, PlatformSalesFilter filter)
    {
        try
        {
            var (from, p) = BuildFromWhere(businessId, filter, includePeriod: true);
            var sql = $@"
                SELECT COUNT(*) AS [RecordCount],
                       ISNULL(SUM([revenue].[ExternalSalesRecord].[NetAmount]), 0) AS [Net],
                       ISNULL(SUM([revenue].[ExternalSalesRecord].[VatAmount]), 0) AS [Vat],
                       ISNULL(SUM([revenue].[ExternalSalesRecord].[TotalAmount]), 0) AS [Total]
                {from}";

            var row = (await _context.Database.SqlQueryRaw<PlatformSalesSummaryDto>(sql, p.ToArray()).ToListAsync()).FirstOrDefault();
            return row ?? new PlatformSalesSummaryDto();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>One row per source (platform id + revenue source id) with its totals.</summary>
    public virtual async Task<List<PlatformSalesBySourceRaw>> GetBySourceAsync(int businessId, PlatformSalesFilter filter)
    {
        try
        {
            var (from, p) = BuildFromWhere(businessId, filter, includePeriod: true);
            var sql = $@"
                SELECT [revenue].[ExternalSalesRecord].[ExternalPlatformId] AS [PlatformId],
                       [revenue].[ExternalSalesRecord].[RevenueSourceId] AS [RevenueSourceId],
                       {SourceNameExpr} AS [SourceName],
                       [revenue].[ExternalPlatform].[PlatformCode] AS [Code],
                       COUNT(*) AS [RecordCount],
                       ISNULL(SUM([revenue].[ExternalSalesRecord].[NetAmount]), 0) AS [Net],
                       ISNULL(SUM([revenue].[ExternalSalesRecord].[VatAmount]), 0) AS [Vat],
                       ISNULL(SUM([revenue].[ExternalSalesRecord].[TotalAmount]), 0) AS [Total]
                {from}
                GROUP BY [revenue].[ExternalSalesRecord].[ExternalPlatformId],
                         [revenue].[ExternalSalesRecord].[RevenueSourceId],
                         [revenue].[ExternalPlatform].[Name],
                         [revenue].[RevenueSource].[Name],
                         [revenue].[ExternalPlatform].[PlatformCode]
                ORDER BY ISNULL(SUM([revenue].[ExternalSalesRecord].[NetAmount]), 0) DESC,
                         COALESCE([revenue].[ExternalPlatform].[Name], [revenue].[RevenueSource].[Name], 'External') ASC";

            return await _context.Database.SqlQueryRaw<PlatformSalesBySourceRaw>(sql, p.ToArray()).ToListAsync();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private const string RowColumns = @"
                SELECT [revenue].[ExternalSalesRecord].[Id] AS [Id],
                       COALESCE([revenue].[ExternalPlatform].[Name], [revenue].[RevenueSource].[Name], 'External') AS [SourceName],
                       [revenue].[ExternalPlatform].[PlatformCode] AS [PlatformCode],
                       [revenue].[ExternalSalesRecord].[InvoiceNumber] AS [InvoiceNumber],
                       [revenue].[ExternalSalesRecord].[TransactionDate] AS [TransactionDate],
                       [revenue].[ExternalSalesRecord].[CustomerName] AS [CustomerName],
                       [revenue].[ExternalSalesRecord].[Description] AS [Description],
                       [revenue].[ExternalSalesRecord].[PaymentMethod] AS [PaymentMethod],
                       [revenue].[ExternalSalesRecord].[VatSubmissionPeriodId] AS [VatSubmissionPeriodId],
                       [vat].[VatSubmissionPeriod].[PeriodLabel] AS [VatPeriodLabel],
                       [revenue].[ExternalSalesRecord].[NetAmount] AS [Net],
                       [revenue].[ExternalSalesRecord].[VatAmount] AS [Vat],
                       [revenue].[ExternalSalesRecord].[TotalAmount] AS [Total]";

    private const string RowOrder = @"
                ORDER BY [revenue].[ExternalSalesRecord].[TransactionDate] DESC,
                         [revenue].[ExternalSalesRecord].[Id] DESC";

    /// <summary>One page of records, newest first (stable order: date then id).</summary>
    public virtual async Task<List<PlatformSalesRowDto>> GetPageAsync(
        int businessId, PlatformSalesFilter filter, int offset, int pageSize)
    {
        try
        {
            var (from, p) = BuildFromWhere(businessId, filter, includePeriod: true);
            var sql = $@"{RowColumns}
                {from}{RowOrder}
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";
            p.Add(new SqlParameter("@Offset", offset));
            p.Add(new SqlParameter("@PageSize", pageSize));

            return await _context.Database.SqlQueryRaw<PlatformSalesRowDto>(sql, p.ToArray()).ToListAsync();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Every record in the filter, for the CSV export.</summary>
    public virtual async Task<List<PlatformSalesRowDto>> GetAllAsync(int businessId, PlatformSalesFilter filter)
    {
        try
        {
            var (from, p) = BuildFromWhere(businessId, filter, includePeriod: true);
            var sql = $@"{RowColumns}
                {from}{RowOrder}";

            return await _context.Database.SqlQueryRaw<PlatformSalesRowDto>(sql, p.ToArray()).ToListAsync();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Monthly net per source over [windowStart, windowEnd]. Follows the platform and search filters only;
    /// the date range and VAT period of the page are deliberately ignored.
    /// </summary>
    public virtual async Task<List<PlatformSalesTrendRow>> GetTrendAsync(
        int businessId, PlatformSalesFilter filter, DateOnly windowStart, DateOnly windowEnd)
    {
        try
        {
            var (from, p) = BuildFromWhere(businessId, filter, includePeriod: false);
            var sql = $@"
                SELECT YEAR([revenue].[ExternalSalesRecord].[TransactionDate]) AS [Year],
                       MONTH([revenue].[ExternalSalesRecord].[TransactionDate]) AS [Month],
                       [revenue].[ExternalSalesRecord].[ExternalPlatformId] AS [PlatformId],
                       [revenue].[ExternalSalesRecord].[RevenueSourceId] AS [RevenueSourceId],
                       {SourceNameExpr} AS [SourceName],
                       ISNULL(SUM([revenue].[ExternalSalesRecord].[NetAmount]), 0) AS [Net]
                {from}
                  AND [revenue].[ExternalSalesRecord].[TransactionDate] >= @TrendFrom
                  AND [revenue].[ExternalSalesRecord].[TransactionDate] <= @TrendTo
                GROUP BY YEAR([revenue].[ExternalSalesRecord].[TransactionDate]),
                         MONTH([revenue].[ExternalSalesRecord].[TransactionDate]),
                         [revenue].[ExternalSalesRecord].[ExternalPlatformId],
                         [revenue].[ExternalSalesRecord].[RevenueSourceId],
                         [revenue].[ExternalPlatform].[Name],
                         [revenue].[RevenueSource].[Name]";
            p.Add(DateParam("@TrendFrom", windowStart));
            p.Add(DateParam("@TrendTo", windowEnd));

            return await _context.Database.SqlQueryRaw<PlatformSalesTrendRow>(sql, p.ToArray()).ToListAsync();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>True when the business has any active record that belongs to no platform (POS / other sources).</summary>
    public virtual async Task<bool> HasOtherSourcesAsync(int businessId)
    {
        try
        {
            const string sql = @"
                SELECT CASE WHEN EXISTS (
                    SELECT 1 FROM [revenue].[ExternalSalesRecord]
                    WHERE [revenue].[ExternalSalesRecord].[BusinessId] = @BusinessId
                      AND [revenue].[ExternalSalesRecord].[IsActive] = 1
                      AND [revenue].[ExternalSalesRecord].[ExternalPlatformId] IS NULL
                ) THEN 1 ELSE 0 END AS [Value]";

            var result = await _context.Database.SqlQueryRaw<int>(sql, new SqlParameter("@BusinessId", businessId)).ToListAsync();
            return result.FirstOrDefault() == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>One record by id for this business, whether active or cancelled.</summary>
    public virtual async Task<PlatformSaleDetailRaw?> GetDetailAsync(int businessId, int id)
    {
        try
        {
            var sql = $@"
                SELECT [revenue].[ExternalSalesRecord].[Id] AS [Id],
                       {SourceNameExpr} AS [SourceName],
                       [revenue].[ExternalPlatform].[PlatformCode] AS [PlatformCode],
                       [revenue].[ExternalSalesRecord].[InvoiceNumber] AS [InvoiceNumber],
                       [revenue].[ExternalSalesRecord].[TransactionDate] AS [TransactionDate],
                       [revenue].[ExternalSalesRecord].[CustomerName] AS [CustomerName],
                       [revenue].[ExternalSalesRecord].[Description] AS [Description],
                       [revenue].[ExternalSalesRecord].[PaymentMethod] AS [PaymentMethod],
                       [revenue].[ExternalSalesRecord].[VatSubmissionPeriodId] AS [VatSubmissionPeriodId],
                       [vat].[VatSubmissionPeriod].[PeriodLabel] AS [VatPeriodLabel],
                       [revenue].[ExternalSalesRecord].[NetAmount] AS [Net],
                       [revenue].[ExternalSalesRecord].[VatAmount] AS [Vat],
                       [revenue].[ExternalSalesRecord].[TotalAmount] AS [Total],
                       [revenue].[ExternalSalesRecord].[IsActive] AS [IsActive],
                       [revenue].[ExternalSalesRecord].[CreatedAtUtc] AS [CreatedAtUtc]
                {Joins}
                WHERE [revenue].[ExternalSalesRecord].[Id] = @Id
                  AND [revenue].[ExternalSalesRecord].[BusinessId] = @BusinessId";

            var rows = await _context.Database.SqlQueryRaw<PlatformSaleDetailRaw>(sql,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId)).ToListAsync();
            return rows.FirstOrDefault();
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
