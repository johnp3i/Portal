# Requirements: Platform Sales review page

Mockup (approved): `.kiro/docs/mockups/external-platform-sales-review.html`

## 1. Background

Sales imported from external platforms (Chaplin Pro, and five others) are stored in
`[revenue].[ExternalSalesRecord]`. They already feed the VAT return (External Platform Sales section on
`/Vat/Detail`), Profit & Loss (net revenue) and Cash Flow (inflow). There is no page to review them
per platform. The existing `/SalesImport/Records` page lists records but is gated by the business's
Z-report (POS) setting (`IsZReportEnabled`), so it is not available to a business that only imports
platform sales.

For 3 Inventors most income comes from external platforms, so this page is where the numbers behind
Profit & Loss, Cash Flow and the VAT return are checked.

## 2. Decisions taken

| # | Decision | Source |
|---|----------|--------|
| D1 | Store the customer name on each imported sale now, so customer retention can be analysed later. | User |
| D2 | Build a basic read-only detail view for a record. | User |
| D3 | Keep the monthly trend card (collapsed by default). | User |
| D4 | The mockup is approved as the visual design. | User |
| D5 | No test-project work. Verification is a Portal.Web build plus the manual checklist in `tasks.md`. | User (earlier instruction) |

## 3. Functional requirements

### FR-1 Page and access
- New page "Platform Sales", route `/PlatformSales`, detail at `/PlatformSales/Detail/{id}`.
- Gated by the `ExternalPlatformImport` module (same as the import page). It must NOT depend on
  `IsZReportEnabled`.
- Every query is scoped to the current business. A record id from another business returns 404.

### FR-2 Which records
- Active records only (`IsActive = 1`). Cancelled records never count in totals or lists.
- All external sales records of the business: platform imports and any POS revenue-source records.
  Records with no platform are grouped under their revenue source name, and under "External" when
  neither exists. This is the same set Profit & Loss, Cash Flow and the VAT detail page use, so the
  totals reconcile (see NFR-1).

### FR-3 Filters
- Platform: all platforms, each registered platform (active and inactive), and "Other sources (POS)".
- Period: quick ranges (This Month, Last Month, Last 3 Months, Last 6 Months, This Year, Last Year, All Time)
  or a custom Date From / Date To (inclusive, on the sale date, business time zone for "today"). The page
  keeps the chosen range itself (a `range` parameter), not fixed dates, so a remembered "This Month" is
  always the current month and a remembered "All Time" stays All Time.
- VAT period (the period each record is assigned to).
- Search: invoice number, description or customer name (case-insensitive contains, up to 200 characters;
  `[`, `%`, `_` escaped).
- First visit default: This Month.
- Filters are remembered between visits using the existing `ListFilterMemory` helper (cookie
  `platform_sales_filter_qs`). A Clear button links to `/PlatformSales?reset=1`, which forgets the saved
  filters and returns to the default (This Month).
- Mobile: a Filters badge counts applied filters.

### FR-4 Summary
Four figures over the whole filtered set (not only the current page): Net, VAT, Total, Record count
  (with "From N platform(s)", the number of platforms that have at least one record in the filter).
All aggregates use `ISNULL(SUM(...), 0)` so an empty result shows zeros.

### FR-5 By platform
- One row per source over the whole filtered set: Platform, code, Records, Net, VAT, Total, Share of
  net (percent of filtered net; 0% when the filtered net is 0).
- With the platform filter on "all", platforms that are registered but have no records in the filter show a
  muted row with dashes. With one platform selected, only that platform is shown. Inactive platforms are
  labelled "Inactive". Records with no platform are grouped by their revenue source, one row per source.
- A total row equals the Summary figures.
- Clicking a row (or "View records") applies that platform as the Platform filter.

### FR-6 Records list
- Columns: Platform, Invoice #, Date, Customer, Description, Payment, VAT Period, Net, VAT, Total.
- Newest sale date first, then highest id first (stable paging). Server-side paging, 15 per page,
  using the shared paging control.
- VAT Period shows the period label, or "Unassigned" when none.
- A 0% VAT row shows a "0% VAT" tag. Invoice # links to the detail view.
- Empty state: "No platform sales found for this period. Import a sales file to get started." with an
  Import Sales button.

### FR-7 Customer name capture (D1)
- The import already accepts a `CustomerName` column (template and contract) but discards it.
- The platform import must read it (aliases: `customername`, `customer name`, `customer_name`), trim it,
  cap it at 200 characters, treat empty as null, and store it on the record.
- The import preview shows a Customer column.
- The value is stored as typed; no matching to the `Customer` table and no normalisation now.
- Records imported before this change have no customer name and show "—". They can be refreshed by
  cancelling and re-importing (only two sales exist today).
- The legacy POS import path (`Customer` / `Customer Id` integer column) is unchanged.

### FR-8 Detail view (D2)
Read-only. Shows: platform and code, invoice number, sale date, customer name, description, payment
method, Net / VAT / Total, derived VAT rate (VAT divided by Net, "—" when Net is 0), VAT period (link
to `/Vat/Detail?periodId=` when assigned), status (Active or Cancelled), imported-on date and time in
the business time zone. A cancelled record reached by direct link shows a banner: "Cancelled. Not counted
in reports." The page has a Back to Platform Sales link that returns to the remembered filters.
No edit, cancel or restore here; those stay where they are today.

### FR-9 Export
Export CSV of the filtered records (all pages), same filters as the list. Columns: Platform, Code, Invoice #,
Date, Customer, Description, Payment, VAT Period, Net, VAT, Total. UTF-8 with BOM, invariant
number format (dot decimal), ISO dates. Cells starting with `=`, `+`, `-` or `@` are prefixed with a
single quote to prevent spreadsheet formula injection.

### FR-10 Monthly trend (D3)
- Collapsible card, collapsed by default, state remembered in `localStorage`
  (`platformSalesTrend_expanded`). Data loads on first expand.
- Stacked bar chart of Net per month per platform for the 6 calendar months ending with the month of
  the period end (current month when the period has no end). It follows the Platform and Search filters and
  ignores the date range (other than choosing the end month) and the VAT period. The card says so.
- Chart.js from the self-hosted copy `~/js/vendor/chart.umd.min.js`. No CDN.
- Spinner while loading, error message on failure, empty state when no data.

### FR-11 Navigation
- New side menu entry "Platform Sales" under External Platforms (ModuleNavigation component), next to
  "Import Platform Sales".
- The External Platforms management page gets a "View sales" action per platform opening
  `/PlatformSales?platform={id}&range=all` (All Time).

### FR-12 Mobile (at or below 768px)
Follow `.kiro/docs/mobile-action-bar-pattern.md`: `[ + Import Sales | Filters (count) | More ⋯ ]`
with Export CSV in More. The by-platform table and records table use the existing mobile card pattern.

## 4. Non-functional requirements

- **NFR-1 Reconciliation.** For the same VAT period, Net/VAT/Total here equal the External Platform Sales
  figures on `/Vat/Detail`. For the same dates, Net here equals the external part of Profit & Loss revenue.
  All three use the shared base query `ExternalSalesQueries.Active(...)`.
- **NFR-2 Performance.** Filtering, aggregation and paging run in SQL. No loading of all rows into memory
  (export excepted).
- **NFR-3 Security.** Parameterised SQL only; search wildcards escaped; business scope on every query;
  GET-only pages; export neutralises formula injection.
- **NFR-4 Conventions.** `AxGet...` naming for AJAX actions, `catch (Exception ex)`, full table names without
  aliases in SQL, SweetAlert2 and BlockUI for AJAX feedback, layout standards (filter card, then content
  cards, 22px / 24px spacing).

## 5. Out of scope

- Editing, cancelling or restoring records (stay on `/SalesImport/Records`).
- Customer analytics or retention reports (this work only captures the data).
- Linking imported customer names to the `Customer` table.
- Changing Profit & Loss, Cash Flow or the VAT return.
- Any work in `Portal.Tests` (D5).

## 6. Open points for the user

1. `/SalesImport/Records` is still gated by `IsZReportEnabled`, so a business without that setting cannot
   cancel or restore an imported record. Should cancel/restore also be available from the new detail view
   later?
2. Records imported before this work have no customer name. Is cancelling and re-importing acceptable?
