# Design: Platform Sales review page

Implements `requirements.md`. Visual design: `.kiro/docs/mockups/external-platform-sales-review.html`.

## 1. Architecture

```
PlatformSalesController  ->  IPlatformSalesService  ->  PlatformSalesRepository  ->  [revenue].[ExternalSalesRecord]
   (Index, Detail,              (range resolution,         (raw SQL via SqlQueryRaw:
    ExportCsv, AxGet...)         summary, by-source,        summary, by-source, page,
                                 trend, detail)             all rows, trend, detail)
```

Controller to service to repository, as everywhere else. The repository is a table repository
(`PlatformSalesRepository`), read-only, registered like the existing ones in `Program.cs`:

```csharp
builder.Services.AddScoped<PlatformSalesRepository>(sp => new PlatformSalesRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IPlatformSalesService, PlatformSalesService>();
```

## 2. Database

One migration, `Portal.Database/Migrations/245_AddCustomerNameToExternalSalesRecord.sql`, in the project's
idempotent style (see 184):

```sql
-- ============================================================
-- Migration 245: Add CustomerName to ExternalSalesRecord
-- ============================================================
-- Purpose: Keeps the customer name that comes with an imported platform sale
--          (the CSV "CustomerName" column), so customer retention can be
--          analysed later. Free text as supplied by the platform; nullable.
-- Schema: [revenue]
-- ============================================================

USE [Portal]
GO

IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS
    WHERE TABLE_SCHEMA = 'revenue' AND TABLE_NAME = 'ExternalSalesRecord' AND COLUMN_NAME = 'CustomerName'
)
BEGIN
    ALTER TABLE [revenue].[ExternalSalesRecord] ADD [CustomerName] NVARCHAR(200) NULL;
    PRINT 'Added [CustomerName] to [revenue].[ExternalSalesRecord].';
END
ELSE
BEGIN
    PRINT '[CustomerName] already exists on [revenue].[ExternalSalesRecord].';
END
GO
```

- No default, no backfill.
- No new index: `IX_ExternalSalesRecord_BusinessId_TransactionDate` (BusinessId, TransactionDate DESC) from migration
  130 already serves every query here (BusinessId plus date range). `IsActive` is a cheap residual predicate.
  `IX_ExternalSalesRecord_VatPeriod` and `IX_ExternalSalesRecord_ExternalPlatform` cover the VAT period and platform filters.
- `FullSchema_Deploy.sql` does not contain this table, so it is not touched.

**Deploy order (important).** Once `ExternalSalesRecord.CustomerName` is mapped, every LINQ query on the entity
selects that column. The consumers are `PnlService`, `CashFlowService` (via `ExternalSalesQueries`),
`VatController` (VAT detail), `VatIntegrationService` and `VatSubmissionService`. Until migration 245 has run, all
of them fail. So: run migration 245 on every database BEFORE (or together with) the release that contains the
entity change, and run it on the development database before the first local run.

## 3. Entity and import changes (FR-7)

| File | Change |
|------|--------|
| `Entities/ExternalSalesRecord.cs` | add `public string? CustomerName { get; set; }` |
| `Data/PortalDbContext.cs` (`ConfigureExternalSalesRecord`, ~line 3639) | `entity.Property(e => e.CustomerName).HasMaxLength(200);` |
| `Repositories/ExternalSalesRecordRepository.cs` | add `[CustomerName]` to the `InsertAsync` column and value lists, and to the `dataQuery` column list in `GetPagedAsync` (a raw SELECT that materialises the entity must list every mapped column) |
| `Services/ISalesImportService.cs` (`SalesImportRow`, line ~35) | add `public string? CustomerName { get; set; }` |
| `Services/SalesImportService.cs` | `ParseCsvRows`: see below; `ConfirmImportForPlatformAsync`: `CustomerName = row.CustomerName` on the record; legacy `ConfirmImportAsync` unchanged |
| `Views/SalesImport/Preview.cshtml` | show a Customer column (preview rows) |

`ParseCsvRows` rules:
1. `nameIdx = FindCol(headers, "customername", "customer name", "customer_name")`.
2. If `nameIdx == -1` and the existing `customerIdx` column exists, use that column as the name when its value is
   not a plain integer (a platform that exports a text column called "Customer" is not lost). An integer there
   keeps its old meaning (`CustomerId`).
3. Trim; cap at 200 characters; empty becomes null.

`SplitCsvLine` already handles quoted values such as `"Smith, Jones Ltd"`.

## 4. Filters, ranges and remembering them

Query string parameters of `/PlatformSales`:

| Param | Values | Meaning |
|-------|--------|---------|
| `platform` | platform id, or `other`, or empty | one platform / records with no platform (POS and other sources) / all |
| `range` | `this_month`, `last_month`, `last_3`, `last_6`, `this_year`, `last_year`, `all`, `custom` | period selection |
| `dateFrom`, `dateTo` | `yyyy-MM-dd` | used only when `range=custom` |
| `vatPeriodId` | id | VAT period |
| `search` | text, max 200 | invoice number, description, customer name |
| `page` | 1+ | page |

**Why `range`.** A quick range saved as fixed dates would come back stale (the cookie would restore November's dates
in December), and "All Time" would be indistinguishable from "no filters" (all fields empty makes `ListFilterMemory`
clear the cookie, so the page would fall back to This Month). With `range` in the query string the cookie stores the
intent ("this_month", "all"), the server recomputes the dates on every request, and "All Time" is a non-empty
value so it is remembered.

`PlatformSalesService.ResolveRange(range, dateFrom, dateTo)` returns `(DateOnly? From, DateOnly? To)`:
"today" is the current date in the business time zone
(`IBusinessTimeZoneService.GetTimeZoneAsync(businessId)` applied to `DateTime.UtcNow`), not UTC. Definitions match
the Invoices/Quotations quick ranges: this_month = 1st of this month to today; last_month = whole previous month;
last_3 / last_6 = the 1st of the month 3 / 6 months ago to today; this_year = 1 Jan to today; last_year = whole
previous year; all = no bounds; custom = the given dates. Unknown or missing `range` with explicit dates is treated
as `custom`; with no dates, as `this_month`.

**Controller flow for `Index`:**
1. `ListFilterMemory.Apply(HttpContext, "platform_sales_filter_qs", "/PlatformSales")` (restore, reset, save).
2. If the request has no query string at all (first visit, or after Clear/reset), redirect to
   `/PlatformSales?range=this_month`. The redirect target has a value, so it is saved and no loop occurs. Clear
   therefore returns to This Month.
3. Resolve `platform`, resolve the range, call the service, fall back to page 1 when the page is past the end.

The quick-range buttons submit the form with their `range` value; the date inputs set `range=custom` (a small
script flips the hidden field when a date input changes).

**Shared resolver.** `PlatformSalesService.ResolveRange` is a thin wrapper over
`Portal.Infrastructure/Services/PeriodRangeResolver.cs` (already in the codebase, written for the Invoices and
Quotations pages, which had the same stale-range problem). Call
`PeriodRangeResolver.Resolve(range, dateFrom, dateTo, today, emptyDefault: "this_month")`; do not re-implement the
range definitions.

## 5. Query model

Every query shares one WHERE, built once in the repository (private builder returning the SQL fragment plus the
`SqlParameter` list, like `PurchaseRepository.BuildListFromWhere`). Fully qualified names, no table aliases.

```sql
FROM [revenue].[ExternalSalesRecord]
LEFT JOIN [revenue].[ExternalPlatform]
    ON [revenue].[ExternalSalesRecord].[ExternalPlatformId] = [revenue].[ExternalPlatform].[Id]
LEFT JOIN [revenue].[RevenueSource]
    ON [revenue].[ExternalSalesRecord].[RevenueSourceId] = [revenue].[RevenueSource].[Id]
LEFT JOIN [vat].[VatSubmissionPeriod]
    ON [revenue].[ExternalSalesRecord].[VatSubmissionPeriodId] = [vat].[VatSubmissionPeriod].[Id]
WHERE [revenue].[ExternalSalesRecord].[BusinessId] = @BusinessId
  AND [revenue].[ExternalSalesRecord].[IsActive] = 1
  {platform fragment}
  AND (@DateFrom IS NULL OR [revenue].[ExternalSalesRecord].[TransactionDate] >= @DateFrom)
  AND (@DateTo   IS NULL OR [revenue].[ExternalSalesRecord].[TransactionDate] <= @DateTo)
  AND (@VatPeriodId IS NULL OR [revenue].[ExternalSalesRecord].[VatSubmissionPeriodId] = @VatPeriodId)
  AND (@Search IS NULL OR [revenue].[ExternalSalesRecord].[InvoiceNumber] LIKE '%' + @Search + '%'
                       OR [revenue].[ExternalSalesRecord].[Description]   LIKE '%' + @Search + '%'
                       OR [revenue].[ExternalSalesRecord].[CustomerName]  LIKE '%' + @Search + '%')
```

- Date parameters are typed `SqlDbType.Date` (no time component, inclusive both ends).
- `{platform fragment}` comes from a fixed set: none, `AND ...[ExternalPlatformId] = @PlatformId`, or
  `AND ...[ExternalPlatformId] IS NULL`. No user text reaches the SQL.
- Search is escaped (`[` `%` `_`) and capped at 200 characters before binding.
- Source name expression (same rule as `VatController`): platform name, else revenue source name, else `'External'`.
- Results are read with `_context.Database.SqlQueryRaw<T>` into DTOs whose property names equal the column aliases.
  Every column that can be NULL (left joins, `CustomerName`, `Description`, `PaymentMethod`, VAT period label,
  platform name and code) is a nullable DTO property, and every aggregate is wrapped in `ISNULL(..., 0)`.
  (A non-nullable property over a NULL column throws `SqlNullValueException`, the same bug fixed earlier on Purchases.)

Queries:

1. **Summary**: `COUNT(*)` and `ISNULL(SUM(...), 0)` of Net, VAT, Total.
2. **By source**: `GROUP BY [ExternalPlatformId], [RevenueSourceId]` plus the name/code columns, same aggregates.
   Grouping on both ids keeps two different POS revenue sources from merging into one "External" row.
3. **Page**: the FR-6 columns, `ORDER BY TransactionDate DESC, Id DESC OFFSET/FETCH`, plus `COUNT(*) OVER()`.
4. **All rows** (export): same WHERE and ORDER, no paging.
5. **Trend**: `GROUP BY` year, month, and the same source key, over the 6-month window; filtered by platform and
   search only.
6. **Detail**: one record by `Id` and `BusinessId` (active or cancelled), same joins, plus `CreatedAtUtc`.

## 6. Service and DTOs

```csharp
Task<PlatformSalesPageDto> GetPageAsync(PlatformSalesFilter filter, int page, int pageSize);
Task<List<PlatformSalesRowDto>> GetAllAsync(PlatformSalesFilter filter);        // export
Task<PlatformSalesTrendDto> GetTrendAsync(PlatformSalesFilter filter);
Task<PlatformSaleDetailDto?> GetDetailAsync(int id);
(DateOnly? From, DateOnly? To) ResolveRange(string? range, DateOnly? dateFrom, DateOnly? dateTo);
```

DTOs in `Portal.Infrastructure/Models/PlatformSalesModels.cs`: `PlatformSalesFilter` (Platform id, OtherSources,
Range, DateFrom, DateTo, VatPeriodId, Search), `PlatformSalesSummaryDto`, `PlatformSalesBySourceDto`,
`PlatformSalesRowDto`, `PlatformSalesPageDto` (summary, bySource, rows, paging), `PlatformSalesTrendDto`,
`PlatformSaleDetailDto`.

The service takes the business id from `ICurrentTenantService` (empty results when 0) and clamps page and page size.
After the by-source query it:
- appends registered platforms with no rows as muted rows, but only when the platform filter is "all" (with one
  platform selected, only that row shows);
- computes share of net per row (0% when the filtered net is 0; one decimal, so rows can sum to 99.9 or 100.1,
  which is acceptable).

The trend window ends in the month of the resolved To date (current month when the range has no end), 6 months back,
zero-filled; series are the same source keys, with a fixed 8-colour palette that cycles.

## 7. Controller and views

`PlatformSalesController` (`[Authorize]`, `[ModuleAccess(PortalModules.ExternalPlatformImport)]`):

| Action | Verb | Notes |
|--------|------|-------|
| `Index(...)` | GET | flow in section 4 |
| `Detail(int id)` | GET | 404 when not found for this business |
| `ExportCsv(...)` | GET | same filters; file `platform-sales-{yyyyMMdd}.csv` |
| `AxGetMonthlyTrend(...)` | GET | JSON `{ success, data }`; `catch (Exception ex)` |

`ExportCsv` columns: Platform, Code, Invoice #, Date, Customer, Description, Payment, VAT Period, Net, VAT, Total.
The CSV is built in memory with a `StringBuilder` (a business of this size has at most thousands of rows per
period) and returned as a file; quoted fields, UTF-8 BOM, invariant numbers, ISO dates, formula-injection guard.

Views (`Views/PlatformSales/`): `Index.cshtml`, `Detail.cshtml`. Layout per the layout standards and the mockup:
topbar, mobile action bar, filter card (`mobile-filter-card`), KPI card, by-platform card, trend card, records card.
Records table follows the shared index-table mobile card pattern (`data-mobile` attributes).

The KPI card shows "From N platform(s)" (platforms with at least one row in the filter).

Script `wwwroot/js/platform-sales-trend.js`: expand/collapse with `localStorage`, fetch on first expand,
stacked Chart.js bars, currency tooltips, spinner, error and empty states (modelled on
`purchase-expense-trend.js`). Chart.js is the self-hosted `~/js/vendor/chart.umd.min.js`. The card subtitle says
"Last 6 months. Follows the platform and search filters, not the date range."

Currency symbol from the business profile, as other pages do.

## 8. Navigation

`Views/Shared/Components/ModuleNavigation/Default.cshtml`, inside the existing `if (hasExternalPlatformImportAccess)`
block, after the "Import Platform Sales" sub-item:

```cshtml
var isPlatformSalesActive = currentController.Equals("PlatformSales", StringComparison.OrdinalIgnoreCase);
<a class="nav-sub-item @(isPlatformSalesActive ? "active" : "")" asp-controller="PlatformSales" asp-action="Index">
    <span class="nav-icon">...icon...</span>
    <span class="nav-text">Platform Sales</span>
</a>
```

External Platforms management view: add "View sales" per row linking to
`/PlatformSales?platform={id}&range=all`.

## 9. Reconciliation rules

The base filter is `BusinessId` and `IsActive = 1`: exactly `ExternalSalesQueries.Active(...)` (used by Profit & Loss
and Cash Flow) and the `VatController` external section (plus its period filter). Do not add other conditions to the
summary, for example excluding records with no VAT period, or the figures stop matching.

## 10. Edge cases

- Net = 0 and VAT > 0: derived VAT rate shows a dash.
- Platform renamed after import: the current name is shown everywhere (join).
- Inactive platform: stays in the filter (labelled) and in by-platform while it has records.
- Search with `%`, `_`, `[`: escaped.
- Export with no rows: header line only.
- Trend with fewer than 6 months of data: zero-filled months.
- Saved cookie containing a `:` (for example a search term with a colon) is not restored (the shared safety check);
  the page then opens on the default.
- Saved page beyond the last page: falls back to page 1.

## 11. Review log (changes made to this design after review)

- Removed the proposed new index and the `FullSchema_Deploy.sql` change (existing index covers it; the file does not
  contain this table).
- Added the deploy-order warning and the full list of consumers that break before migration 245 runs.
- Added the `range` parameter so quick ranges stay current and "All Time" is remembered.
- Unified the platform filter parameter name to `platform` (was `platformId` in one place).
- Group by both platform id and revenue source id so POS sources do not merge.
- Specified `SqlQueryRaw` with nullable DTO properties and `ISNULL` aggregates.
- Business time zone for "today"; `SqlDbType.Date` for date parameters.
- Replaced the "streamed" export claim with the real in-memory approach and listed the export columns.
- Customer name import: fallback for a plain text "Customer" column.
- By-platform muted rows only when the platform filter is "all".
