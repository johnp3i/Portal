using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Services;
using Portal.Web.Models;
using Portal.Web.Security;
using Portal.Web.Services;
using PuppeteerSharp;
using PuppeteerSharp.Media;

namespace Portal.Web.Controllers;

[Authorize]
[ModuleAccess(PortalModules.Invoice)]
public class InvoiceController : Controller
{
    private readonly IInvoiceService _invoiceService;
    private readonly IInvoiceSectionService _sectionService;
    private readonly ICurrentTenantService _tenantService;
    private readonly ICustomerService _customerService;
    private readonly ILogoService _logoService;
    private readonly IBusinessService _businessService;
    private readonly BusinessPaymentDetailRepository _paymentDetailRepository;
    private readonly IInvoiceSharingService _sharingService;
    private readonly IInvoiceAcceptanceService _acceptanceService;
    private readonly IDocumentDuplicationService _duplicationService;
    private readonly IDocumentSoftDeleteService _softDeleteService;
    private readonly VatSubmissionPeriodRepository _vatPeriodRepository;
    private readonly IViewRenderService _viewRenderService;
    private readonly IInvoicePdfService _invoicePdfService;
    private readonly IInvoiceExcelService _invoiceExcelService;
    private readonly IPaymentInstructionsService _paymentInstructionsService;
    private readonly IPlanCheckService _planCheckService;
    private readonly IPermissionService _permissionService;
    private readonly IProductPriceTierService _priceTierService;
    private readonly ProductRepository _productRepository;
    private readonly IProductAutocompleteService _autocompleteService;
    private readonly ICreditNoteService _creditNoteService;
    private readonly PortalDbContext _dbContext;
    private readonly MembershipDbContext _membershipDbContext;
    private readonly IBusinessTimeZoneService _businessTimeZoneService;
    private readonly ILogger<InvoiceController> _logger;

    public InvoiceController(
        IInvoiceService invoiceService,
        IInvoiceSectionService sectionService,
        ICurrentTenantService tenantService,
        ICustomerService customerService,
        ILogoService logoService,
        IBusinessService businessService,
        BusinessPaymentDetailRepository paymentDetailRepository,
        IInvoiceSharingService sharingService,
        IInvoiceAcceptanceService acceptanceService,
        IDocumentDuplicationService duplicationService,
        IDocumentSoftDeleteService softDeleteService,
        VatSubmissionPeriodRepository vatPeriodRepository,
        IViewRenderService viewRenderService,
        IInvoicePdfService invoicePdfService,
        IInvoiceExcelService invoiceExcelService,
        IPaymentInstructionsService paymentInstructionsService,
        IPlanCheckService planCheckService,
        IPermissionService permissionService,
        IProductPriceTierService priceTierService,
        ProductRepository productRepository,
        IProductAutocompleteService autocompleteService,
        ICreditNoteService creditNoteService,
        PortalDbContext dbContext,
        MembershipDbContext membershipDbContext,
        IBusinessTimeZoneService businessTimeZoneService,
        ILogger<InvoiceController> logger)
    {
        _invoiceService = invoiceService;
        _sectionService = sectionService;
        _tenantService = tenantService;
        _customerService = customerService;
        _logoService = logoService;
        _businessService = businessService;
        _paymentDetailRepository = paymentDetailRepository;
        _sharingService = sharingService;
        _acceptanceService = acceptanceService;
        _duplicationService = duplicationService;
        _softDeleteService = softDeleteService;
        _vatPeriodRepository = vatPeriodRepository;
        _viewRenderService = viewRenderService;
        _invoicePdfService = invoicePdfService;
        _invoiceExcelService = invoiceExcelService;
        _paymentInstructionsService = paymentInstructionsService;
        _planCheckService = planCheckService;
        _permissionService = permissionService;
        _priceTierService = priceTierService;
        _productRepository = productRepository;
        _autocompleteService = autocompleteService;
        _creditNoteService = creditNoteService;
        _dbContext = dbContext;
        _membershipDbContext = membershipDbContext;
        _businessTimeZoneService = businessTimeZoneService;
        _logger = logger;
    }

    /// <summary>
    /// Product/line-item autocomplete for the invoice line-item modal. Gated by the Invoice module
    /// so invoice users always have access, and backed by the same IProductAutocompleteService the
    /// quotation modal uses (searches the Product catalog plus historical invoice/quotation lines).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> AxGetProductAutocomplete(string query)
    {
        try
        {
            var results = await _autocompleteService.SearchAsync(query ?? string.Empty);
            return Json(results);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Invoice product autocomplete failed for query {Query}", query);
            return Json(new List<Portal.Infrastructure.Models.AutocompleteResultDto>());
        }
    }

    [HttpGet]
    public async Task<IActionResult> Index(int? status, int? financialStatus, int? customer, string? search, int? vatPeriodId, DateOnly? dateFrom, DateOnly? dateTo, int page = 1, string? range = null)
    {
        // Remember the user's filters between visits (open an invoice, come back: still filtered).
        var restoreUrl = Portal.Web.Services.ListFilterMemory.Apply(HttpContext, "invoice_filter_qs", "/Invoice");
        if (restoreUrl != null)
            return Redirect(restoreUrl);

        // A quick range is remembered by NAME and turned into dates on every request, so a remembered
        // "This Month" is always the current month. Only "custom" uses the dates the user typed.
        var tz = await _businessTimeZoneService.GetTimeZoneAsync(_tenantService.CurrentBusinessId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz));
        var resolvedPeriod = PeriodRangeResolver.Resolve(range, dateFrom, dateTo, today);
        dateFrom = resolvedPeriod.From;
        dateTo = resolvedPeriod.To;
        ViewBag.Range = resolvedPeriod.Range;

        var pagedResult = await _invoiceService.GetInvoicesPagedAsync(status, financialStatus, customer, search, page, vatPeriodId: vatPeriodId, dateFrom: dateFrom, dateTo: dateTo);

        // A remembered page can be past the end once data changes (e.g. invoices removed): fall back to page 1.
        if (page > 1 && pagedResult.Items.Count == 0 && pagedResult.TotalCount > 0)
        {
            page = 1;
            pagedResult = await _invoiceService.GetInvoicesPagedAsync(status, financialStatus, customer, search, page, vatPeriodId: vatPeriodId, dateFrom: dateFrom, dateTo: dateTo);
        }
        var customers = await _customerService.GetCustomersAsync(null, true);
        var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);
        var vatPeriods = await _vatPeriodRepository.GetAllByBusinessIdAsync(_tenantService.CurrentBusinessId);

        // Load acceptance status for invoices that have active shares
        var invoiceIds = pagedResult.Items.Select(i => i.Id).ToList();
        var activeShares = new Dictionary<int, int>(); // invoiceId → shareId
        foreach (var invoiceId in invoiceIds)
        {
            var share = await _sharingService.GetActiveShareByInvoiceIdAsync(invoiceId);
            if (share != null)
                activeShares[invoiceId] = share.Id;
        }

        if (activeShares.Count > 0)
        {
            var acceptedShareIds = await _acceptanceService.GetAcceptedShareIdsAsync(activeShares.Values);
            foreach (var item in pagedResult.Items)
            {
                if (activeShares.TryGetValue(item.Id, out var shareId))
                {
                    item.AcceptanceStatus = acceptedShareIds.Contains(shareId) ? "accepted" : "awaiting";
                }
            }
        }

        // Enrich deleted rows with the deleter's display name (resolved from the Membership DB) and
        // the deletion time in the business's local timezone. Batched — no per-row DB calls.
        await EnrichDeletedInvoiceDisplayAsync(pagedResult.Items);

        ViewBag.PagedResult = pagedResult;
        ViewBag.SearchTerm = search;
        ViewBag.StatusFilter = status;
        ViewBag.FinancialStatusFilter = financialStatus;
        ViewBag.CustomerFilter = customer;
        ViewBag.Customers = customers;
        ViewBag.CurrencySymbol = profile?.CurrencySymbol ?? "€";
        ViewBag.VatPeriods = vatPeriods;
        ViewBag.VatPeriodFilter = vatPeriodId;
        ViewBag.DateFrom = dateFrom?.ToString("yyyy-MM-dd");
        ViewBag.DateTo = dateTo?.ToString("yyyy-MM-dd");
        ViewBag.Statuses = new List<InvoiceStatusType>
        {
            new() { Id = 1, Name = "Draft" },
            new() { Id = 2, Name = "Issued" },
            new() { Id = 3, Name = "Cancelled" }
        };
        ViewBag.FinancialStatuses = new List<InvoiceFinancialStatusType>
        {
            new() { Id = 1, Name = "Unpaid" },
            new() { Id = 2, Name = "Partially Paid" },
            new() { Id = 3, Name = "Paid" },
            new() { Id = 4, Name = "Overdue" },
            new() { Id = 5, Name = "Written Off" }
        };

        return View(pagedResult.Items);
    }

    [HttpGet]
    public async Task<IActionResult> ExportCsv(int? status, int? financialStatus, int? customer, string? search, int? vatPeriodId, DateOnly? dateFrom, DateOnly? dateTo)
    {
        var invoices = await _invoiceService.GetInvoicesFilteredAsync(status, financialStatus, customer, search, vatPeriodId, dateFrom, dateTo);
        var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);
        var currencySymbol = profile?.CurrencySymbol ?? "€";

        var csv = new StringBuilder();
        csv.AppendLine("Invoice Number,Customer,Invoice Date,Due Date,Total Amount,Status,Financial Status");
        foreach (var inv in invoices)
        {
            csv.AppendLine($"\"{inv.InvoiceNumber}\",\"{inv.CustomerName}\",{inv.InvoiceDate:yyyy-MM-dd},{inv.DueDate:yyyy-MM-dd},{inv.TotalAmount:F2},\"{inv.StatusName}\",\"{inv.FinancialStatusName}\"");
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
        return File(bytes, "text/csv", $"invoices-export-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
    }

    [HttpGet]
    public async Task<IActionResult> ExportPdf(int? status, int? financialStatus, int? customer, string? search, int? vatPeriodId, DateOnly? dateFrom, DateOnly? dateTo)
    {
        var invoices = await _invoiceService.GetInvoicesFilteredAsync(status, financialStatus, customer, search, vatPeriodId, dateFrom, dateTo);
        var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);
        var currencySymbol = profile?.CurrencySymbol ?? "€";

        var model = new InvoiceExportPdfModel
        {
            Invoices = invoices,
            CurrencySymbol = currencySymbol,
            GeneratedAt = DateTime.Now
        };

        var html = await _viewRenderService.RenderViewToStringAsync("~/Views/Invoice/_ExportPdf.cshtml", model);

        await new BrowserFetcher().DownloadAsync();

        await using var browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
        });

        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync(html, new NavigationOptions
        {
            WaitUntil = new[] { WaitUntilNavigation.Networkidle0 }
        });

        var pdfBytes = await page.PdfDataAsync(new PdfOptions
        {
            Landscape = true,
            Format = PaperFormat.A4,
            PrintBackground = true,
            MarginOptions = new MarginOptions
            {
                Top = "10mm",
                Bottom = "10mm",
                Left = "10mm",
                Right = "10mm"
            }
        });

        return File(pdfBytes, "application/pdf", $"invoices-export-{DateTime.Now:yyyyMMdd-HHmmss}.pdf");
    }

    [HttpGet]
    public async Task<IActionResult> Detail(int id)
    {
        var invoice = await _invoiceService.GetInvoiceByIdAsync(id);
        if (invoice == null) return NotFound();

        var lines = await _invoiceService.GetInvoiceLinesAsync(id);
        var sections = await _sectionService.GetByInvoiceIdAsync(id);
        var customer = await _customerService.GetCustomerByIdAsync(invoice.CustomerId);

        var statusNames = new Dictionary<int, string>
        {
            { 1, "Draft" }, { 2, "Issued" }, { 3, "Cancelled" }
        };

        var financialStatusNames = new Dictionary<int, string>
        {
            { 1, "Unpaid" }, { 2, "Partially Paid" }, { 3, "Paid" },
            { 4, "Overdue" }, { 5, "Written Off" }, { 6, "Payment Onboard" }
        };

        ViewBag.Invoice = invoice;
        ViewBag.Lines = lines;
        ViewBag.Sections = sections;
        ViewBag.CustomerName = customer?.Name ?? "Unknown";
        ViewBag.CustomerEmail = customer?.Email ?? "";
        ViewBag.StatusName = statusNames.GetValueOrDefault(invoice.InvoiceStatusTypeId, "Unknown");
        ViewBag.FinancialStatusName = financialStatusNames.GetValueOrDefault(invoice.InvoiceFinancialStatusTypeId, "Unknown");

        // Edit eligibility: Draft, or Issued with no settlement and an unfiled VAT period.
        var editEligibility = await _invoiceService.GetEditEligibilityAsync(id);
        ViewBag.CanEdit = editEligibility.CanEdit;

        var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);
        ViewBag.CurrencySymbol = profile?.CurrencySymbol ?? "€";

        // Load VAT period label separately (navigation property is not eager-loaded by raw SQL query)
        if (invoice.VatSubmissionPeriodId.HasValue)
        {
            var vatPeriod = await _vatPeriodRepository.GetByIdAndBusinessIdAsync(
                invoice.VatSubmissionPeriodId.Value, _tenantService.CurrentBusinessId);
            if (vatPeriod != null)
                invoice.VatSubmissionPeriod = vatPeriod;
        }

        // Load acceptance status for the invoice share
        var activeShare = await _sharingService.GetActiveShareByInvoiceIdAsync(id);
        if (activeShare != null)
        {
            var acceptance = await _acceptanceService.GetByInvoiceShareIdAsync(activeShare.Id);
            if (acceptance != null)
            {
                ViewBag.AcceptanceStatus = "accepted";
                ViewBag.AcceptedAtUtc = acceptance.AcceptedAtUtc;
            }
            else
            {
                ViewBag.AcceptanceStatus = "awaiting";
            }
        }
        else
        {
            ViewBag.AcceptanceStatus = null;
        }

        // Payment Instructions override state for per-invoice toggle
        ViewBag.IsBusinessPaymentInstructionsEnabled = await _paymentInstructionsService.IsEnabledForBusinessAsync(_tenantService.CurrentBusinessId);

        // Check if user's plan includes payment reminder module
        ViewBag.HasPaymentReminderAccess = await _planCheckService.IsModuleInPlanAsync(PortalModules.PaymentReminderManual);

        // Payment Schedule section data
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? string.Empty;
        var isScheduleInPlan = await _planCheckService.IsModuleInPlanAsync(PortalModules.SchedulePayments);
        var hasSchedulePermission = isScheduleInPlan && await _permissionService.GetAccessLevelAsync(userId, PortalModules.SchedulePayments, _tenantService.CurrentBusinessId) != "none";
        ViewData["InvoiceId"] = id;
        ViewData["HasSchedulePermission"] = hasSchedulePermission;
        // Compute actual outstanding balance. A "still owed" figure must subtract EVERY
        // settlement mechanism, not just payments: applied credit notes reduce the balance
        // exactly as payments do (see financial-conventions steering). Omitting them over-states
        // the balance for any invoice reduced by a credit note.
        //   OutstandingBalance = TotalAmount − valid Payments − applied Credit Notes
        var totalPaid = await _dbContext.Payments
            .Where(p => p.InvoiceId == id && p.BusinessId == _tenantService.CurrentBusinessId && !p.IsVoided)
            .SumAsync(p => (decimal?)p.Amount) ?? 0m;

        // Applied (non-voided) credit notes for this invoice, scoped to the tenant via the
        // parent CreditNote.BusinessId — the authoritative join used across the app
        // (CreditNoteRepository.GetTotalAppliedCreditAsync / DashboardService).
        var appliedCredits = await (
            from app in _dbContext.CreditNoteApplications
            join cn in _dbContext.CreditNotes on app.CreditNoteId equals cn.Id
            where app.InvoiceId == id
                  && !app.IsVoided
                  && cn.BusinessId == _tenantService.CurrentBusinessId
            orderby app.AppliedAtUtc
            select new Portal.Infrastructure.Models.AppliedCreditNoteDto
            {
                CreditNoteId = cn.Id,
                CreditNoteNumber = cn.CreditNoteNumber,
                AmountApplied = app.AmountApplied,
                AppliedAtUtc = app.AppliedAtUtc
            }).ToListAsync();

        var totalCredited = appliedCredits.Sum(c => c.AmountApplied);
        var outstandingBalance = invoice.TotalAmount - totalPaid - totalCredited;

        ViewData["OutstandingBalance"] = outstandingBalance;
        ViewData["InvoiceNumber"] = invoice.InvoiceNumber;
        ViewData["ScheduleCurrencySymbol"] = profile?.CurrencySymbol ?? "€";

        // Payment Summary section data
        ViewBag.TotalPaid = totalPaid;
        ViewBag.TotalCredited = totalCredited;
        ViewBag.AppliedCreditNotes = appliedCredits;
        ViewBag.OutstandingBalance = outstandingBalance;

        // Load payment history for display
        var paymentHistory = await _dbContext.Payments
            .Where(p => p.InvoiceId == id && p.BusinessId == _tenantService.CurrentBusinessId)
            .OrderByDescending(p => p.PaymentDateUtc)
            .Select(p => new { p.Id, p.PaymentDateUtc, p.Amount, p.IsVoided, p.Reference, p.PaymentMethodTypeId })
            .ToListAsync();

        var paymentMethodNames = await _dbContext.PaymentMethodTypes
            .Where(pmt => pmt.IsActive)
            .ToDictionaryAsync(pmt => pmt.Id, pmt => pmt.Name);

        ViewBag.PaymentHistory = paymentHistory.Select(p => new Portal.Infrastructure.Models.PaymentHistoryDto
        {
            Id = p.Id,
            PaymentDateUtc = p.PaymentDateUtc,
            Amount = p.Amount,
            PaymentMethodName = paymentMethodNames.GetValueOrDefault(p.PaymentMethodTypeId, "Unknown"),
            Reference = p.Reference,
            IsVoided = p.IsVoided
        }).ToList();

        return View(invoice);
    }

    [HttpGet]
    public async Task<IActionResult> Create()
    {
        var customers = await _customerService.GetCustomersAsync(null, true);
        ViewBag.Customers = customers;
        return View();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(int customerId, DateOnly invoiceDate, DateOnly dueDate,
        string? notes, bool isGrandTotalShown, List<CreateInvoiceLineDto> lines,
        List<CreateInvoiceSectionDto>? sections)
    {
        try
        {
            var invoice = await _invoiceService.CreateInvoiceAsync(customerId, invoiceDate, dueDate,
                notes, isGrandTotalShown, lines, sections);
            return RedirectToAction(nameof(Detail), new { id = invoice.Id });
        }
        catch (ArgumentException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
            var customers = await _customerService.GetCustomersAsync(null, true);
            ViewBag.Customers = customers;
            return View();
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Index));
        }
    }

    [HttpGet]
    public async Task<IActionResult> Preview(int id, bool print = false)
    {
        var invoice = await _invoiceService.GetInvoiceByIdAsync(id);
        if (invoice == null) return NotFound();

        var lines = await _invoiceService.GetInvoiceLinesAsync(id);
        var sections = await _sectionService.GetByInvoiceIdAsync(id);
        var customer = await _customerService.GetCustomerByIdAsync(invoice.CustomerId);
        var logos = await _logoService.GetByBusinessIdAsync(_tenantService.CurrentBusinessId);
        var primaryLogo = logos.FirstOrDefault(l => l.IsPrimary) ?? logos.FirstOrDefault();
        var business = await _businessService.GetBusinessByIdAsync(_tenantService.CurrentBusinessId);
        var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);
        var paymentDetails = await _paymentDetailRepository.GetByBusinessIdAsync(_tenantService.CurrentBusinessId);
        var appliedCreditNotes = await _creditNoteService.GetAppliedCreditNotesForInvoiceAsync(id, _tenantService.CurrentBusinessId);

        ViewBag.Invoice = invoice;
        ViewBag.Lines = lines;
        ViewBag.Sections = sections;
        ViewBag.CustomerName = customer?.Name ?? "Unknown";
        ViewBag.LogoUrl = primaryLogo?.PublicUrl;
        ViewBag.BusinessName = business?.Name ?? "";
        ViewBag.Profile = profile;
        ViewBag.PaymentDetails = paymentDetails;
        ViewBag.AppliedCreditNotes = appliedCreditNotes;
        ViewBag.AutoPrint = print;

        return View(invoice);
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var invoice = await _invoiceService.GetInvoiceByIdAsync(id);
        if (invoice == null) return NotFound();

        // Editable when Draft, or Issued with no settlement and an unfiled VAT period.
        var eligibility = await _invoiceService.GetEditEligibilityAsync(id);
        if (!eligibility.CanEdit)
        {
            if (eligibility.Reason != null) TempData["Error"] = eligibility.Reason;
            return RedirectToAction(nameof(Detail), new { id });
        }

        var lines = await _invoiceService.GetInvoiceLinesAsync(id);
        var sections = await _sectionService.GetByInvoiceIdAsync(id);
        var customers = await _customerService.GetCustomersAsync(null, true);
        var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);

        // Surface an informational note in the Edit view when the invoice has already been shared/accepted.
        var activeShare = await _sharingService.GetActiveShareByInvoiceIdAsync(id);
        var hasBeenShared = activeShare != null;

        ViewBag.Lines = lines;
        ViewBag.Sections = sections;
        ViewBag.Customers = customers;
        ViewBag.CurrencySymbol = profile?.CurrencySymbol ?? "€";
        ViewBag.IsIssued = eligibility.IsIssued;
        ViewBag.HasBeenShared = hasBeenShared;

        return View(invoice);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, string invoiceNumber, int customerId, DateOnly invoiceDate, DateOnly dueDate,
        string? notes, bool isGrandTotalShown, bool isQuotationReferenceShown)
    {
        try
        {
            await _invoiceService.UpdateInvoiceAsync(id, customerId, invoiceDate, dueDate, notes, isGrandTotalShown, isQuotationReferenceShown, invoiceNumber);
            return RedirectToAction(nameof(Detail), new { id });
        }
        catch (ArgumentException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
            var invoice = await _invoiceService.GetInvoiceByIdAsync(id);
            if (invoice == null) return NotFound();

            var lines = await _invoiceService.GetInvoiceLinesAsync(id);
            var sections = await _sectionService.GetByInvoiceIdAsync(id);
            var customers = await _customerService.GetCustomersAsync(null, true);
            var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);

            ViewBag.Lines = lines;
            ViewBag.Sections = sections;
            ViewBag.Customers = customers;
            ViewBag.CurrencySymbol = profile?.CurrencySymbol ?? "€";

            return View(invoice);
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Detail), new { id });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ConvertFromQuotation(int quotationId)
    {
        try
        {
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.Identity?.Name ?? string.Empty;
            var invoice = await _invoiceService.ConvertFromQuotationAsync(quotationId, userId);
            return RedirectToAction(nameof(Detail), new { id = invoice.Id });
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
            return Redirect($"/Quotation/Detail/{quotationId}");
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Duplicate(int id)
    {
        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
            var duplicate = await _duplicationService.DuplicateInvoiceAsync(id, userId);
            return Json(new { success = true, redirectUrl = Url.Action("Detail", new { id = duplicate.Id }) });
        }
        catch (InvalidOperationException ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> TransitionStatus(int invoiceId, int newStatusId)
    {
        try
        {
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.Identity?.Name ?? string.Empty;
            await _invoiceService.TransitionStatusAsync(invoiceId, newStatusId, userId);
            return Json(new { success = true });
        }
        catch (InvalidOperationException ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddLine(int invoiceId, string description, decimal quantity,
        decimal unitPrice, decimal vatRate, decimal discount, string discountType,
        decimal? costPrice, string? referenceUrl, string? subtitle, int? invoiceSectionId,
        string? productCode = null, bool isReverseCharge = false, int? productPriceTierId = null)
    {
        try
        {
            var line = await _invoiceService.AddLineAsync(invoiceId, description, quantity,
                unitPrice, vatRate, discount, discountType, costPrice, referenceUrl, subtitle, invoiceSectionId,
                productCode, isReverseCharge: isReverseCharge, productPriceTierId: productPriceTierId);
            return Json(new { success = true, lineId = line.Id });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateLine(int lineId, string description, decimal quantity,
        decimal unitPrice, decimal vatRate, decimal discount, string discountType,
        decimal? costPrice, string? referenceUrl, string? subtitle, int? invoiceSectionId,
        bool isReverseCharge = false)
    {
        try
        {
            await _invoiceService.UpdateLineAsync(lineId, description, quantity,
                unitPrice, vatRate, discount, discountType, costPrice, referenceUrl, subtitle, invoiceSectionId,
                isReverseCharge: isReverseCharge);
            return Json(new { success = true });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveLine(int lineId)
    {
        try
        {
            await _invoiceService.RemoveLineAsync(lineId);
            return Json(new { success = true });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddSection(int invoiceId, string name, string? description,
        string columnConfiguration, string sectionType, bool isEmphasized,
        string? accentColor, string? label, bool isTotalsTableShown)
    {
        try
        {
            await _sectionService.AddSectionAsync(invoiceId, name, description,
                columnConfiguration, sectionType, isEmphasized, accentColor, label, isTotalsTableShown);
            return Json(new { success = true });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateSection(int sectionId, string name, string? description,
        string? notes, string? columnConfiguration, string? sectionType, bool? isEmphasized,
        string? accentColor, string? label, bool? isTotalsTableShown)
    {
        try
        {
            await _sectionService.UpdateSectionAsync(sectionId, name, description, notes,
                columnConfiguration, sectionType, isEmphasized, accentColor, label, isTotalsTableShown);
            return Json(new { success = true });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveSection(int sectionId, int invoiceId)
    {
        try
        {
            await _sectionService.RemoveSectionAsync(sectionId, invoiceId);
            return Json(new { success = true });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReorderSections(int invoiceId, List<int> orderedSectionIds)
    {
        await _sectionService.ReorderSectionsAsync(invoiceId, orderedSectionIds);
        return Json(new { success = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MoveLineToSection(int lineId, int? targetSectionId)
    {
        await _sectionService.MoveLineToSectionAsync(lineId, targetSectionId);
        return Json(new { success = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReorderLines(List<int> orderedLineIds)
    {
        await _sectionService.ReorderLinesAsync(orderedLineIds);
        return Json(new { success = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Share(int invoiceId, DateTimeOffset? expiresAtUtc, bool sendEmail = false, string? recipientEmail = null)
    {
        try
        {
            var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                ?? User.Identity?.Name ?? string.Empty;

            var expiration = expiresAtUtc ?? DateTimeOffset.UtcNow.AddDays(7);

            var share = await _sharingService.ShareAsync(invoiceId, expiration, sendEmail, userId, recipientEmail);
            var shareUrl = $"/invoice-view/{share.ShareToken}";

            return Json(new { success = true, shareUrl, token = share.ShareToken, expiresAt = share.ExpiresAtUtc });
        }
        catch (ArgumentException ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpGet]
    public async Task<IActionResult> GetActiveShare(int invoiceId)
    {
        var share = await _sharingService.GetActiveShareByInvoiceIdAsync(invoiceId);
        if (share == null)
            return Json(new { hasActiveShare = false });

        return Json(new {
            hasActiveShare = true,
            shareUrl = $"/invoice-view/{share.ShareToken}",
            expiresAt = share.ExpiresAtUtc,
            customerEmail = share.CustomerEmail
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Invoice, AccessLevels.Full)]
    public async Task<IActionResult> SoftDelete(int id)
    {
        try
        {
            var userId = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
            var result = await _softDeleteService.SoftDeleteInvoiceAsync(id, userId);

            if (result.Success)
                return Json(new { success = true, message = "Invoice deleted successfully." });

            return Json(new { success = false, message = result.Message });
        }
        catch (Exception)
        {
            return Json(new { success = false, message = "An unexpected error occurred while deleting the invoice." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Invoice, AccessLevels.Full)]
    public async Task<IActionResult> ReassignVatPeriod(int invoiceId, int targetPeriodId)
    {
        var result = await _invoiceService.ReassignVatPeriodAsync(invoiceId, targetPeriodId);
        return Json(new { success = result.Success, message = result.Message });
    }

    [HttpGet]
    public async Task<IActionResult> GetReassignmentImpact(int invoiceId, int targetPeriodId)
    {
        var result = await _invoiceService.GetReassignmentImpactAsync(invoiceId, targetPeriodId);
        if (!result.Success)
            return Json(new { success = false, message = result.Message });
        return Json(new { success = true, data = result.Data });
    }

    [HttpGet]
    public async Task<IActionResult> GetUnsubmittedPeriods(int invoiceId)
    {
        var periods = await _invoiceService.GetUnsubmittedPeriodsAsync(invoiceId);
        return Json(periods);
    }

    [HttpGet]
    public async Task<IActionResult> AxGetDownloadPdf(int id)
    {
        var invoice = await _invoiceService.GetInvoiceByIdAsync(id);
        if (invoice == null || invoice.BusinessId != _tenantService.CurrentBusinessId)
        {
            return NotFound();
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var pdfBytes = await _invoicePdfService.GenerateAsync(id, cts.Token);
            var filename = GenerateInvoicePdfFilename(invoice.InvoiceNumber);
            return File(pdfBytes, "application/pdf", filename);
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("PDF generation timed out for invoice {InvoiceId}", id);
            return StatusCode(500, new { success = false, message = "PDF generation timed out. Please try again." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to generate PDF for invoice {InvoiceId}", id);
            return StatusCode(500, new { success = false, message = "Failed to generate PDF. Please try again." });
        }
    }

    /// <summary>
    /// Downloads a single invoice as an .xlsx workbook. Unlike the PDF, the Excel export has no
    /// pagination, so long invoices never split items/sections across pages — this is the
    /// print-friendly alternative requested by customers who struggled with the PDF layout.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> AxGetDownloadExcel(int id)
    {
        var invoice = await _invoiceService.GetInvoiceByIdAsync(id);
        if (invoice == null || invoice.BusinessId != _tenantService.CurrentBusinessId)
        {
            return NotFound();
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var excelBytes = await _invoiceExcelService.GenerateAsync(id, cts.Token);
            var filename = GenerateInvoiceExcelFilename(invoice.InvoiceNumber);
            return File(excelBytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                filename);
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("Excel generation timed out for invoice {InvoiceId}", id);
            return StatusCode(500, new { success = false, message = "Excel generation timed out. Please try again." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to generate Excel for invoice {InvoiceId}", id);
            return StatusCode(500, new { success = false, message = "Failed to generate Excel. Please try again." });
        }
    }

    /// <summary>
    /// Sets the per-invoice payment instructions override.
    /// Value: null = follow business default, 1 = force show, 0 = force hide.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostSetPaymentInstructionsOverride(int invoiceId, byte? overrideValue)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;
            var invoice = await _dbContext.Invoices
                .FirstOrDefaultAsync(i => i.Id == invoiceId && i.BusinessId == businessId);

            if (invoice == null)
                return Json(new { success = false, message = "Invoice not found." });

            invoice.PaymentInstructionsOverride = overrideValue;
            await _dbContext.SaveChangesAsync();

            return Json(new { success = true, message = "Payment instructions setting updated." });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = "Failed to update setting." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostApplyBulkDiscount(int invoiceId, string discountType, decimal discountValue)
    {
        try
        {
            var result = await _invoiceService.ApplyBulkDiscountAsync(invoiceId, discountType, discountValue);
            return Json(new { success = true, data = result.Totals });
        }
        catch (ArgumentException ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = "An unexpected error occurred." });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostRemoveBulkDiscount(int invoiceId)
    {
        try
        {
            var result = await _invoiceService.RemoveBulkDiscountAsync(invoiceId);
            return Json(new { success = true, data = result.Totals });
        }
        catch (InvalidOperationException ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = "An unexpected error occurred." });
        }
    }

    [HttpGet]
    public async Task<IActionResult> AxGetProductTiersForSelection(int? productId = null, string? productCode = null, string? description = null)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;
            var profile = await _businessService.GetBusinessProfileAsync(businessId);
            var currencySymbol = profile?.CurrencySymbol ?? "€";

            // Resolve productId from productCode, then description if not provided directly
            int resolvedProductId;
            if (productId.HasValue && productId.Value > 0)
            {
                resolvedProductId = productId.Value;
            }
            else if (!string.IsNullOrWhiteSpace(productCode))
            {
                var product = await _productRepository.GetByProductCodeAndBusinessIdAsync(productCode.Trim(), businessId);
                if (product == null)
                    return Json(new { success = true, data = new { hasTiers = false, defaultTierId = (int?)null, currencySymbol, tiers = new List<object>() } });
                resolvedProductId = product.Id;
            }
            else if (!string.IsNullOrWhiteSpace(description))
            {
                var product = await _productRepository.GetByDescriptionAndBusinessIdAsync(description.Trim(), businessId);
                if (product == null)
                    return Json(new { success = true, data = new { hasTiers = false, defaultTierId = (int?)null, currencySymbol, tiers = new List<object>() } });
                resolvedProductId = product.Id;
            }
            else
            {
                return Json(new { success = true, data = new { hasTiers = false, defaultTierId = (int?)null, currencySymbol, tiers = new List<object>() } });
            }

            var tiers = await _priceTierService.GetActiveTiersForProductAsync(resolvedProductId, businessId);

            var hasTiers = tiers.Count > 0;
            int? defaultTierId = tiers.FirstOrDefault(t => t.IsDefault)?.Id;

            var tierOptions = tiers.Select(t => new
            {
                id = t.Id,
                tierName = t.TierName,
                sellingPrice = t.SellingPrice,
                costPrice = t.CostPrice,
                isDefault = t.IsDefault
            }).ToList();

            return Json(new
            {
                success = true,
                data = new
                {
                    hasTiers,
                    defaultTierId,
                    currencySymbol,
                    tiers = tierOptions
                }
            });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = "An unexpected error occurred." });
        }
    }

    /// <summary>
    /// Populates DeletedByName (from the Membership DB) and DeletedAtLocalDisplay (business-local
    /// time) on soft-deleted invoice rows. Resolves names in a single batched query (no N+1) and
    /// the timezone once. Never throws — display enrichment must not break the list.
    /// </summary>
    private async Task EnrichDeletedInvoiceDisplayAsync(IEnumerable<InvoiceListDto> items)
    {
        var deletedRows = items.Where(i => i.IsDeleted).ToList();
        if (deletedRows.Count == 0)
            return;

        try
        {
            // Resolve the deleter display names in one batch (Membership DB — separate from Portal DB).
            var userIds = deletedRows
                .Where(r => !string.IsNullOrEmpty(r.DeletedByUserId))
                .Select(r => r.DeletedByUserId!)
                .Distinct()
                .ToList();

            var namesById = new Dictionary<string, string>();
            if (userIds.Count > 0)
            {
                namesById = await _membershipDbContext.Users
                    .Where(u => userIds.Contains(u.Id))
                    .Select(u => new { u.Id, u.FirstName, u.LastName })
                    .ToDictionaryAsync(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim());
            }

            // Resolve the business timezone once.
            var tz = await _businessTimeZoneService.GetTimeZoneAsync(_tenantService.CurrentBusinessId);

            foreach (var row in deletedRows)
            {
                row.DeletedByName = !string.IsNullOrEmpty(row.DeletedByUserId)
                    && namesById.TryGetValue(row.DeletedByUserId, out var name)
                    && !string.IsNullOrWhiteSpace(name)
                        ? name
                        : "Unknown";

                if (row.DeletedAtUtc.HasValue)
                {
                    var local = TimeZoneInfo.ConvertTimeFromUtc(
                        DateTime.SpecifyKind(row.DeletedAtUtc.Value, DateTimeKind.Utc), tz);
                    row.DeletedAtLocalDisplay = local.ToString("dd MMM yyyy HH:mm");
                }
            }
        }
        catch (Exception ex)
        {
            // Display-only enrichment; on any failure leave names/times unset rather than break the list.
            _logger.LogWarning(ex, "Failed to enrich deleted-invoice display metadata.");
        }
    }

    private static string GenerateInvoicePdfFilename(string invoiceNumber)
    {
        var invalidChars = new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
        var sanitized = new string(invoiceNumber.Where(c => !invalidChars.Contains(c)).ToArray());
        if (string.IsNullOrWhiteSpace(sanitized))
            return "INV-download.pdf";
        return $"INV-{sanitized}.pdf";
    }

    private static string GenerateInvoiceExcelFilename(string invoiceNumber)
    {
        var invalidChars = new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
        var sanitized = new string(invoiceNumber.Where(c => !invalidChars.Contains(c)).ToArray());
        if (string.IsNullOrWhiteSpace(sanitized))
            return "INV-download.xlsx";
        return $"INV-{sanitized}.xlsx";
    }
}
