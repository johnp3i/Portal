# Tasks: Platform Sales review page

Derived from `requirements.md` and `design.md`. No `Portal.Tests` work (decision D5).
Build check after each group: `dotnet build Portal.Web/Portal.Web.csproj -c Debug -p:RazorCompileOnBuild=true --nologo`
(write the output to a file under `build_check/` and read it; builds take 2 to 3 minutes).

**Before anything else:** the entity change in task 1 breaks Profit & Loss, Cash Flow and the VAT pages until migration 245
has run. Run it on the development database before the first local run, and on every other database before (or with)
the release.

- [ ] 1. Database and customer name capture (FR-7)
  - [ ] 1.1 Migration `245_AddCustomerNameToExternalSalesRecord.sql` exactly as in design section 2 (idempotent, `USE [Portal]`)
  - [ ] 1.2 `ExternalSalesRecord` entity property + `HasMaxLength(200)` in `ConfigureExternalSalesRecord`
  - [ ] 1.3 `ExternalSalesRecordRepository`: `[CustomerName]` in `InsertAsync` (columns and values) and in the `GetPagedAsync` column list
  - [ ] 1.4 `SalesImportRow.CustomerName`; `ParseCsvRows`: `customername` aliases, plain-text `customer` fallback, trim, 200 cap, empty to null
  - [ ] 1.5 `ConfirmImportForPlatformAsync` sets `CustomerName`
  - [ ] 1.6 Import preview view shows a Customer column
  - _FR-7_

- [ ] 2. Query layer
  - [ ] 2.1 `PlatformSalesModels.cs` (filter, DTOs; nullable properties for every nullable column)
  - [ ] 2.2 `PlatformSalesRepository`: shared WHERE builder, summary, by-source (grouped on platform id and revenue source id), page, all-rows, trend, detail; `SqlQueryRaw`; `ISNULL` aggregates; `SqlDbType.Date`
  - [ ] 2.3 `IPlatformSalesService` / `PlatformSalesService`: `ResolveRange` as a wrapper over the existing `PeriodRangeResolver` (business time zone for "today"), share of net, muted rows for registered platforms with no sales (only when platform filter is all), zero-filled trend, clamping, time zone for the detail
  - [ ] 2.4 Register repository and service in `Program.cs` (same pattern as `ExternalSalesRecordRepository`)
  - _FR-2, FR-3, FR-4, FR-5, FR-6, FR-8, FR-10, NFR-1, NFR-2, NFR-3_

- [ ] 3. Controller
  - [ ] 3.1 `PlatformSalesController.Index`: `ListFilterMemory` (cookie `platform_sales_filter_qs`), redirect to `?range=this_month` when the query is empty, stale-page fallback
  - [ ] 3.2 `Detail` (404 for other business), `ExportCsv` (design section 7 columns, BOM, invariant format, formula-injection guard), `AxGetMonthlyTrend`
  - _FR-1, FR-3, FR-8, FR-9, FR-10_

- [ ] 4. Views and script
  - [ ] 4.1 `Index.cshtml`: topbar, filter card (platform, range quick buttons that submit `range`, date inputs that set `range=custom`, VAT period, search, Filter, Clear to `?reset=1`), KPI card, by-platform card, trend card, records card, empty state, shared paging control
  - [ ] 4.2 Mobile action bar (Import Sales | Filters count | More: Export CSV) with its small per-page More-menu script; mobile card layouts
  - [ ] 4.3 `Detail.cshtml` (read-only, cancelled banner, VAT period link, back link to `/PlatformSales`)
  - [ ] 4.4 `wwwroot/js/platform-sales-trend.js` (collapsed by default, fetch on first expand, self-hosted Chart.js)
  - _FR-5, FR-6, FR-8, FR-10, FR-12_

- [ ] 5. Navigation
  - [ ] 5.1 "Platform Sales" sub-item in `ModuleNavigation/Default.cshtml` (inside the existing `hasExternalPlatformImportAccess` block, with its own active state)
  - [ ] 5.2 "View sales" action on the External Platforms management page (`/PlatformSales?platform={id}&range=all`)
  - _FR-11_

- [ ] 6. Verify
  - [ ] 6.1 Portal.Web builds with 0 errors (Razor compiled)
  - [ ] 6.2 Manual checklist (a person runs it in the browser, after migration 245):
    - Profit & Loss, Cash Flow and `/Vat/Detail` still load (they read the same table)
    - Import a CSV with a `CustomerName` column; the preview shows it; after confirming, the record shows it on the page and the detail
    - The Chaplin Pro sale (CP-2026-11-0001, net 79.00, VAT 15.01, total 94.01, 17 Nov 2026) appears with exactly those figures
    - For one VAT period, totals match the External Platform Sales section on `/Vat/Detail`
    - For the same dates, Net matches the external part of Profit & Loss revenue
    - Filters persist after opening a record and returning via the side menu; "All Time" is remembered; Clear returns to This Month
    - A quick range stays current (This Month shows the current month, not the month when it was saved)
    - A cancelled record (cancel it on the Records page) disappears from totals and lists and shows the cancelled banner on its detail link
    - Export CSV matches the filtered list; a description starting with `=` is neutralised
    - Trend card is collapsed on load, loads on expand, follows the platform filter
    - Phone width: action bar, Filters badge, card layouts
  - _NFR-1_
