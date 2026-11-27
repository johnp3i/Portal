using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories;
using System.Security.Claims;

namespace Portal.Infrastructure.Services;

/// <summary>
/// Business logic for invoice management including quotation conversion, standalone creation,
/// lifecycle transitions, pricing calculations, and audit logging.
/// </summary>
public class InvoiceService : IInvoiceService
{
    private readonly ICurrentTenantService _currentTenantService;
    private readonly InvoiceRepository _invoiceRepository;
    private readonly InvoiceLineRepository _invoiceLineRepository;
    private readonly InvoiceSectionRepository _invoiceSectionRepository;
    private readonly QuotationRepository _quotationRepository;
    private readonly QuotationLineRepository _quotationLineRepository;
    private readonly ProposalSectionRepository _proposalSectionRepository;
    private readonly CustomerRepository _customerRepository;
    private readonly AuditLogRepository _auditLogRepository;
    private readonly VatSubmissionPeriodRepository _vatSubmissionPeriodRepository;
    private readonly VatSubmissionRepository _vatSubmissionRepository;
    private readonly CreditNoteRepository _creditNoteRepository;
    private readonly IVatSubmissionService _vatSubmissionService;
    private readonly PortalDbContext _portalDbContext;
    private readonly IProductService _productService;
    private readonly ProductRepository _productRepository;
    private readonly ProductPriceTierRepository _productPriceTierRepository;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<InvoiceService> _logger;

    private static readonly Dictionary<int, List<int>> ValidTransitionsMap = new()
    {
        { 1, new List<int> { 2, 3 } },  // Draft → Issued, Cancelled
        { 2, new List<int> { 3 } },     // Issued → Cancelled
    };

    private static readonly Dictionary<int, string> StatusNames = new()
    {
        { 1, "Draft" },
        { 2, "Issued" },
        { 3, "Cancelled" }
    };

    public InvoiceService(
        ICurrentTenantService currentTenantService,
        InvoiceRepository invoiceRepository,
        InvoiceLineRepository invoiceLineRepository,
        InvoiceSectionRepository invoiceSectionRepository,
        QuotationRepository quotationRepository,
        QuotationLineRepository quotationLineRepository,
        ProposalSectionRepository proposalSectionRepository,
        CustomerRepository customerRepository,
        AuditLogRepository auditLogRepository,
        VatSubmissionPeriodRepository vatSubmissionPeriodRepository,
        VatSubmissionRepository vatSubmissionRepository,
        CreditNoteRepository creditNoteRepository,
        IVatSubmissionService vatSubmissionService,
        PortalDbContext portalDbContext,
        IProductService productService,
        ProductRepository productRepository,
        ProductPriceTierRepository productPriceTierRepository,
        IHttpContextAccessor httpContextAccessor,
        ILogger<InvoiceService> logger)
    {
        _currentTenantService = currentTenantService;
        _invoiceRepository = invoiceRepository;
        _invoiceLineRepository = invoiceLineRepository;
        _invoiceSectionRepository = invoiceSectionRepository;
        _quotationRepository = quotationRepository;
        _quotationLineRepository = quotationLineRepository;
        _proposalSectionRepository = proposalSectionRepository;
        _customerRepository = customerRepository;
        _auditLogRepository = auditLogRepository;
        _vatSubmissionPeriodRepository = vatSubmissionPeriodRepository;
        _vatSubmissionRepository = vatSubmissionRepository;
        _creditNoteRepository = creditNoteRepository;
        _vatSubmissionService = vatSubmissionService;
        _portalDbContext = portalDbContext;
        _productService = productService;
        _productRepository = productRepository;
        _productPriceTierRepository = productPriceTierRepository;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public async Task<Invoice> ConvertFromQuotationAsync(int quotationId, string userId)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        // 1. Fetch and validate quotation
        var quotation = await _quotationRepository.GetByIdAndBusinessIdAsync(quotationId, businessId);
        if (quotation == null)
        {
            throw new InvalidOperationException("Quotation not found");
        }

        // Validate quotation is not already converted (4) or archived (5)
        if (quotation.QuotationStatusTypeId == 4)
        {
            throw new InvalidOperationException("Quotation has already been converted to an invoice");
        }
        if (quotation.QuotationStatusTypeId == 5)
        {
            throw new InvalidOperationException("Archived quotations cannot be converted");
        }

        // 2. Validate has lines
        var quotationLines = await _quotationLineRepository.GetByQuotationIdAsync(quotationId);
        if (quotationLines.Count == 0)
        {
            throw new InvalidOperationException("Quotation must have at least one line item to convert");
        }

        // 3. Check no existing invoice for quotationId
        var existingInvoice = await _invoiceRepository.GetByQuotationIdAsync(quotationId);
        if (existingInvoice != null)
        {
            throw new InvalidOperationException("Quotation has already been converted to an invoice");
        }

        // 4. Begin transaction
        using var transaction = await _portalDbContext.Database.BeginTransactionAsync();

        try
        {
            // 5. Generate invoice number
            var nextNumber = await _invoiceRepository.GetNextSequentialNumberAsync(businessId);
            var invoiceNumber = $"INV-{businessId}-{nextNumber:D5}";

            // 6. Insert invoice with Draft (1) and Unpaid (1)
            var invoiceDate = DateOnly.FromDateTime(DateTime.UtcNow);

            // Assign VAT submission period before insert
            var vatSubmissionPeriodId = await AssignVatPeriodAsync(businessId, invoiceDate);

            var invoice = new Invoice
            {
                BusinessId = businessId,
                CustomerId = quotation.CustomerId,
                QuotationId = quotationId,
                InvoiceStatusTypeId = 1,           // Draft
                InvoiceFinancialStatusTypeId = 1,  // Unpaid
                InvoiceNumber = invoiceNumber,
                InvoiceDate = invoiceDate,
                DueDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30)),
                Subtotal = 0,
                TaxAmount = 0,
                TotalAmount = 0,
                CurrencyCode = "EUR",
                Notes = quotation.Notes,
                IsGrandTotalShown = quotation.IsGrandTotalShown,
                VatSubmissionPeriodId = vatSubmissionPeriodId,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            };

            var invoiceId = await _invoiceRepository.InsertAsync(invoice);
            invoice.Id = invoiceId;

            // 7. Copy ProposalSections → InvoiceSections (preserving all fields)
            var proposalSections = await _proposalSectionRepository.GetByQuotationIdAsync(quotationId);
            var sectionMapping = new Dictionary<int, int>(); // old ProposalSectionId → new InvoiceSectionId

            foreach (var section in proposalSections)
            {
                var invoiceSection = new InvoiceSection
                {
                    InvoiceId = invoiceId,
                    Name = section.Name,
                    SortOrder = section.SortOrder,
                    ColumnConfiguration = section.ColumnConfiguration,
                    SectionType = section.SectionType,
                    Description = section.Description,
                    Notes = section.Notes,
                    IsEmphasized = section.IsEmphasized,
                    AccentColor = section.AccentColor,
                    Label = section.Label,
                    IsTotalsTableShown = section.IsTotalsTableShown
                };

                var newSectionId = await _invoiceSectionRepository.InsertAsync(invoiceSection);
                sectionMapping[section.Id] = newSectionId;
            }

            // 8. Copy QuotationLines → InvoiceLines with section mapping
            foreach (var line in quotationLines)
            {
                int? invoiceSectionId = null;
                if (line.ProposalSectionId.HasValue && sectionMapping.ContainsKey(line.ProposalSectionId.Value))
                {
                    invoiceSectionId = sectionMapping[line.ProposalSectionId.Value];
                }

                // Resolve ProductTypeId from product (snapshot)
                int? productTypeId = null;
                if (!string.IsNullOrEmpty(line.ProductCode))
                {
                    var product = await _productRepository.GetByProductCodeAndBusinessIdAsync(
                        line.ProductCode, businessId);
                    productTypeId = product?.ProductTypeId;
                }

                // Enforce RC invariant during conversion
                var invoiceVatRate = line.IsReverseCharge ? 0m : line.VatRate;

                var invoiceLine = new InvoiceLine
                {
                    InvoiceId = invoiceId,
                    Description = line.Description,
                    Quantity = line.Quantity,
                    UnitPrice = line.UnitPrice,
                    VatRate = invoiceVatRate,
                    Discount = line.Discount,
                    DiscountType = line.DiscountType,
                    CostPrice = line.CostPrice,
                    LineTotal = line.LineTotal,
                    SortOrder = line.SortOrder,
                    ReferenceUrl = line.ReferenceUrl,
                    Subtitle = line.Subtitle,
                    InvoiceSectionId = invoiceSectionId,
                    ProductCode = line.ProductCode,
                    IsReverseCharge = line.IsReverseCharge,
                    ProductTypeId = productTypeId,
                    ProductPriceTierId = line.ProductPriceTierId,
                    PriceTierName = line.PriceTierName,
                    IsAdjustmentLine = line.IsAdjustmentLine
                };

                await _invoiceLineRepository.InsertAsync(invoiceLine);
            }

            // 9. Recompute totals (handles adjustment lines correctly)
            await RecomputeAndUpdateTotalsAsync(invoiceId);

            // Re-fetch the invoice to get updated totals
            invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);

            // 11. Update quotation status to 4 (Converted)
            quotation.QuotationStatusTypeId = 4;
            quotation.UpdatedAtUtc = DateTime.UtcNow;
            await _quotationRepository.UpdateAsync(quotation);

            // 12. Write audit logs
            // Audit log for Invoice Created
            var invoiceAuditLog = new AuditLog
            {
                BusinessId = businessId,
                UserId = userId,
                Action = "Created",
                TableName = "Invoice",
                RecordId = invoiceId.ToString(),
                OldValues = null,
                NewValues = $"Converted from Quotation {quotationId}",
                Timestamp = DateTime.UtcNow
            };
            await _auditLogRepository.InsertAsync(invoiceAuditLog);

            // Audit log for Quotation Converted
            var quotationAuditLog = new AuditLog
            {
                BusinessId = businessId,
                UserId = userId,
                Action = "Converted",
                TableName = "Quotation",
                RecordId = quotationId.ToString(),
                OldValues = null,
                NewValues = $"Invoice {invoiceId}",
                Timestamp = DateTime.UtcNow
            };
            await _auditLogRepository.InsertAsync(quotationAuditLog);

            // 13. Commit transaction
            await transaction.CommitAsync();

            // 14. Auto-populate product catalog after successful persistence (outside transaction)
            foreach (var line in quotationLines)
            {
                await _productService.AutoPopulateFromLineItemAsync(
                    line.ProductCode,
                    line.Description,
                    line.UnitPrice,
                    line.VatRate,
                    userId);
            }

            return invoice;
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    public async Task<Invoice> CreateInvoiceAsync(int customerId, DateOnly invoiceDate, DateOnly dueDate,
        string? notes, bool isGrandTotalShown, List<CreateInvoiceLineDto> lines,
        List<CreateInvoiceSectionDto>? sections)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        // Validate required fields
        if (customerId <= 0)
            throw new ArgumentException("CustomerId is required and must be greater than zero");

        if (lines == null || lines.Count == 0)
            throw new ArgumentException("At least one line item is required");

        // Verify customer belongs to business
        var customer = await _customerRepository.GetByIdAndBusinessIdAsync(customerId, businessId);
        if (customer == null)
            throw new ArgumentException("Customer not found or does not belong to this business");

        // Generate invoice number
        var nextNumber = await _invoiceRepository.GetNextSequentialNumberAsync(businessId);
        var invoiceNumber = $"INV-{businessId}-{nextNumber:D5}";

        // Assign VAT submission period before insert
        var vatSubmissionPeriodId = await AssignVatPeriodAsync(businessId, invoiceDate);

        // Create invoice entity
        var invoice = new Invoice
        {
            BusinessId = businessId,
            CustomerId = customerId,
            QuotationId = null,
            InvoiceStatusTypeId = 1,           // Draft
            InvoiceFinancialStatusTypeId = 1,  // Unpaid
            InvoiceNumber = invoiceNumber,
            InvoiceDate = invoiceDate,
            DueDate = dueDate,
            Subtotal = 0,
            TaxAmount = 0,
            TotalAmount = 0,
            CurrencyCode = "EUR",
            Notes = notes,
            IsGrandTotalShown = isGrandTotalShown,
            VatSubmissionPeriodId = vatSubmissionPeriodId,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        var invoiceId = await _invoiceRepository.InsertAsync(invoice);
        invoice.Id = invoiceId;

        // Insert sections if provided, and build section index mapping
        var sectionIndexToIdMap = new Dictionary<int, int>();
        if (sections != null && sections.Count > 0)
        {
            for (int i = 0; i < sections.Count; i++)
            {
                var sectionDto = sections[i];
                var invoiceSection = new InvoiceSection
                {
                    InvoiceId = invoiceId,
                    Name = sectionDto.Name,
                    SortOrder = i + 1,
                    ColumnConfiguration = sectionDto.ColumnConfiguration,
                    SectionType = sectionDto.SectionType,
                    Description = sectionDto.Description,
                    Notes = sectionDto.Notes,
                    IsEmphasized = sectionDto.IsEmphasized,
                    AccentColor = sectionDto.AccentColor,
                    Label = sectionDto.Label,
                    IsTotalsTableShown = sectionDto.IsTotalsTableShown
                };

                var sectionId = await _invoiceSectionRepository.InsertAsync(invoiceSection);
                sectionIndexToIdMap[i] = sectionId;
            }
        }

        // Insert invoice lines, computing LineTotal for each
        decimal subtotal = 0;
        decimal taxAmount = 0;
        int sortOrder = 1;
        var createInvoiceUserId = _httpContextAccessor.HttpContext?.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? _httpContextAccessor.HttpContext?.User?.Identity?.Name ?? string.Empty;

        foreach (var lineDto in lines)
        {
            // Compute LineTotal: apply discount first
            decimal lineTotal;
            var baseAmount = lineDto.Quantity * lineDto.UnitPrice;

            if (lineDto.DiscountType == "Percentage")
            {
                lineTotal = baseAmount * (1 - lineDto.Discount / 100m);
            }
            else // Fixed
            {
                lineTotal = baseAmount - lineDto.Discount;
            }

            // Map SectionIndex to actual InvoiceSectionId
            int? invoiceSectionId = null;
            if (lineDto.SectionIndex.HasValue && sectionIndexToIdMap.ContainsKey(lineDto.SectionIndex.Value))
            {
                invoiceSectionId = sectionIndexToIdMap[lineDto.SectionIndex.Value];
            }

            // Resolve PriceTierName snapshot if a valid, active tier is referenced
            int? productPriceTierId = lineDto.ProductPriceTierId;
            string? priceTierName = null;
            if (productPriceTierId.HasValue)
            {
                var tier = await _productPriceTierRepository.GetByIdAsync(productPriceTierId.Value);
                if (tier != null && tier.IsActive)
                {
                    priceTierName = tier.TierName;
                }
                else
                {
                    // Tier not found or inactive — clear the reference (don't persist stale/invalid tier ID)
                    productPriceTierId = null;
                }
            }

            var invoiceLine = new InvoiceLine
            {
                InvoiceId = invoiceId,
                Description = lineDto.Description,
                Quantity = lineDto.Quantity,
                UnitPrice = lineDto.UnitPrice,
                VatRate = lineDto.VatRate,
                Discount = lineDto.Discount,
                DiscountType = lineDto.DiscountType,
                CostPrice = lineDto.CostPrice,
                LineTotal = lineTotal,
                SortOrder = sortOrder++,
                ReferenceUrl = lineDto.ReferenceUrl,
                Subtitle = lineDto.Subtitle,
                InvoiceSectionId = invoiceSectionId,
                ProductCode = lineDto.ProductCode,
                ProductPriceTierId = productPriceTierId,
                PriceTierName = priceTierName
            };

            await _invoiceLineRepository.InsertAsync(invoiceLine);

            // Auto-populate product catalog after line item persistence
            await _productService.AutoPopulateFromLineItemAsync(
                lineDto.ProductCode,
                lineDto.Description,
                lineDto.UnitPrice,
                lineDto.VatRate,
                createInvoiceUserId);

            subtotal += lineTotal;
            taxAmount += lineTotal * lineDto.VatRate / 100m;
        }

        // Round tax amount
        taxAmount = Math.Round(taxAmount, 2);
        var totalAmount = subtotal + taxAmount;

        // Update invoice with computed totals
        invoice.Subtotal = subtotal;
        invoice.TaxAmount = taxAmount;
        invoice.TotalAmount = totalAmount;
        invoice.UpdatedAtUtc = DateTime.UtcNow;

        await _invoiceRepository.UpdateAsync(invoice);

        // Write audit log
        var auditLog = new AuditLog
        {
            BusinessId = businessId,
            UserId = null,
            Action = "Created",
            TableName = "Invoice",
            RecordId = invoiceId.ToString(),
            OldValues = null,
            NewValues = $"Standalone invoice {invoiceNumber}",
            Timestamp = DateTime.UtcNow
        };
        await _auditLogRepository.InsertAsync(auditLog);

        return invoice;
    }

    public async Task<List<InvoiceListDto>> GetInvoicesAsync(int? statusFilter = null,
        int? financialStatusFilter = null, int? customerFilter = null)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        var invoices = await _invoiceRepository.GetAllByBusinessIdAsync(businessId);

        // Apply optional filters in memory
        if (statusFilter.HasValue)
        {
            invoices = invoices.Where(i => i.InvoiceStatusTypeId == statusFilter.Value).ToList();
        }

        if (financialStatusFilter.HasValue)
        {
            invoices = invoices.Where(i => i.InvoiceFinancialStatusTypeId == financialStatusFilter.Value).ToList();
        }

        if (customerFilter.HasValue)
        {
            invoices = invoices.Where(i => i.CustomerId == customerFilter.Value).ToList();
        }

        return invoices;
    }

    public async Task<PagedResult<InvoiceListDto>> GetInvoicesPagedAsync(
        int? statusFilter = null,
        int? financialStatusFilter = null,
        int? customerFilter = null,
        string? searchTerm = null,
        int page = 1,
        int pageSize = 15,
        int? vatPeriodId = null,
        DateOnly? dateFrom = null,
        DateOnly? dateTo = null)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        // Clamp page to minimum 1
        if (page < 1) page = 1;

        // Clamp pageSize to a sensible range
        if (pageSize < 1) pageSize = 15;

        int offset = (page - 1) * pageSize;

        var (items, totalCount) = await _invoiceRepository.GetPagedByBusinessIdAsync(
            businessId, statusFilter, financialStatusFilter, customerFilter, searchTerm, offset, pageSize, vatPeriodId,
            dateFrom, dateTo);

        return new PagedResult<InvoiceListDto>
        {
            Items = items,
            CurrentPage = page,
            PageSize = pageSize,
            TotalCount = totalCount
        };
    }

    public async Task<List<InvoiceListDto>> GetInvoicesFilteredAsync(
        int? statusFilter = null,
        int? financialStatusFilter = null,
        int? customerFilter = null,
        string? searchTerm = null,
        int? vatPeriodId = null,
        DateOnly? dateFrom = null,
        DateOnly? dateTo = null)
    {
        var businessId = _currentTenantService.CurrentBusinessId;
        return await _invoiceRepository.GetAllFilteredByBusinessIdAsync(
            businessId, statusFilter, financialStatusFilter, customerFilter, searchTerm, vatPeriodId, dateFrom, dateTo);
    }

    public async Task<Invoice?> GetInvoiceByIdAsync(int id)
    {
        var businessId = _currentTenantService.CurrentBusinessId;
        return await _invoiceRepository.GetByIdAndBusinessIdAsync(id, businessId);
    }

    public async Task<Invoice?> GetInvoiceByIdAsync(int id, int businessId)
    {
        return await _invoiceRepository.GetByIdAndBusinessIdUnfilteredAsync(id, businessId);
    }

    public async Task<List<InvoiceLine>> GetInvoiceLinesAsync(int invoiceId)
    {
        return await _invoiceLineRepository.GetByInvoiceIdAsync(invoiceId);
    }

    public async Task TransitionStatusAsync(int invoiceId, int newStatusId, string userId)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);
        if (invoice == null)
        {
            throw new InvalidOperationException("Invoice not found");
        }

        // A deleted invoice is retired permanently — it can never be issued or transitioned. This
        // closes the back-door of resurrecting a deleted draft (e.g. Draft→Issued) via a direct
        // status-change request, which would reintroduce a retired number as a live fiscal document.
        if (invoice.IsDeleted)
        {
            throw new InvalidOperationException("This invoice has been deleted and its status cannot be changed.");
        }

        var currentStatusId = invoice.InvoiceStatusTypeId;

        // Validate transition
        if (!ValidTransitionsMap.ContainsKey(currentStatusId) ||
            !ValidTransitionsMap[currentStatusId].Contains(newStatusId))
        {
            throw new InvalidOperationException(
                $"Cannot transition from {StatusNames[currentStatusId]} to {StatusNames[newStatusId]}");
        }

        var previousStatusName = StatusNames[currentStatusId];
        var newStatusName = StatusNames[newStatusId];

        // Update invoice status
        invoice.InvoiceStatusTypeId = newStatusId;
        invoice.UpdatedAtUtc = DateTime.UtcNow;

        await _invoiceRepository.UpdateAsync(invoice);

        // Write audit log
        var auditLog = new AuditLog
        {
            BusinessId = businessId,
            UserId = userId,
            Action = "StatusChanged",
            TableName = "Invoice",
            RecordId = invoiceId.ToString(),
            OldValues = previousStatusName,
            NewValues = newStatusName,
            Timestamp = DateTime.UtcNow
        };
        await _auditLogRepository.InsertAsync(auditLog);
    }

    // ── Edit eligibility ─────────────────────────────────────────────────────────────────────
    // Status ids: Draft=1, Issued=2, Cancelled=3.
    private const int InvoiceStatusDraft = 1;
    private const int InvoiceStatusIssued = 2;
    private const int InvoiceStatusCancelled = 3;

    /// <summary>
    /// Returns whether an invoice has any recorded settlement: a non-voided payment OR an applied
    /// (non-voided) credit note. Single source of truth for the "settled" invariant
    /// (see financial-conventions steering — subtract every settlement mechanism).
    /// </summary>
    private async Task<bool> HasSettlementAsync(Invoice invoice)
    {
        var businessId = invoice.BusinessId;

        var paidTotal = await _portalDbContext.Payments
            .Where(p => p.InvoiceId == invoice.Id && p.BusinessId == businessId && !p.IsVoided)
            .SumAsync(p => (decimal?)p.Amount) ?? 0m;

        if (paidTotal > 0m)
            return true;

        var appliedCredit = await _creditNoteRepository.GetTotalAppliedCreditAsync(invoice.Id, businessId);
        return appliedCredit > 0m;
    }

    /// <summary>
    /// Returns true when the invoice's assigned VAT submission period has been filed (submitted).
    /// False when there is no assigned period or no submission row.
    /// </summary>
    private async Task<bool> IsVatPeriodSubmittedAsync(Invoice invoice)
    {
        if (!invoice.VatSubmissionPeriodId.HasValue)
            return false;

        var submission = await _vatSubmissionRepository.GetByPeriodIdAndBusinessIdAsync(
            invoice.VatSubmissionPeriodId.Value, invoice.BusinessId);
        return submission != null && submission.IsSubmitted;
    }

    /// <summary>
    /// Evaluates whether the given (already-loaded) invoice may be edited.
    /// Draft → editable; Issued → editable only when unsettled and its VAT period is not filed;
    /// Cancelled → never.
    /// </summary>
    private async Task<InvoiceEditEligibility> EvaluateEligibilityAsync(Invoice invoice)
    {
        // A soft-deleted (retired) invoice is read-only, regardless of its status. Deletion is
        // permanent and never restored; allowing edits would let a retired invoice number be
        // changed or its content altered, defeating register integrity. This is the authoritative
        // guard for Edit and every line/adjustment mutation (all route through EnsureEditableAsync).
        if (invoice.IsDeleted)
            return new InvoiceEditEligibility(false, "This invoice has been deleted and cannot be edited.", false);

        if (invoice.InvoiceStatusTypeId == InvoiceStatusCancelled)
            return new InvoiceEditEligibility(false, "Cancelled invoices cannot be edited.", false);

        if (invoice.InvoiceStatusTypeId == InvoiceStatusDraft)
            return new InvoiceEditEligibility(true, null, false);

        if (invoice.InvoiceStatusTypeId == InvoiceStatusIssued)
        {
            if (await HasSettlementAsync(invoice))
                return new InvoiceEditEligibility(false,
                    "This invoice has a payment or credit note recorded. Use a credit note to correct it.", true);

            if (await IsVatPeriodSubmittedAsync(invoice))
                return new InvoiceEditEligibility(false,
                    "The VAT period for this invoice has been filed and can no longer be changed.", true);

            return new InvoiceEditEligibility(true, null, true);
        }

        // Unknown status — fail closed.
        return new InvoiceEditEligibility(false, "This invoice cannot be edited.", false);
    }

    /// <inheritdoc />
    public async Task<InvoiceEditEligibility> GetEditEligibilityAsync(int invoiceId)
    {
        var businessId = _currentTenantService.CurrentBusinessId;
        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);
        if (invoice == null)
            return new InvoiceEditEligibility(false, "Invoice not found.", false);

        return await EvaluateEligibilityAsync(invoice);
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> with the eligibility reason when the given
    /// (already-loaded) invoice may not be edited. The authoritative per-write guard.
    /// </summary>
    private async Task EnsureEditableAsync(Invoice invoice)
    {
        var eligibility = await EvaluateEligibilityAsync(invoice);
        if (!eligibility.CanEdit)
            throw new InvalidOperationException(eligibility.Reason ?? "This invoice cannot be edited.");
    }

    /// <summary>
    /// After an edit that recomputes an issued invoice's totals, refresh the persisted VAT figures
    /// for its assigned period so they are not left stale. Only refreshes an EXISTING, unsubmitted
    /// submission row; never creates a row solely because of an edit, and no-ops for Draft.
    /// </summary>
    private async Task RefreshVatPeriodFiguresIfNeededAsync(Invoice invoice)
    {
        if (invoice.InvoiceStatusTypeId != InvoiceStatusIssued)
            return;
        if (!invoice.VatSubmissionPeriodId.HasValue)
            return;

        var submission = await _vatSubmissionRepository.GetByPeriodIdAndBusinessIdAsync(
            invoice.VatSubmissionPeriodId.Value, invoice.BusinessId);

        // Only refresh a row that already exists and has not been filed.
        if (submission == null || submission.IsSubmitted)
            return;

        await _vatSubmissionService.CreateOrRecalculateAsync(invoice.VatSubmissionPeriodId.Value);
    }

    public async Task UpdateInvoiceAsync(int invoiceId, int customerId, DateOnly invoiceDate, DateOnly dueDate,
        string? notes, bool isGrandTotalShown, bool isQuotationReferenceShown, string? invoiceNumber = null)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);
        if (invoice == null)
        {
            throw new InvalidOperationException("Invoice not found");
        }

        await EnsureEditableAsync(invoice);
        var isIssued = invoice.InvoiceStatusTypeId == InvoiceStatusIssued;

        // Verify customer belongs to business
        var customer = await _customerRepository.GetByIdAndBusinessIdAsync(customerId, businessId);
        if (customer == null)
        {
            throw new ArgumentException("Customer not found or does not belong to this business");
        }

        // Issued invoices: the invoice date may only change if it stays within the same currently
        // assigned (unsubmitted) VAT period. Moving it elsewhere must go through the explicit VAT
        // period reassignment flow (which guards submitted periods).
        if (isIssued && invoiceDate != invoice.InvoiceDate && invoice.VatSubmissionPeriodId.HasValue)
        {
            var currentPeriod = await _vatSubmissionPeriodRepository.GetByIdAndBusinessIdAsync(
                invoice.VatSubmissionPeriodId.Value, businessId);
            if (currentPeriod == null
                || invoiceDate < currentPeriod.PeriodStartDate
                || invoiceDate > currentPeriod.PeriodEndDate)
            {
                throw new InvalidOperationException(
                    "The new invoice date falls outside this invoice's VAT period. Reassign the VAT period explicitly instead of changing the date.");
            }
        }

        // Capture old values for audit
        var oldValues = $"CustomerId={invoice.CustomerId}, InvoiceDate={invoice.InvoiceDate}, DueDate={invoice.DueDate}, Notes={invoice.Notes ?? "(null)"}, IsGrandTotalShown={invoice.IsGrandTotalShown}";

        invoice.CustomerId = customerId;
        invoice.InvoiceDate = invoiceDate;
        invoice.DueDate = dueDate;
        invoice.Notes = notes;
        invoice.IsGrandTotalShown = isGrandTotalShown;
        invoice.IsQuotationReferenceShown = isQuotationReferenceShown;
        // Invoice number is immutable once issued (sequence integrity) — ignore any incoming value.
        if (!isIssued && !string.IsNullOrWhiteSpace(invoiceNumber))
        {
            invoice.InvoiceNumber = invoiceNumber;
        }
        invoice.UpdatedAtUtc = DateTime.UtcNow;

        await _invoiceRepository.UpdateAsync(invoice);

        // A customer or date change on an issued invoice can move its VAT figures — refresh the
        // (unsubmitted) period so persisted totals are not left stale.
        if (isIssued)
        {
            await RefreshVatPeriodFiguresIfNeededAsync(invoice);
        }

        // Write audit log
        var newValues = $"CustomerId={customerId}, InvoiceDate={invoiceDate}, DueDate={dueDate}, Notes={notes ?? "(null)"}, IsGrandTotalShown={isGrandTotalShown}";
        var auditLog = new AuditLog
        {
            BusinessId = businessId,
            UserId = null,
            Action = isIssued ? "IssuedInvoiceRevised" : "Updated",
            TableName = "Invoice",
            RecordId = invoiceId.ToString(),
            OldValues = oldValues,
            NewValues = newValues,
            Timestamp = DateTime.UtcNow
        };
        await _auditLogRepository.InsertAsync(auditLog);
    }

    public async Task<InvoiceLine> AddLineAsync(int invoiceId, string description, decimal quantity,
        decimal unitPrice, decimal vatRate, decimal discount, string discountType,
        decimal? costPrice, string? referenceUrl, string? subtitle, int? invoiceSectionId,
        string? productCode = null, bool isReverseCharge = false, int? productPriceTierId = null)
    {
        // Validation: Reverse Charge Invariant
        if (isReverseCharge && vatRate > 0)
            throw new ArgumentException("Reverse charge lines require 0% VAT");

        var businessId = _currentTenantService.CurrentBusinessId;

        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);
        if (invoice == null)
        {
            throw new InvalidOperationException("Invoice not found");
        }

        await EnsureEditableAsync(invoice);

        // Compute LineTotal
        var baseAmount = quantity * unitPrice;
        decimal lineTotal;

        if (discountType == "Percentage")
        {
            lineTotal = baseAmount * (1 - discount / 100m);
        }
        else // Fixed
        {
            lineTotal = baseAmount - discount;
        }

        // Determine next SortOrder
        var existingLines = await _invoiceLineRepository.GetByInvoiceIdAsync(invoiceId);
        var nextSortOrder = existingLines.Count > 0
            ? existingLines.Max(l => l.SortOrder) + 1
            : 1;

        // Resolve PriceTierName snapshot if ProductPriceTierId is provided
        string? priceTierName = null;
        if (productPriceTierId.HasValue)
        {
            var tier = await _productPriceTierRepository.GetByIdAsync(productPriceTierId.Value);
            if (tier != null && tier.IsActive)
            {
                priceTierName = tier.TierName;
            }
            else
            {
                // Tier not found or inactive — clear the reference (don't persist stale/invalid tier ID)
                productPriceTierId = null;
            }
        }

        // Insert line
        var invoiceLine = new InvoiceLine
        {
            InvoiceId = invoiceId,
            Description = description,
            Quantity = quantity,
            UnitPrice = unitPrice,
            VatRate = vatRate,
            Discount = discount,
            DiscountType = discountType,
            CostPrice = costPrice,
            LineTotal = lineTotal,
            SortOrder = nextSortOrder,
            ReferenceUrl = referenceUrl,
            Subtitle = subtitle,
            InvoiceSectionId = invoiceSectionId,
            ProductCode = productCode,
            IsReverseCharge = isReverseCharge,
            ProductPriceTierId = productPriceTierId,
            PriceTierName = priceTierName
        };

        var lineId = await _invoiceLineRepository.InsertAsync(invoiceLine);
        invoiceLine.Id = lineId;

        // Auto-populate product catalog after line item persistence
        var addLineUserId = _httpContextAccessor.HttpContext?.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? _httpContextAccessor.HttpContext?.User?.Identity?.Name ?? string.Empty;
        await _productService.AutoPopulateFromLineItemAsync(
            productCode,
            description,
            unitPrice,
            vatRate,
            addLineUserId);

        // Recompute invoice totals
        await RecomputeAndUpdateTotalsAsync(invoiceId);

        // Keep the (unsubmitted) VAT period's persisted figures in sync when editing an issued invoice.
        await RefreshVatPeriodFiguresIfNeededAsync(invoice);

        // Write audit log
        var auditLog = new AuditLog
        {
            BusinessId = businessId,
            UserId = null,
            Action = invoice.InvoiceStatusTypeId == InvoiceStatusIssued ? "IssuedInvoiceLineAdded" : "LineAdded",
            TableName = "Invoice",
            RecordId = invoiceId.ToString(),
            OldValues = null,
            NewValues = $"LineId={lineId}, Description={description}, Qty={quantity}, UnitPrice={unitPrice}, LineTotal={lineTotal}",
            Timestamp = DateTime.UtcNow
        };
        await _auditLogRepository.InsertAsync(auditLog);

        return invoiceLine;
    }

    public async Task UpdateLineAsync(int lineId, string description, decimal quantity,
        decimal unitPrice, decimal vatRate, decimal discount, string discountType,
        decimal? costPrice, string? referenceUrl, string? subtitle, int? invoiceSectionId,
        bool isReverseCharge = false)
    {
        // Validation: Reverse Charge Invariant
        if (isReverseCharge && vatRate > 0)
            throw new ArgumentException("Reverse charge lines require 0% VAT");

        var businessId = _currentTenantService.CurrentBusinessId;

        var line = await _invoiceLineRepository.GetByIdAsync(lineId);
        if (line == null)
        {
            throw new InvalidOperationException("Invoice line not found");
        }

        if (line.IsAdjustmentLine)
            throw new InvalidOperationException("Adjustment lines cannot be modified through the line item editing flow. Use the Bulk Discount feature instead.");

        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(line.InvoiceId, businessId);
        if (invoice == null)
        {
            throw new InvalidOperationException("Invoice not found");
        }

        await EnsureEditableAsync(invoice);

        // Capture old values for audit
        var oldValues = $"Description={line.Description}, Qty={line.Quantity}, UnitPrice={line.UnitPrice}, VatRate={line.VatRate}, Discount={line.Discount}, DiscountType={line.DiscountType}, LineTotal={line.LineTotal}";

        // Compute new LineTotal
        var baseAmount = quantity * unitPrice;
        decimal lineTotal;

        if (discountType == "Percentage")
        {
            lineTotal = baseAmount * (1 - discount / 100m);
        }
        else // Fixed
        {
            lineTotal = baseAmount - discount;
        }

        // Update line fields
        line.Description = description;
        line.Quantity = quantity;
        line.UnitPrice = unitPrice;
        line.VatRate = vatRate;
        line.Discount = discount;
        line.DiscountType = discountType;
        line.CostPrice = costPrice;
        line.LineTotal = lineTotal;
        line.ReferenceUrl = referenceUrl;
        line.Subtitle = subtitle;
        line.InvoiceSectionId = invoiceSectionId;
        line.IsReverseCharge = isReverseCharge;

        await _invoiceLineRepository.UpdateAsync(line);

        // Recompute invoice totals
        await RecomputeAndUpdateTotalsAsync(line.InvoiceId);

        // Keep the (unsubmitted) VAT period's persisted figures in sync when editing an issued invoice.
        await RefreshVatPeriodFiguresIfNeededAsync(invoice);

        // Write audit log
        var newValues = $"Description={description}, Qty={quantity}, UnitPrice={unitPrice}, VatRate={vatRate}, Discount={discount}, DiscountType={discountType}, LineTotal={lineTotal}";
        var auditLog = new AuditLog
        {
            BusinessId = businessId,
            UserId = null,
            Action = invoice.InvoiceStatusTypeId == InvoiceStatusIssued ? "IssuedInvoiceLineUpdated" : "LineUpdated",
            TableName = "Invoice",
            RecordId = invoice.Id.ToString(),
            OldValues = oldValues,
            NewValues = newValues,
            Timestamp = DateTime.UtcNow
        };
        await _auditLogRepository.InsertAsync(auditLog);
    }

    public async Task RemoveLineAsync(int lineId)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        var line = await _invoiceLineRepository.GetByIdAsync(lineId);
        if (line == null)
        {
            throw new InvalidOperationException("Invoice line not found");
        }

        if (line.IsAdjustmentLine)
            throw new InvalidOperationException("Adjustment lines cannot be modified through the line item editing flow. Use the Bulk Discount feature instead.");

        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(line.InvoiceId, businessId);
        if (invoice == null)
        {
            throw new InvalidOperationException("Invoice not found");
        }

        await EnsureEditableAsync(invoice);

        // Delete line
        await _invoiceLineRepository.DeleteAsync(lineId);

        // Recompute invoice totals from remaining lines
        await RecomputeAndUpdateTotalsAsync(line.InvoiceId);

        // Keep the (unsubmitted) VAT period's persisted figures in sync when editing an issued invoice.
        await RefreshVatPeriodFiguresIfNeededAsync(invoice);

        // Write audit log
        var auditLog = new AuditLog
        {
            BusinessId = businessId,
            UserId = null,
            Action = invoice.InvoiceStatusTypeId == InvoiceStatusIssued ? "IssuedInvoiceLineRemoved" : "LineRemoved",
            TableName = "Invoice",
            RecordId = invoice.Id.ToString(),
            OldValues = $"LineId={lineId}, Description={line.Description}, Qty={line.Quantity}, UnitPrice={line.UnitPrice}, LineTotal={line.LineTotal}",
            NewValues = null,
            Timestamp = DateTime.UtcNow
        };
        await _auditLogRepository.InsertAsync(auditLog);
    }

    public async Task<ServiceResult> ReassignVatPeriodAsync(int invoiceId, int targetPeriodId)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        // 1. Invoice exists and belongs to current business
        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);
        if (invoice == null)
            return ServiceResult.Fail("Invoice not found.");

        // 2. Invoice is not deleted
        if (invoice.IsDeleted)
            return ServiceResult.Fail("Cannot reassign a deleted invoice.");

        // 3. Target period exists
        var targetPeriod = await _vatSubmissionPeriodRepository.GetByIdAndBusinessIdAsync(targetPeriodId, businessId);
        if (targetPeriod == null)
            return ServiceResult.Fail("Target VAT period not found.");

        // 4. Target period belongs to same business
        if (targetPeriod.BusinessId != invoice.BusinessId)
            return ServiceResult.Fail("Target period does not belong to this business.");

        // 5. Target period is not already submitted
        var submission = await _vatSubmissionRepository.GetByPeriodIdAndBusinessIdAsync(targetPeriodId, businessId);
        if (submission != null && submission.IsSubmitted)
            return ServiceResult.Fail("Cannot reassign to a period that has already been submitted.");

        // 6. Invoice is not already assigned to target period
        if (invoice.VatSubmissionPeriodId == targetPeriodId)
            return ServiceResult.Fail("Invoice is already assigned to this period.");

        // 7. Execute update + audit log
        var oldPeriodId = invoice.VatSubmissionPeriodId;
        await _invoiceRepository.UpdateVatPeriodAsync(invoiceId, targetPeriodId);

        var auditLog = new AuditLog
        {
            BusinessId = businessId,
            UserId = null,
            Action = "VatPeriodReassigned",
            TableName = "Invoice",
            RecordId = invoiceId.ToString(),
            OldValues = oldPeriodId.HasValue ? $"VatSubmissionPeriodId={oldPeriodId.Value}" : "VatSubmissionPeriodId=NULL",
            NewValues = $"VatSubmissionPeriodId={targetPeriodId}",
            Timestamp = DateTime.UtcNow
        };
        await _auditLogRepository.InsertAsync(auditLog);

        return ServiceResult.Ok();
    }

    /// <summary>
    /// Determines the appropriate VAT submission period for an invoice based on its date.
    /// Finds the natural period by date-range match, checks if it's submitted,
    /// and cascades forward to the first unsubmitted period if necessary.
    /// </summary>
    private async Task<int?> AssignVatPeriodAsync(int businessId, DateOnly invoiceDate)
    {
        // 1. Find the natural period (date-range match for businessId)
        var naturalPeriod = await _vatSubmissionPeriodRepository.GetByDateAndBusinessIdAsync(invoiceDate, businessId);

        // 2. If no period found → return null
        if (naturalPeriod == null)
            return null;

        // 3. Check if natural period has a submitted VatSubmission
        var submission = await _vatSubmissionRepository.GetByPeriodIdAndBusinessIdAsync(naturalPeriod.Id, businessId);

        // 4. If not submitted (or no submission exists) → return natural period's Id
        if (submission == null || !submission.IsSubmitted)
            return naturalPeriod.Id;

        // 5. If submitted → search forward for first unsubmitted period
        var unsubmittedPeriods = await _vatSubmissionPeriodRepository.GetUnsubmittedPeriodsFromAsync(
            businessId, naturalPeriod.PeriodEndDate.AddDays(1));

        // 6. If no unsubmitted period found → return null
        if (unsubmittedPeriods.Count == 0)
            return null;

        return unsubmittedPeriods[0].Id;
    }

    public async Task<ServiceResult<ReassignmentImpactDto>> GetReassignmentImpactAsync(int invoiceId, int targetPeriodId)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        // 1. Get the invoice
        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);
        if (invoice == null)
            return ServiceResult<ReassignmentImpactDto>.Fail("Invoice not found.");

        // 2. Get the source period (invoice's current VatSubmissionPeriodId)
        if (!invoice.VatSubmissionPeriodId.HasValue)
            return ServiceResult<ReassignmentImpactDto>.Fail("Invoice is not assigned to a VAT period.");

        var sourcePeriod = await _vatSubmissionPeriodRepository.GetByIdAndBusinessIdAsync(
            invoice.VatSubmissionPeriodId.Value, businessId);
        if (sourcePeriod == null)
            return ServiceResult<ReassignmentImpactDto>.Fail("Source VAT period not found.");

        // 3. Get the target period
        var targetPeriod = await _vatSubmissionPeriodRepository.GetByIdAndBusinessIdAsync(targetPeriodId, businessId);
        if (targetPeriod == null)
            return ServiceResult<ReassignmentImpactDto>.Fail("Target VAT period not found.");

        // 4. Get current Output VAT totals for both periods from VatSubmission records
        var sourceSubmission = await _vatSubmissionRepository.GetByPeriodIdAndBusinessIdAsync(
            sourcePeriod.Id, businessId);
        var targetSubmission = await _vatSubmissionRepository.GetByPeriodIdAndBusinessIdAsync(
            targetPeriod.Id, businessId);

        var sourceCurrentOutputVat = sourceSubmission?.TotalOutputVat ?? 0m;
        var targetCurrentOutputVat = targetSubmission?.TotalOutputVat ?? 0m;

        // 5. Compute projected Output VAT
        var sourceProjected = sourceCurrentOutputVat - invoice.TaxAmount;
        var targetProjected = targetCurrentOutputVat + invoice.TaxAmount;

        // 6. Get currency symbol from business profile
        var profile = await _portalDbContext.BusinessProfiles
            .FirstOrDefaultAsync(bp => bp.BusinessId == businessId);
        var currencySymbol = profile?.CurrencySymbol ?? "€";

        // 7. Return ReassignmentImpactDto
        var impact = new ReassignmentImpactDto
        {
            InvoiceNumber = invoice.InvoiceNumber,
            TaxAmount = invoice.TaxAmount,
            SourcePeriodLabel = sourcePeriod.PeriodLabel ?? $"{sourcePeriod.PeriodStartDate:MMM yyyy}",
            TargetPeriodLabel = targetPeriod.PeriodLabel ?? $"{targetPeriod.PeriodStartDate:MMM yyyy}",
            SourcePeriodProjectedOutputVat = sourceProjected,
            TargetPeriodProjectedOutputVat = targetProjected,
            CurrencySymbol = currencySymbol
        };

        return ServiceResult<ReassignmentImpactDto>.Ok(impact);
    }

    public async Task<List<VatPeriodOptionDto>> GetUnsubmittedPeriodsAsync(int invoiceId)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        var periods = await _vatSubmissionPeriodRepository.GetUnsubmittedPeriodsFromAsync(businessId, DateOnly.MinValue);

        return periods
            .Select(p => new VatPeriodOptionDto { Id = p.Id, PeriodLabel = p.PeriodLabel })
            .ToList();
    }

    private async Task RecomputeAndUpdateTotalsAsync(int invoiceId)
    {
        var businessId = _currentTenantService.CurrentBusinessId;

        // Transaction nesting safety — avoid nested transaction exceptions
        var ownsTransaction = _portalDbContext.Database.CurrentTransaction == null;
        IDbContextTransaction? transaction = ownsTransaction
            ? await _portalDbContext.Database.BeginTransactionAsync()
            : null;

        try
        {
            var lines = await _invoiceLineRepository.GetByInvoiceIdAsync(invoiceId);

            var normalLines = lines.Where(l => !l.IsAdjustmentLine).ToList();
            var adjustmentLine = lines.FirstOrDefault(l => l.IsAdjustmentLine);

            // Subtotal = sum of normal line totals only (after per-line discounts)
            var subtotal = normalLines.Sum(l => l.LineTotal);

            // Auto-recalculate percentage adjustment lines when subtotal changes
            if (adjustmentLine != null && adjustmentLine.DiscountType == "Percentage")
            {
                var expectedLineTotal = -Math.Round(subtotal * adjustmentLine.Discount / 100m, 2, MidpointRounding.AwayFromZero);
                if (adjustmentLine.LineTotal != expectedLineTotal)
                {
                    adjustmentLine.LineTotal = expectedLineTotal;
                    adjustmentLine.Description = $"Invoice Discount ({adjustmentLine.Discount}%)";
                    await _invoiceLineRepository.UpdateAsync(adjustmentLine);
                }
            }

            // Tax = sum of per-line tax (only normal lines contribute tax)
            // Rounded at aggregate level to match existing production behavior
            var taxAmount = Math.Round(normalLines.Sum(l => l.LineTotal * l.VatRate / 100m), 2);

            // TotalAmount = sum of ALL line totals (including adjustment) + tax
            var adjustmentAmount = adjustmentLine?.LineTotal ?? 0m;
            var totalAmount = subtotal + adjustmentAmount + taxAmount;

            var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);
            if (invoice != null)
            {
                invoice.Subtotal = subtotal;
                invoice.TaxAmount = taxAmount;
                invoice.TotalAmount = totalAmount;
                invoice.UpdatedAtUtc = DateTime.UtcNow;
                await _invoiceRepository.UpdateAsync(invoice);
            }

            if (ownsTransaction) await transaction!.CommitAsync();
        }
        catch (Exception ex)
        {
            if (ownsTransaction) await transaction!.RollbackAsync();
            throw;
        }
    }

    public async Task<BulkDiscountResult> ApplyBulkDiscountAsync(int invoiceId, string discountType, decimal discountValue)
    {
        var businessId = _currentTenantService.CurrentBusinessId;
        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);
        if (invoice == null)
            throw new InvalidOperationException("Invoice not found");
        await EnsureEditableAsync(invoice);

        // Validate discount type
        if (discountType != "Percentage" && discountType != "Fixed")
            throw new ArgumentException("Discount type must be 'Percentage' or 'Fixed'");

        // Get normal lines and compute subtotal
        var lines = await _invoiceLineRepository.GetByInvoiceIdAsync(invoiceId);
        var normalLines = lines.Where(l => !l.IsAdjustmentLine).ToList();
        var subtotal = normalLines.Sum(l => l.LineTotal);
        var grossSubtotal = normalLines.Sum(l => l.Quantity * l.UnitPrice);
        var lineDiscounts = grossSubtotal - subtotal;
        var netAmount = subtotal; // net before invoice discount

        // Validate value and compute LineTotal
        decimal lineTotal;
        if (discountType == "Percentage")
        {
            if (discountValue < 0.01m || discountValue > 100m)
                throw new ArgumentException("Percentage must be between 0.01 and 100 inclusive");
            if (subtotal == 0)
                throw new ArgumentException("Cannot apply percentage discount to an invoice with zero subtotal");
            lineTotal = -Math.Round(subtotal * discountValue / 100m, 2, MidpointRounding.AwayFromZero);
        }
        else // Fixed
        {
            if (discountValue < 0.01m || discountValue > 999_999_999.99m)
                throw new ArgumentException("Fixed amount must be between 0.01 and 999,999,999.99");
            if (Math.Round(discountValue, 2) != discountValue)
                throw new ArgumentException("Fixed amount must have at most 2 decimal places");
            if (discountValue > netAmount)
                throw new ArgumentException($"Discount cannot exceed the available net amount ({invoice.CurrencyCode} {netAmount:F2})");
            lineTotal = -discountValue;
        }

        // Resolve currency symbol for description
        var currencySymbol = GetCurrencySymbol(invoice.CurrencyCode);
        var description = discountType == "Percentage"
            ? $"Invoice Discount ({discountValue}%)"
            : $"Invoice Discount (-{currencySymbol}{discountValue:F2})";

        // Wrap in transaction
        var ownsTransaction = _portalDbContext.Database.CurrentTransaction == null;
        IDbContextTransaction? transaction = ownsTransaction
            ? await _portalDbContext.Database.BeginTransactionAsync()
            : null;

        try
        {
            // Capture old adjustment for audit
            var existingAdjustment = lines.FirstOrDefault(l => l.IsAdjustmentLine);
            string? oldDiscountType = existingAdjustment?.DiscountType;
            decimal? oldDiscountValue = existingAdjustment?.Discount;
            decimal? oldLineTotal = existingAdjustment?.LineTotal;

            // Delete existing adjustment line if present
            if (existingAdjustment != null)
            {
                await _invoiceLineRepository.DeleteAsync(existingAdjustment.Id);
            }

            // Determine next SortOrder
            var maxSortOrder = normalLines.Count > 0 ? normalLines.Max(l => l.SortOrder) : 0;

            // Insert new adjustment line
            var adjustmentLine = new InvoiceLine
            {
                InvoiceId = invoiceId,
                Description = description,
                Quantity = 1,
                UnitPrice = 0,
                VatRate = 0,
                Discount = discountValue,
                DiscountType = discountType,
                CostPrice = null,
                LineTotal = lineTotal,
                SortOrder = maxSortOrder + 1,
                ReferenceUrl = null,
                Subtitle = null,
                InvoiceSectionId = null,
                ProductCode = null,
                IsReverseCharge = false,
                IsAdjustmentLine = true,
                ProductTypeId = null,
                ProductPriceTierId = null,
                PriceTierName = null
            };

            await _invoiceLineRepository.InsertAsync(adjustmentLine);

            // Recompute totals
            await RecomputeAndUpdateTotalsAsync(invoiceId);

            // Audit log
            var userId = _httpContextAccessor.HttpContext?.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "";
            var auditDescription = existingAdjustment != null
                ? $"Bulk discount replaced: {oldDiscountType} {oldDiscountValue} (LineTotal {oldLineTotal}) → {discountType} {discountValue} (LineTotal {lineTotal})"
                : $"Bulk discount applied: {discountType} {discountValue} (LineTotal {lineTotal})";

            var auditLog = new AuditLog
            {
                BusinessId = businessId,
                UserId = userId,
                Action = existingAdjustment != null ? "BulkDiscountReplaced" : "BulkDiscountApplied",
                TableName = "Invoice",
                RecordId = invoiceId.ToString(),
                OldValues = existingAdjustment != null ? $"DiscountType={oldDiscountType}, Discount={oldDiscountValue}, LineTotal={oldLineTotal}" : null,
                NewValues = $"DiscountType={discountType}, Discount={discountValue}, LineTotal={lineTotal}",
                Timestamp = DateTime.UtcNow
            };
            await _auditLogRepository.InsertAsync(auditLog);

            // Get totals while still in transaction context
            var totals = await GetTotalsBreakdownAsync(invoiceId);

            if (ownsTransaction) await transaction!.CommitAsync();

            // After commit, keep the (unsubmitted) VAT period's persisted figures in sync for issued invoices.
            if (ownsTransaction)
                await RefreshVatPeriodFiguresIfNeededAsync(invoice);

            // Return totals breakdown
            return BulkDiscountResult.Ok(totals);
        }
        catch (Exception ex)
        {
            if (ownsTransaction && transaction != null) await transaction.RollbackAsync();
            throw;
        }
    }

    public async Task<BulkDiscountResult> RemoveBulkDiscountAsync(int invoiceId)
    {
        var businessId = _currentTenantService.CurrentBusinessId;
        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);
        if (invoice == null)
            throw new InvalidOperationException("Invoice not found");
        await EnsureEditableAsync(invoice);

        var adjustmentLine = await _invoiceLineRepository.GetAdjustmentLineByInvoiceIdAsync(invoiceId);
        if (adjustmentLine == null)
            throw new InvalidOperationException("No bulk discount exists on this invoice");

        // Capture for audit
        var oldDiscountType = adjustmentLine.DiscountType;
        var oldDiscountValue = adjustmentLine.Discount;
        var oldLineTotal = adjustmentLine.LineTotal;

        var ownsTransaction = _portalDbContext.Database.CurrentTransaction == null;
        IDbContextTransaction? transaction = ownsTransaction
            ? await _portalDbContext.Database.BeginTransactionAsync()
            : null;

        try
        {
            await _invoiceLineRepository.DeleteAsync(adjustmentLine.Id);
            await RecomputeAndUpdateTotalsAsync(invoiceId);

            // Audit log
            var userId = _httpContextAccessor.HttpContext?.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "";
            var auditLog = new AuditLog
            {
                BusinessId = businessId,
                UserId = userId,
                Action = "BulkDiscountRemoved",
                TableName = "Invoice",
                RecordId = invoiceId.ToString(),
                OldValues = $"DiscountType={oldDiscountType}, Discount={oldDiscountValue}, LineTotal={oldLineTotal}",
                NewValues = null,
                Timestamp = DateTime.UtcNow
            };
            await _auditLogRepository.InsertAsync(auditLog);

            // Get totals while still in transaction context
            var totals = await GetTotalsBreakdownAsync(invoiceId);

            if (ownsTransaction) await transaction!.CommitAsync();

            // After commit, keep the (unsubmitted) VAT period's persisted figures in sync for issued invoices.
            if (ownsTransaction)
                await RefreshVatPeriodFiguresIfNeededAsync(invoice);

            return BulkDiscountResult.Ok(totals);
        }
        catch (Exception ex)
        {
            if (ownsTransaction && transaction != null) await transaction.RollbackAsync();
            throw;
        }
    }

    public async Task<DocumentTotalsBreakdown> GetTotalsBreakdownAsync(int invoiceId)
    {
        var businessId = _currentTenantService.CurrentBusinessId;
        var invoice = await _invoiceRepository.GetByIdAndBusinessIdAsync(invoiceId, businessId);
        if (invoice == null)
            throw new InvalidOperationException("Invoice not found");

        var lines = await _invoiceLineRepository.GetByInvoiceIdAsync(invoiceId);
        var normalLines = lines.Where(l => !l.IsAdjustmentLine).ToList();
        var adjustmentLine = lines.FirstOrDefault(l => l.IsAdjustmentLine);

        var grossSubtotal = normalLines.Sum(l => l.Quantity * l.UnitPrice);
        var netSubtotal = normalLines.Sum(l => l.LineTotal);
        var lineDiscounts = grossSubtotal - netSubtotal;
        var invoiceDiscount = adjustmentLine != null ? Math.Abs(adjustmentLine.LineTotal) : 0m;
        var netAmount = netSubtotal - invoiceDiscount;
        var vat = Math.Round(normalLines.Sum(l => l.LineTotal * l.VatRate / 100m), 2);
        var total = netAmount + vat;

        return new DocumentTotalsBreakdown
        {
            GrossSubtotal = grossSubtotal,
            NetSubtotal = netSubtotal,
            LineDiscounts = lineDiscounts,
            InvoiceDiscount = invoiceDiscount,
            NetAmount = netAmount,
            Vat = vat,
            Total = total,
            DiscountType = adjustmentLine?.DiscountType,
            DiscountValue = adjustmentLine?.Discount,
            HasInvoiceDiscount = adjustmentLine != null,
            HasLineDiscounts = lineDiscounts > 0,
            CurrencyCode = invoice.CurrencyCode
        };
    }

    private static string GetCurrencySymbol(string currencyCode)
    {
        return currencyCode switch
        {
            "EUR" => "€",
            "GBP" => "£",
            "USD" => "$",
            "ZAR" => "R",
            _ => currencyCode + " "
        };
    }
}
