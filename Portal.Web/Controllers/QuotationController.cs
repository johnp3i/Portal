using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Services;
using Portal.Infrastructure.Services.Sales;
using Portal.Web.Models;
using Portal.Web.Security;

namespace Portal.Web.Controllers;

[Authorize]
[ModuleAccess(PortalModules.Quotation)]
public class QuotationController : Controller
{
    private readonly IQuotationService _quotationService;
    private readonly ICustomerService _customerService;
    private readonly IProposalService _proposalService;
    private readonly ILogoService _logoService;
    private readonly ICurrentTenantService _tenantService;
    private readonly QuotationContactRepository _contactRepository;
    private readonly IProposalSectionService _sectionService;
    private readonly IInvoiceService _invoiceService;
    private readonly IBusinessService _businessService;
    private readonly IDocumentDuplicationService _duplicationService;
    private readonly IDocumentSoftDeleteService _softDeleteService;
    private readonly ProductRepository _productRepository;
    private readonly IProposalAcceptanceService _acceptanceService;
    private readonly IProposalPdfService _proposalPdfService;
    private readonly ILeadRequestService _leadRequestService;
    private readonly IProductPriceTierService _priceTierService;
    private readonly ILogger<QuotationController> _logger;

    public QuotationController(
        IQuotationService quotationService,
        ICustomerService customerService,
        IProposalService proposalService,
        ILogoService logoService,
        ICurrentTenantService tenantService,
        QuotationContactRepository contactRepository,
        IProposalSectionService sectionService,
        IInvoiceService invoiceService,
        IBusinessService businessService,
        IDocumentDuplicationService duplicationService,
        IDocumentSoftDeleteService softDeleteService,
        ProductRepository productRepository,
        IProposalAcceptanceService acceptanceService,
        IProposalPdfService proposalPdfService,
        ILeadRequestService leadRequestService,
        IProductPriceTierService priceTierService,
        ILogger<QuotationController> logger)
    {
        _quotationService = quotationService;
        _customerService = customerService;
        _proposalService = proposalService;
        _logoService = logoService;
        _tenantService = tenantService;
        _contactRepository = contactRepository;
        _sectionService = sectionService;
        _invoiceService = invoiceService;
        _businessService = businessService;
        _duplicationService = duplicationService;
        _softDeleteService = softDeleteService;
        _productRepository = productRepository;
        _acceptanceService = acceptanceService;
        _proposalPdfService = proposalPdfService;
        _leadRequestService = leadRequestService;
        _priceTierService = priceTierService;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Index(int? status, int? customer, DateTime? dateFrom, DateTime? dateTo, string? search, int page = 1, string? range = null)
    {
        // Remember the user's filters between visits (open a quotation, come back: still filtered).
        var restoreUrl = Portal.Web.Services.ListFilterMemory.Apply(HttpContext, "quotation_filter_qs", "/Quotation");
        if (restoreUrl != null)
            return Redirect(restoreUrl);

        // A quick range is remembered by NAME and turned into dates on every request, so a remembered
        // "This Month" is always the current month. Only "custom" uses the dates the user typed.
        // The time zone service is resolved lazily (this controller is also built without an HttpContext).
        var tzService = HttpContext?.RequestServices.GetService(typeof(IBusinessTimeZoneService)) as IBusinessTimeZoneService;
        var nowUtc = DateTime.UtcNow;
        var localNow = tzService != null
            ? TimeZoneInfo.ConvertTimeFromUtc(nowUtc, await tzService.GetTimeZoneAsync(_tenantService.CurrentBusinessId))
            : nowUtc;
        var resolvedPeriod = PeriodRangeResolver.Resolve(
            range,
            dateFrom.HasValue ? DateOnly.FromDateTime(dateFrom.Value) : null,
            dateTo.HasValue ? DateOnly.FromDateTime(dateTo.Value) : null,
            DateOnly.FromDateTime(localNow));
        dateFrom = resolvedPeriod.From?.ToDateTime(TimeOnly.MinValue);
        dateTo = resolvedPeriod.To?.ToDateTime(TimeOnly.MinValue);

        var pagedQuotations = await _quotationService.GetQuotationsPagedAsync(status, customer, dateFrom, dateTo, search, page);

        // A remembered page can be past the end once data changes: fall back to page 1.
        if (page > 1 && pagedQuotations.Items.Count == 0 && pagedQuotations.TotalCount > 0)
        {
            page = 1;
            pagedQuotations = await _quotationService.GetQuotationsPagedAsync(status, customer, dateFrom, dateTo, search, page);
        }
        var customers = await _customerService.GetCustomersAsync(null, true);
        var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);

        // Load acceptance status for quotations that have active shares
        var quotationIds = pagedQuotations.Items.Select(q => q.Id).ToList();
        var activeShares = new Dictionary<int, int>(); // quotationId → shareId
        foreach (var quotationId in quotationIds)
        {
            var share = await _proposalService.GetActiveShareByQuotationIdAsync(quotationId);
            if (share != null)
                activeShares[quotationId] = share.Id;
        }

        if (activeShares.Count > 0)
        {
            var acceptedShareIds = await _acceptanceService.GetAcceptedShareIdsAsync(activeShares.Values);
            foreach (var item in pagedQuotations.Items)
            {
                if (activeShares.TryGetValue(item.Id, out var shareId))
                {
                    item.AcceptanceStatus = acceptedShareIds.Contains(shareId) ? "accepted" : "awaiting";
                }
            }
        }

        var viewModel = new QuotationListViewModel
        {
            PagedQuotations = pagedQuotations,
            Quotations = pagedQuotations.Items,
            StatusFilter = status,
            CustomerFilter = customer,
            DateFrom = dateFrom,
            DateTo = dateTo,
            Range = resolvedPeriod.Range,
            SearchTerm = search,
            Customers = customers,
            Statuses = new List<QuotationStatusType>
            {
                new() { Id = 1, Name = "Draft" },
                new() { Id = 2, Name = "Sent" },
                new() { Id = 3, Name = "Accepted" },
                new() { Id = 4, Name = "Converted" },
                new() { Id = 5, Name = "Archived" }
            }
        };

        ViewBag.CurrencySymbol = profile?.CurrencySymbol ?? "€";

        return View(viewModel);
    }

    [HttpGet]
    public async Task<IActionResult> Create(int? leadRequestId, int? customerId)
    {
        var customers = await _customerService.GetCustomersAsync(null, true);
        var viewModel = new QuotationCreateViewModel
        {
            Customers = customers,
            LeadRequestId = leadRequestId,
            // Pre-select the customer when arriving from a lead (asp-for marks the matching option).
            CustomerId = customerId ?? 0
        };
        return View(viewModel);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> Create(QuotationCreateViewModel model)
    {
        if (!ModelState.IsValid)
        {
            model.Customers = await _customerService.GetCustomersAsync(null, true);
            return View(model);
        }

        try
        {
            var quotation = await _quotationService.CreateQuotationAsync(model.CustomerId, model.ValidUntil, model.Notes);

            // Link to lead if created from Lead Detail
            if (model.LeadRequestId.HasValue)
            {
                await _leadRequestService.LinkProposalAsync(model.LeadRequestId.Value, quotation.Id);
            }

            return RedirectToAction(nameof(Edit), new { id = quotation.Id });
        }
        catch (ArgumentException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
            model.Customers = await _customerService.GetCustomersAsync(null, true);
            return View(model);
        }
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var quotation = await _quotationService.GetQuotationByIdAsync(id);
        if (quotation == null) return NotFound();

        if (quotation.QuotationStatusTypeId != 1 && quotation.QuotationStatusTypeId != 2)
        {
            return RedirectToAction(nameof(Detail), new { id });
        }

        var lines = await _quotationService.GetQuotationLinesAsync(id);
        var customers = await _customerService.GetCustomersAsync(null, true);
        var contacts = await _contactRepository.GetByBusinessIdAsync(_tenantService.CurrentBusinessId);
        var sections = await _sectionService.GetByQuotationIdAsync(id);

        // Build DisplayLines with derived ProductTypeName from linked products
        var displayLines = await BuildDisplayLinesAsync(lines);

        var viewModel = new QuotationEditViewModel
        {
            Id = quotation.Id,
            Reference = quotation.Reference,
            CustomerId = quotation.CustomerId,
            ValidUntil = quotation.ValidUntil,
            Notes = quotation.Notes,
            QuotationContactId = quotation.QuotationContactId,
            IsGrandTotalShown = quotation.IsGrandTotalShown,
            QuotationStatusTypeId = quotation.QuotationStatusTypeId,
            Lines = lines,
            DisplayLines = displayLines,
            Sections = sections,
            Subtotal = quotation.Subtotal,
            TaxAmount = quotation.TaxAmount,
            TotalAmount = quotation.TotalAmount,
            Customers = customers,
            Contacts = contacts
        };

        var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);
        ViewBag.CurrencySymbol = profile?.CurrencySymbol ?? "€";

        return View(viewModel);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> Edit(int id, QuotationEditViewModel model)
    {
        if (!ModelState.IsValid)
        {
            var quotation = await _quotationService.GetQuotationByIdAsync(id);
            if (quotation == null) return NotFound();

            model.Id = id;
            model.Reference = quotation.Reference;
            model.Lines = await _quotationService.GetQuotationLinesAsync(id);
            model.DisplayLines = await BuildDisplayLinesAsync(model.Lines);
            model.Sections = await _sectionService.GetByQuotationIdAsync(id);
            model.Subtotal = quotation.Subtotal;
            model.TaxAmount = quotation.TaxAmount;
            model.TotalAmount = quotation.TotalAmount;
            model.Customers = await _customerService.GetCustomersAsync(null, true);
            return View(model);
        }

        try
        {
            await _quotationService.UpdateQuotationAsync(id, model.CustomerId, model.ValidUntil, model.Notes, model.QuotationContactId, model.IsGrandTotalShown, model.Reference);
            return RedirectToAction(nameof(Detail), new { id });
        }
        catch (ArgumentException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
            var q = await _quotationService.GetQuotationByIdAsync(id);
            model.Id = id;
            model.Reference = q?.Reference ?? string.Empty;
            model.Lines = await _quotationService.GetQuotationLinesAsync(id);
            model.DisplayLines = await BuildDisplayLinesAsync(model.Lines);
            model.Sections = await _sectionService.GetByQuotationIdAsync(id);
            model.Subtotal = q?.Subtotal ?? 0;
            model.TaxAmount = q?.TaxAmount ?? 0;
            model.TotalAmount = q?.TotalAmount ?? 0;
            model.Customers = await _customerService.GetCustomersAsync(null, true);
            return View(model);
        }
        catch (InvalidOperationException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
            var q = await _quotationService.GetQuotationByIdAsync(id);
            model.Id = id;
            model.Reference = q?.Reference ?? string.Empty;
            model.Lines = await _quotationService.GetQuotationLinesAsync(id);
            model.DisplayLines = await BuildDisplayLinesAsync(model.Lines);
            model.Sections = await _sectionService.GetByQuotationIdAsync(id);
            model.Subtotal = q?.Subtotal ?? 0;
            model.TaxAmount = q?.TaxAmount ?? 0;
            model.TotalAmount = q?.TotalAmount ?? 0;
            model.Customers = await _customerService.GetCustomersAsync(null, true);
            return View(model);
        }
    }

    [HttpGet]
    public async Task<IActionResult> Detail(int id)
    {
        var quotation = await _quotationService.GetQuotationByIdAsync(id);
        if (quotation == null) return NotFound();

        var lines = await _quotationService.GetQuotationLinesAsync(id);
        var customer = await _customerService.GetCustomerByIdAsync(quotation.CustomerId);

        var transitions = _quotationService.GetValidTransitions();
        var availableTransitions = transitions.TryGetValue(quotation.QuotationStatusTypeId, out var targets)
            ? targets
            : new List<int>();

        var statusNames = new Dictionary<int, string>
        {
            { 1, "Draft" }, { 2, "Sent" }, { 3, "Accepted" }, { 4, "Converted" }, { 5, "Archived" }
        };

        // Share dialog data
        var logos = await _logoService.GetByBusinessIdAsync(_tenantService.CurrentBusinessId);
        var sections = await _sectionService.GetByQuotationIdAsync(id);
        ViewBag.Logos = logos;
        ViewBag.Sections = sections;
        ViewBag.QuotationId = id;
        ViewBag.DefaultExpiration = DateTimeOffset.UtcNow.AddDays(3);
        ViewBag.CustomerEmail = customer?.Email ?? "";

        var profile = await _businessService.GetBusinessProfileAsync(_tenantService.CurrentBusinessId);
        ViewBag.CurrencySymbol = profile?.CurrencySymbol ?? "€";

        var viewModel = new QuotationDetailViewModel
        {
            Quotation = quotation,
            Lines = lines,
            CustomerName = customer?.Name ?? "Unknown",
            StatusName = statusNames.GetValueOrDefault(quotation.QuotationStatusTypeId, "Unknown"),
            IsExpired = _quotationService.IsExpired(quotation),
            AvailableTransitions = availableTransitions
        };

        // Acceptance status
        var activeShare = await _proposalService.GetActiveShareByQuotationIdAsync(id);
        if (activeShare != null)
        {
            var acceptance = await _acceptanceService.GetByProposalShareIdAsync(activeShare.Id);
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

        return View(viewModel);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> TransitionStatus(int id, int newStatusId)
    {
        try
        {
            var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? string.Empty;
            await _quotationService.TransitionStatusAsync(id, newStatusId, userId);
        }
        catch (InvalidOperationException)
        {
            // Redirect back to detail — error will be visible from status not changing
        }

        return RedirectToAction(nameof(Detail), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> ConvertToInvoice(int quotationId)
    {
        try
        {
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.Identity?.Name ?? string.Empty;
            var newInvoice = await _invoiceService.ConvertFromQuotationAsync(quotationId, userId);
            return Redirect($"/Invoice/Detail/{newInvoice.Id}");
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Detail), new { id = quotationId });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> CreateContact(int quotationId, string contactName, string? contactEmail, string? contactPhone)
    {
        if (string.IsNullOrWhiteSpace(contactName))
        {
            TempData["LineError"] = "Contact name is required.";
            return RedirectToAction(nameof(Edit), new { id = quotationId });
        }

        var contact = new Portal.Infrastructure.Entities.QuotationContact
        {
            BusinessId = _tenantService.CurrentBusinessId,
            Name = contactName.Trim(),
            Email = contactEmail?.Trim(),
            TelephoneNumber = contactPhone?.Trim(),
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow
        };

        await _contactRepository.InsertAsync(contact);
        TempData["Success"] = $"Contact '{contactName}' added.";

        return RedirectToAction(nameof(Edit), new { id = quotationId });
    }

    [HttpPost("Quotation/AddLine/{quotationId}")]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> AddLine(int quotationId, QuotationLineFormViewModel model)
    {
        if (!ModelState.IsValid)
        {
            if (IsAjaxRequest())
                return Json(new { success = false, message = "Validation failed" });

            return RedirectToAction(nameof(Edit), new { id = quotationId });
        }

        try
        {
            await _quotationService.AddLineAsync(quotationId, model.Description, model.Quantity, model.UnitPrice, model.VatRate, model.ReferenceUrl, model.Discount, model.DiscountType, model.Subtitle, costPrice: model.CostPrice, productCode: model.ProductCode, isReverseCharge: model.IsReverseCharge, proposalSectionId: model.ProposalSectionId, productPriceTierId: model.ProductPriceTierId);
        }
        catch (ArgumentException ex)
        {
            if (IsAjaxRequest())
                return Json(new { success = false, message = ex.Message });

            TempData["LineError"] = ex.Message;
            return RedirectToAction(nameof(Edit), new { id = quotationId });
        }
        catch (InvalidOperationException ex)
        {
            if (IsAjaxRequest())
                return Json(new { success = false, message = ex.Message });

            TempData["LineError"] = ex.Message;
            return RedirectToAction(nameof(Edit), new { id = quotationId });
        }

        if (IsAjaxRequest())
            return Json(new { success = true });

        return RedirectToAction(nameof(Edit), new { id = quotationId });
    }

    [HttpPost("Quotation/UpdateLine/{quotationId}/{lineId}")]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> UpdateLine(int quotationId, int lineId, QuotationLineFormViewModel model)
    {
        if (!ModelState.IsValid)
        {
            if (IsAjaxRequest())
                return Json(new { success = false, message = "Validation failed" });

            return RedirectToAction(nameof(Edit), new { id = quotationId });
        }

        try
        {
            await _quotationService.UpdateLineAsync(lineId, model.Description, model.Quantity, model.UnitPrice, model.VatRate, model.ReferenceUrl, model.Discount, model.DiscountType, model.Subtitle, costPrice: model.CostPrice, isReverseCharge: model.IsReverseCharge);
        }
        catch (ArgumentException ex)
        {
            if (IsAjaxRequest())
                return Json(new { success = false, message = ex.Message });

            TempData["LineError"] = ex.Message;
            return RedirectToAction(nameof(Edit), new { id = quotationId });
        }
        catch (InvalidOperationException ex)
        {
            if (IsAjaxRequest())
                return Json(new { success = false, message = ex.Message });

            TempData["LineError"] = ex.Message;
            return RedirectToAction(nameof(Edit), new { id = quotationId });
        }

        if (IsAjaxRequest())
            return Json(new { success = true });

        return RedirectToAction(nameof(Edit), new { id = quotationId });
    }

    [HttpPost("Quotation/RemoveLine/{quotationId}/{lineId}")]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> RemoveLine(int quotationId, int lineId)
    {
        try
        {
            await _quotationService.RemoveLineAsync(lineId);

            var isAjax = Request.Headers["X-Requested-With"] == "XMLHttpRequest";
            if (isAjax)
                return Json(new { success = true });

            return RedirectToAction(nameof(Edit), new { id = quotationId });
        }
        catch (InvalidOperationException ex)
        {
            var isAjax = Request.Headers["X-Requested-With"] == "XMLHttpRequest";
            if (isAjax)
                return Json(new { success = false, message = ex.Message });

            TempData["LineError"] = ex.Message;
            return RedirectToAction(nameof(Edit), new { id = quotationId });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> Preview(int id, List<int> heroLogoIds, int? metaLogoId)
    {
        try
        {
            // POST: use form-selected logos
            var html = await _proposalService.PreviewAsync(id, heroLogoIds ?? new List<int>(), metaLogoId);
            return Content(html, "text/html");
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Detail), new { id });
        }
    }

    [HttpGet]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> Preview(int id)
    {
        try
        {
            // GET: default to primary logo as hero and meta
            var logos = await _logoService.GetByBusinessIdAsync(_tenantService.CurrentBusinessId);
            var primaryLogo = logos.FirstOrDefault(l => l.IsPrimary);
            var heroLogoIds = primaryLogo != null ? new List<int> { primaryLogo.Id } : new List<int>();

            var html = await _proposalService.PreviewAsync(id, heroLogoIds, primaryLogo?.Id);
            return Content(html, "text/html");
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Detail), new { id });
        }
    }

    [HttpGet]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> ShareDialog(int id)
    {
        var quotation = await _quotationService.GetQuotationByIdAsync(id);
        if (quotation == null) return NotFound();

        var logos = await _logoService.GetByBusinessIdAsync(_tenantService.CurrentBusinessId);
        ViewBag.Logos = logos;
        ViewBag.QuotationId = id;
        ViewBag.DefaultExpiration = DateTimeOffset.UtcNow.AddDays(3);

        return PartialView("_ShareDialog");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> Share(int id, ShareProposalViewModel model)
    {
        if (!ModelState.IsValid)
        {
            return Json(new { success = false, message = "Invalid share configuration." });
        }

        try
        {
            var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? string.Empty;
            var share = await _proposalService.ShareAsync(id, model.ExpiresAtUtc, model.HeroLogoIds, model.MetaLogoId, userId, model.RecipientEmail, model.SendEmail);
            var shareUrl = $"/proposal/{share.ShareToken}";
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

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> CopyShareLink(int id)
    {
        var share = await _proposalService.GetActiveShareByQuotationIdAsync(id);
        if (share == null)
        {
            return Json(new { success = false, message = "No active share link found." });
        }

        var url = $"{Request.Scheme}://{Request.Host}/proposal/{share.ShareToken}";
        return Json(new { success = true, url });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> Duplicate(int id)
    {
        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
            var duplicate = await _duplicationService.DuplicateQuotationAsync(id, userId);
            return Json(new { success = true, redirectUrl = Url.Action("Details", new { id = duplicate.Id }) });
        }
        catch (InvalidOperationException ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ModuleAccess(PortalModules.Quotation, AccessLevels.Full)]
    public async Task<IActionResult> SoftDelete(int id)
    {
        try
        {
            var result = await _softDeleteService.SoftDeleteQuotationAsync(id);

            if (result.Success)
                return Json(new { success = true, message = "Quotation deleted successfully." });

            return Json(new { success = false, message = result.Message });
        }
        catch (Exception)
        {
            return Json(new { success = false, message = "An unexpected error occurred while deleting the quotation." });
        }
    }

    [HttpGet]
    public async Task<IActionResult> AxGetProductTiersForSelection(int? productId = null, string? productCode = null, string? description = null)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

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
                    return Json(new { success = true, data = new ProductTierSelectionResponse { HasTiers = false } });
                resolvedProductId = product.Id;
            }
            else if (!string.IsNullOrWhiteSpace(description))
            {
                var product = await _productRepository.GetByDescriptionAndBusinessIdAsync(description.Trim(), businessId);
                if (product == null)
                    return Json(new { success = true, data = new ProductTierSelectionResponse { HasTiers = false } });
                resolvedProductId = product.Id;
            }
            else
            {
                return Json(new { success = true, data = new ProductTierSelectionResponse { HasTiers = false } });
            }

            var tiers = await _priceTierService.GetActiveTiersForProductAsync(resolvedProductId, businessId);
            var profile = await _businessService.GetBusinessProfileAsync(businessId);
            var currencySymbol = profile?.CurrencySymbol ?? "€";

            var response = new ProductTierSelectionResponse
            {
                HasTiers = tiers.Any(),
                DefaultTierId = tiers.FirstOrDefault(t => t.IsDefault)?.Id,
                CurrencySymbol = currencySymbol,
                Tiers = tiers.Select(t => new TierOption
                {
                    Id = t.Id,
                    TierName = t.TierName,
                    SellingPrice = t.SellingPrice,
                    CostPrice = t.CostPrice,
                    IsDefault = t.IsDefault
                }).ToList()
            };

            return Json(new { success = true, data = response });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = "An unexpected error occurred." });
        }
    }

    private async Task<List<QuotationLineDisplayViewModel>> BuildDisplayLinesAsync(List<QuotationLine> lines)
    {
        var businessId = _tenantService.CurrentBusinessId;
        var displayLines = new List<QuotationLineDisplayViewModel>();

        var productCodes = lines
            .Where(l => !string.IsNullOrEmpty(l.ProductCode))
            .Select(l => l.ProductCode!)
            .Distinct()
            .ToList();

        var productLookup = new Dictionary<string, Product?>();
        foreach (var code in productCodes)
        {
            var product = await _productRepository.GetByProductCodeAndBusinessIdAsync(code, businessId);
            productLookup[code] = product;
        }

        foreach (var line in lines)
        {
            string? productTypeName = null;

            if (!string.IsNullOrEmpty(line.ProductCode) && productLookup.TryGetValue(line.ProductCode, out var product))
            {
                productTypeName = product?.ProductTypeId switch
                {
                    1 => "Services",
                    2 => "Goods",
                    _ => null
                };
            }

            displayLines.Add(new QuotationLineDisplayViewModel
            {
                Line = line,
                ProductTypeName = productTypeName
            });
        }

        return displayLines;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostApplyBulkDiscount(int quotationId, string discountType, decimal discountValue)
    {
        try
        {
            var result = await _quotationService.ApplyBulkDiscountAsync(quotationId, discountType, discountValue);
            return Json(new { success = true, data = result.Totals });
        }
        catch (ArgumentException ex) { return Json(new { success = false, message = ex.Message }); }
        catch (InvalidOperationException ex) { return Json(new { success = false, message = ex.Message }); }
        catch (Exception ex) { return Json(new { success = false, message = "An unexpected error occurred." }); }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AxPostRemoveBulkDiscount(int quotationId)
    {
        try
        {
            var result = await _quotationService.RemoveBulkDiscountAsync(quotationId);
            return Json(new { success = true, data = result.Totals });
        }
        catch (InvalidOperationException ex) { return Json(new { success = false, message = ex.Message }); }
        catch (Exception ex) { return Json(new { success = false, message = "An unexpected error occurred." }); }
    }

    [HttpGet]
    public async Task<IActionResult> AxGetDownloadPdf(int id)
    {
        var quotation = await _quotationService.GetQuotationByIdAsync(id);
        if (quotation == null || quotation.BusinessId != _tenantService.CurrentBusinessId)
        {
            return NotFound();
        }

        try
        {
            var logos = await _logoService.GetByBusinessIdAsync(_tenantService.CurrentBusinessId);
            var primaryLogo = logos.FirstOrDefault(l => l.IsPrimary);
            var heroLogoIds = primaryLogo != null ? new List<int> { primaryLogo.Id } : new List<int>();
            int? metaLogoId = primaryLogo?.Id;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var pdfBytes = await _proposalPdfService.GenerateAsync(id, heroLogoIds, metaLogoId, cts.Token);
            var filename = GenerateProposalPdfFilename(quotation.Reference);
            return File(pdfBytes, "application/pdf", filename);
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("PDF generation timed out for quotation {QuotationId}", id);
            return StatusCode(500, new { success = false, message = "PDF generation timed out. Please try again." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to generate PDF for quotation {QuotationId}", id);
            return StatusCode(500, new { success = false, message = "Failed to generate PDF. Please try again." });
        }
    }

    private bool IsAjaxRequest()
        => Request.Headers["X-Requested-With"] == "XMLHttpRequest";

    private static string GenerateProposalPdfFilename(string reference)
    {
        var invalidChars = new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
        var sanitized = new string(reference
            .Where(c => !invalidChars.Contains(c) && c > '\u001F')
            .ToArray());
        sanitized = sanitized.Trim().Trim('.');
        if (string.IsNullOrWhiteSpace(sanitized))
            return "QUO-download.pdf";
        // The reference already starts with "QUO-" (e.g. QUO-2026-10-00004); only add the prefix
        // when it is missing, so we don't produce "QUO-QUO-...".
        return sanitized.StartsWith("QUO-", StringComparison.OrdinalIgnoreCase)
            ? $"{sanitized}.pdf"
            : $"QUO-{sanitized}.pdf";
    }
}
