# Implementation Plan: External platform sales in review page, P&L and Cash Flow

Artifacts: `.agents/tasks/external-sales/` (task.json, context.json, features/FEAT-001.json, FEAT-002.json). Work in the checkout `C:\Users\user\Documents\GitHub\Portal` (no worktree). `Portal.Web/Views/Home/Index.cshtml` already has an unrelated uncommitted change: do not stage it.

## Findings

**Existing page check (outcome A).** `SalesImport/Records` (`SalesImportController.Records`, `Views/SalesImport/Records.cshtml`) lists records and has a platform filter and date range. It is inadequate: (1) no totals (net, VAT, total, count) and no per-platform breakdown; (2) no VAT-period filter, so it cannot be reconciled with Vat/Detail, which selects by `VatSubmissionPeriodId`; (3) it passes `includeInactive: true`, so cancelled rows are listed (struck through) beside active ones; (4) it redirects to `Revenue/Dashboard` unless `BusinessProfile.IsZReportEnabled`, and sits under `ModuleAccess(ZReportImport)`, so an external-platform-only business may not reach it; (5) no link from the External Platforms nav item or the ExternalPlatform page (only from SalesImport/Index "View Records"). Decision: keep Records as the cancel/restore screen and add a new review page at `GET /ExternalPlatform/Sales` (new action `Sales` in `ExternalPlatformController`, already `ModuleAccess(ExternalPlatformImport)`, not tied to the Z-report flag). Reachable from the "External Platforms" menu group (new sub item in `Views/Shared/Components/ModuleNavigation/Default.cshtml`, next to "Import Platform Sales"), a button on ExternalPlatform/Index, and a link from Vat/Detail's External Platform Sales section.

**Rules reused from Vat/Detail** (`VatController.cs` ~l.356): `BusinessId == businessId && IsActive && VatSubmissionPeriodId == periodId`; source label = `ExternalPlatform.Name`, else `RevenueSource.Name`, else "External". `ExternalSalesRecord` rows include both platform rows (`ExternalPlatformId` set) and legacy POS-source rows (`RevenueSourceId` set); VAT counts both, so P&L, Cash Flow and the review page count both too (grouped by source label). P&L/review use `TransactionDate` for date ranges, not VAT period.

**Investigation (1) double counting / omission.**
- P&L revenue today = `SUM(Payment.Amount)` for non-voided, top-level payments by `PaymentDateUtc` (`PnlService.ComputeRevenueAsync`). It is one function feeding Summary KPI, YoY trend, PDF, AJAX `AxGetPnlData` and `ComputeSnapshotAsync` (Weekly Financial Snapshot email). So one change covers all P&L surfaces. Payments are gross (VAT-inclusive); external uses NET per the user's decision. This mixing is by instruction; report it.
- Nothing in P&L or Cash Flow reads `ExternalSalesRecord` or `RevenueSummary` (Z-reports) today: no existing double count. External rows are never linked to Invoices/Payments (the import only writes `revenue.ExternalSalesRecord`), so adding them cannot double count Portal invoices.
- Z-report revenue (`RevenueSummary.TotalGross`) is added to the Dashboard monthly charts (`DashboardService.GetRevenueCollectedAsync`, `GetInvoicedVsCollectedAsync`) when `IsZReportEnabled`, but is omitted from P&L and Cash Flow. Report as an existing gap; do not change it.
- Dashboard does NOT include `ExternalSalesRecord`.

**Investigation (2) other "total revenue/income" consumers (list only, do not change):** Dashboard `GetRevenueCollectedAsync` and `GetInvoicedVsCollectedAsync` (payments + Z-reports, no external); Dashboard KPI queries (`GetKpiDataAsync`, invoice-based); Weekly Financial Snapshot (`FinancialSnapshotComposer`, uses `PnlService.ComputeSnapshotAsync`: WILL change because it shares `ComputeRevenueAsync`, "Collected this week" and "Net this week" now include external net; this keeps the digest equal to P&L; flag in final report); Cash Flow dashboard widget (`GetWidgetDataAsync` calls `GetProjectionAsync`: will change, consistent); `RevenueController`/Receivables (invoice-based); Product/Customer insights (invoice lines). VAT reports already include external VAT (`VatSubmissionService`, `VatIntegrationService`).

**Investigation (3) IsActive.** Every new query filters `IsActive == true`. Existing `GetPagedAsync(includeInactive:true)` is used only by Records (cancel/restore), unchanged.

**Investigation (4) tenant isolation.** `ExternalSalesRecord` has a global query filter on `CurrentBusinessId`, but `ComputeSnapshotAsync(businessId, ...)` runs in background jobs with no tenant. So the new shared query helper uses `IgnoreQueryFilters()` plus an explicit `BusinessId == businessId` on `ExternalSalesRecords`, and (for platform names) filters platforms by `BusinessId` too. Tests seed two businesses and assert isolation.

**Cash Flow treatment (decision).** `CashFlowService.GetProjectionAsync` is a forward projection (30/60/90 days): inflows = outstanding issued invoices placed at adjusted due date; outflows = 6-month per-category monthly average spread /30 per day, categories with fewer than 2 months of data excluded; starting balance is a manually entered figure. Applying "cash on sale date" literally would add nothing, because imported sales are in the past and are already inside the manual starting balance, so the page would not change and reconciliation (c) could not hold. Treatment chosen, mirroring the outflow model and using the user's amount basis (TOTAL incl. VAT, like purchases' `TotalAmount` and invoice `TotalAmount`):
1. Run-rate inflow: per source (platform or revenue source), over `TransactionDate` in `[today-6 months, today)`, `monthlyAverage = SUM(TotalAmount) / distinct (year,month) with data`; sources with fewer than 2 distinct months are excluded (same rule as outflows); horizon amount = `Round(monthlyAverage/30*daysAhead, 2)`, added per day (`monthlyAverage/30`) for days > 0 like outflows.
2. Dated inflow: active records with `TransactionDate` in `[today, today+daysAhead]` are added on their own date at `TotalAmount` (this is the user's "sale date" assumption for any record that falls inside the horizon). The two windows do not overlap, so there is no double count.
`TotalInflows` = invoice inflows + external run-rate + external dated. New DTO list `ExternalInflows` for the UI. Reconciliation (c) is therefore: inflow increase = external run-rate horizon amount + dated total. Report this to the user as a deliberate departure from a literal sale-date reading, and note that platform payout timing is not known. Credit notes are not subtracted in existing invoice inflows (existing gap vs financial-conventions); not touched here, mention in report.
Cash Flow view still loads Chart.js from a CDN (pre-existing); no chart is added, leave as is.

## Steps (two features, run in order; FEAT-002 needs FEAT-001's shared helper)

- [ ] 1. Shared query helper. Create `Portal.Infrastructure/Services/ExternalSalesQueries.cs`: static class with `Active(PortalDbContext db, int businessId)` returning `db.ExternalSalesRecords.IgnoreQueryFilters().Where(r => r.BusinessId == businessId && r.IsActive)` and `InRange(query, DateOnly start, DateOnly end)` (`TransactionDate >= start && <= end`).
      Files: Portal.Infrastructure/Services/ExternalSalesQueries.cs
      Verify: `dotnet build Portal.Infrastructure/Portal.Infrastructure.csproj --nologo` to a log under build_check\, 0 errors.

- [ ] 2. P&L revenue. In `PnlService.ComputeRevenueAsync` add `SUM(NetAmount)` from `ExternalSalesQueries.Active(...)` in range to the payments sum; update the `PnlSummaryDto.Revenue` XML doc and the class summary. No other change: Summary, trend (`ComputeTrendAsync` calls the same method), PDF, AJAX and snapshot all follow.
      Files: Portal.Infrastructure/Services/PnlService.cs, Portal.Infrastructure/Models/Pnl/PnlSummaryDto.cs
      Verify: tests in step 3.

- [ ] 3. P&L tests. Add `Portal.Tests/Integration/PnlServiceExternalSalesTests.cs` using the InMemory `PortalDbContext` + `Mock<ICurrentTenantService>` pattern from `Portal.Tests/Integration/VatIntegrationServiceTests.cs`. Cases: revenue = payments + active external net (example 79.00/15.01/94.01 on 2026-11-17 adds 79.00, not 94.01); `IsActive=false` excluded; other business excluded; record outside range excluded; previous-year trend includes external; `ComputeSnapshotAsync` with a tenant mock returning a different business id still sees the explicit business's external rows.
      Files: Portal.Tests/Integration/PnlServiceExternalSalesTests.cs
      Verify: `dotnet test Portal.Tests/Portal.Tests.csproj --filter "FullyQualifiedName~Pnl" --nologo` all pass (existing Pnl property tests are pure computations and unaffected).

- [ ] 4. Cash Flow service and DTO. In `CashFlowService.GetProjectionAsync` add the run-rate and dated external inflows described above; add `ExternalInflowDto` (SourceName, AverageMonthlyAmount, MonthsOfData, ProjectedAmount, DatedAmount) in `Models/CashFlow/` and `ExternalInflows` on `CashFlowProjectionDto`; add run-rate/30 and dated amounts into the daily running balance loop; include in `TotalInflows`.
      Files: Portal.Infrastructure/Services/CashFlowService.cs, Portal.Infrastructure/Models/CashFlow/CashFlowProjectionDto.cs, Portal.Infrastructure/Models/CashFlow/ExternalInflowDto.cs
      Verify: tests in step 5.

- [ ] 5. Cash Flow tests. Add `Portal.Tests/Integration/CashFlowServiceExternalSalesTests.cs` (same InMemory pattern). Cases: 2+ months of history yields run-rate = SUM/distinct months and `TotalInflows` rises by `Round(avg/30*daysAhead,2)`; 1 month of history excluded; inactive and other-business rows excluded; record dated inside horizon adds `TotalAmount` on its date and is not in the run-rate; record dated today counted once; projected balance equals starting + invoice inflows + external - outflows.
      Files: Portal.Tests/Integration/CashFlowServiceExternalSalesTests.cs
      Verify: `dotnet test Portal.Tests/Portal.Tests.csproj --filter "FullyQualifiedName~CashFlow" --nologo` pass.

- [ ] 6. Cash Flow view. In `Views/CashFlow/Index.cshtml` update `renderFlow` ("from N invoices" text to include external sources), `renderInflows` (extra rows/section "Platform sales (6-month average)" with source, monthly average, months of data, projected amount, plus dated rows), the `showKpiInfo('inflows')` text, and empty-state text. Keep existing BlockUI/Swal patterns. No new chart.
      Files: Portal.Web/Views/CashFlow/Index.cshtml
      Verify: `dotnet build Portal.Web/Portal.Web.csproj -c Debug -p:RazorCompileOnBuild=true --nologo` 0 errors.

- [ ] 7. Review service. Create `IExternalSalesReviewService` + `ExternalSalesReviewService` (Portal.Infrastructure/Services) with `GetReviewAsync(businessId, platformId?, dateFrom?, dateTo?, vatPeriodId?, page, pageSize)` returning rows (date, invoice number, source label, net, VAT, total, VAT period label) for the page, overall totals (net, VAT, total, count) and per-source totals, all computed in the database over the full filtered set (not the page) from `ExternalSalesQueries.Active`. Source label rule identical to VatController. Register `AddScoped<IExternalSalesReviewService, ExternalSalesReviewService>()` in `Portal.Web/Program.cs` near `ISalesImportService` (l.305). Add models in `Portal.Infrastructure/Models/`.
      Files: Portal.Infrastructure/Services/IExternalSalesReviewService.cs, ExternalSalesReviewService.cs, Portal.Infrastructure/Models/ExternalSalesReviewModels.cs, Portal.Web/Program.cs
      Verify: tests in step 8.

- [ ] 8. Review service tests. Add `Portal.Tests/Integration/ExternalSalesReviewServiceTests.cs`: the Chaplin Pro example (net 79.00, VAT 15.01, total 94.01, 2026-11-17, `VatSubmissionPeriodId` 1013) appears with exactly those figures for platform filter, date filter and VAT-period filter; totals equal the sum of the same rows the VatController query selects (`BusinessId && IsActive && VatSubmissionPeriodId == periodId`); inactive excluded; other business excluded; per-platform totals sum to overall totals; paging does not change totals.
      Files: Portal.Tests/Integration/ExternalSalesReviewServiceTests.cs
      Verify: `dotnet test Portal.Tests/Portal.Tests.csproj --filter "FullyQualifiedName~ExternalSales" --nologo` pass.

- [ ] 9. Review page. Add `Sales` action (GET, params platformId, dateFrom, dateTo, vatPeriodId, page) to `ExternalPlatformController` (inject `IExternalSalesReviewService`, `ICurrentTenantService`, VAT period list from `PortalDbContext.VatSubmissionPeriods` filtered by BusinessId, ordered by `PeriodStartDate` desc), plus `Views/ExternalPlatform/Sales.cshtml`. Page: topbar; filter card (`margin-bottom:22px`, platform select with "All platforms", VAT period select, From/To dates, quick-period buttons as in Records.cshtml, Filter/Clear); totals card (overall net/VAT/total/count KPI tiles + per-platform table with a grand-total row); records table card with `_PagingControl` like Records; empty state inside the card; money as `€` + `N2` (use the business currency symbol if one is already available the way P&L does). Read `.kiro/docs/mobile-action-bar-pattern.md` first and apply its pattern. Read-only page: no AJAX, so no BlockUI; no native alerts. Link "Manage / cancel records" to `/SalesImport/Records`.
      Files: Portal.Web/Controllers/ExternalPlatformController.cs, Portal.Web/Views/ExternalPlatform/Sales.cshtml
      Verify: `dotnet build Portal.Web/Portal.Web.csproj -c Debug -p:RazorCompileOnBuild=true --nologo` 0 errors.

- [ ] 10. Navigation links. Add sub item "Platform Sales" in `Views/Shared/Components/ModuleNavigation/Default.cshtml` (after "Import Platform Sales", same `hasExternalPlatformImportAccess` block, active when controller is ExternalPlatform and action is Sales; keep the existing "External Platforms" item active only for Index); add "Platform Sales" button to `Views/ExternalPlatform/Index.cshtml` header; add "Review these sales" link (`/ExternalPlatform/Sales?vatPeriodId=@Model.PeriodId`; use the actual period-id property of `VatSubmissionDetailViewModel`) in the External Platform Sales section of `Views/Vat/Detail.cshtml`.
      Files: the three views above
      Verify: full build (step 11 command) 0 errors.

- [ ] 11. Final verification. `dotnet build Portal.Web/Portal.Web.csproj -c Debug -p:RazorCompileOnBuild=true --nologo` (0 errors; MSB3021/MSB3027 copy errors from a running app are not compile errors), `dotnet build Portal.Tests/Portal.Tests.csproj`, then `dotnet test Portal.Tests/Portal.Tests.csproj --filter "FullyQualifiedName~Pnl|FullyQualifiedName~CashFlow|FullyQualifiedName~ExternalSales|FullyQualifiedName~Vat"`. Redirect output to `build_check\*.txt` and read the file (terminal often returns no output).

## Reconciliation checks
(a) P&L revenue = previous revenue + SUM(NetAmount) of active external rows in range: steps 2-3. (b) Review totals for platform + period equal Vat/Detail rows for the same period; example row 79.00/15.01/94.01: step 8. (c) Cash Flow inflow rises by run-rate horizon amount + dated total: step 5.

## Final report must state
No mockup was built (offered, unanswered). Cash Flow uses run-rate + dated treatment instead of literal sale-date (reason above). P&L now mixes gross payments and net external by instruction. Weekly Financial Snapshot and the Cash Flow dashboard widget change as a consequence. Z-report revenue still absent from P&L/Cash Flow and external still absent from Dashboard charts. Existing invoice inflows ignore credit notes. Cash Flow page still uses CDN Chart.js.

## Digest
- `Portal.Infrastructure/Services/PnlService.cs`: `private async Task<decimal> ComputeRevenueAsync(DateOnly startDate, DateOnly endDate, int businessId)` (~l.153-170): payments sum via `_dbContext.Payments`; used by `GetSummaryAsync`, `ComputeSnapshotAsync`, `ComputeTrendAsync`. Covered by new `PnlServiceExternalSalesTests`; existing `Pnl*PropertyTests` are pure-computation. Class has ctor `(PortalDbContext, ICurrentTenantService)`.
- `Portal.Infrastructure/Services/CashFlowService.cs`: `GetProjectionAsync(int businessId, int daysAhead = 30, int[]? excludedInvoiceIds = null)`; outflow block (6-month average, `distinctMonths < 2` skip, `/30m`), daily loop `for (int day = 0; day <= daysAhead; day++)`, `totalInflows = inflows.Sum(...)`, returns `CashFlowProjectionDto`. Ctor `(PortalDbContext)`.
- `Portal.Infrastructure/Models/CashFlow/CashFlowProjectionDto.cs`: add `ExternalInflows`.
- `Portal.Web/Views/CashFlow/Index.cshtml`: JS `renderFlow`, `renderInflows`, `renderKpi`, `showKpiInfo`; loads `/CashFlow/AxGetProjection` (camelCase JSON: `data.inflows`, `data.totalInflows`).
- `Portal.Web/Controllers/ExternalPlatformController.cs`: add `Sales`; ctor currently only `IExternalPlatformService`.
- `Portal.Web/Views/ExternalPlatform/Index.cshtml` (header buttons at l.13-15), `Views/Vat/Detail.cshtml` (External Platform Sales section l.195-245), `Views/Shared/Components/ModuleNavigation/Default.cshtml` (l.289-305).
- `Portal.Web/Program.cs` l.301-309: scoped registrations for sales import services.
- Pattern files: `Views/SalesImport/Records.cshtml` (filters, quick periods, paging), `Controllers/VatController.cs` l.354-384 (rules), `Portal.Tests/Integration/VatIntegrationServiceTests.cs` (InMemory pattern).
- Verified by reading only; nothing built or run yet. Build: `dotnet build Portal.Web/Portal.Web.csproj -c Debug -p:RazorCompileOnBuild=true --nologo`. Tests: `dotnet test Portal.Tests/Portal.Tests.csproj`. Migrations: none needed (no schema change).
