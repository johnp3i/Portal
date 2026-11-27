using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Services;

namespace Portal.Web.Controllers;

/// <summary>
/// Unified management page for all shared document links (quotations and invoices).
/// </summary>
[Authorize]
[Route("shared-links")]
public class SharedLinksController : Controller
{
    private readonly ProposalShareRepository _proposalShareRepository;
    private readonly IInvoiceSharingService _invoiceSharingService;
    private readonly ICurrentTenantService _tenantService;
    private readonly PortalDbContext _dbContext;

    public SharedLinksController(
        ProposalShareRepository proposalShareRepository,
        IInvoiceSharingService invoiceSharingService,
        ICurrentTenantService tenantService,
        PortalDbContext dbContext)
    {
        _proposalShareRepository = proposalShareRepository;
        _invoiceSharingService = invoiceSharingService;
        _tenantService = tenantService;
        _dbContext = dbContext;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        var businessId = _tenantService.CurrentBusinessId;

        var proposalShares = await _proposalShareRepository.GetByBusinessIdAsync(businessId);
        var invoiceShares = await _invoiceSharingService.GetSharesByBusinessIdAsync(businessId);

        // Resolve the documents' REAL numbers (what the Invoices / Quotations lists show). The share
        // rows only carry the document's database Id; building "INV-{business}-{Id}" from that id
        // produced a number that does not exist (e.g. INV-1-01210 for invoice INV-1-00101), because
        // the invoice number comes from a per-business sequence, not from the row id.
        // Two batched lookups, scoped to this business.
        var invoiceIds = invoiceShares.Select(s => s.InvoiceId).Distinct().ToList();
        var invoiceNumbers = invoiceIds.Count == 0
            ? new Dictionary<int, string>()
            : await _dbContext.Invoices.IgnoreQueryFilters().AsNoTracking()
                .Where(i => i.BusinessId == businessId && invoiceIds.Contains(i.Id))
                .ToDictionaryAsync(i => i.Id, i => i.InvoiceNumber);

        var quotationIds = proposalShares.Select(s => s.QuotationId).Distinct().ToList();
        var quotationReferences = quotationIds.Count == 0
            ? new Dictionary<int, string>()
            : await _dbContext.Quotations.IgnoreQueryFilters().AsNoTracking()
                .Where(q => q.BusinessId == businessId && quotationIds.Contains(q.Id))
                .ToDictionaryAsync(q => q.Id, q => q.Reference);

        var links = new List<SharedLinkViewModel>();

        foreach (var ps in proposalShares)
        {
            links.Add(new SharedLinkViewModel
            {
                Id = ps.Id,
                DocumentType = "Quotation",
                DocumentReference = quotationReferences.TryGetValue(ps.QuotationId, out var quoRef) && !string.IsNullOrWhiteSpace(quoRef)
                    ? quoRef
                    : $"QUO-{ps.BusinessId}-{ps.QuotationId:D5}", // fallback if the document can't be found
                CustomerName = "",
                CustomerEmail = ps.CustomerEmail,
                ShareToken = ps.ShareToken,
                CreatedAtUtc = ps.CreatedAtUtc,
                ExpiresAtUtc = ps.ExpiresAtUtc,
                IsActive = ps.IsActive,
                Status = DeriveStatus(ps.IsActive, ps.ExpiresAtUtc)
            });
        }

        foreach (var invShare in invoiceShares)
        {
            links.Add(new SharedLinkViewModel
            {
                Id = invShare.Id,
                DocumentType = "Invoice",
                DocumentReference = invoiceNumbers.TryGetValue(invShare.InvoiceId, out var invNo) && !string.IsNullOrWhiteSpace(invNo)
                    ? invNo
                    : $"INV-{invShare.BusinessId}-{invShare.InvoiceId:D5}", // fallback if the document can't be found
                CustomerName = "",
                CustomerEmail = invShare.CustomerEmail,
                ShareToken = invShare.ShareToken,
                CreatedAtUtc = invShare.CreatedAtUtc,
                ExpiresAtUtc = invShare.ExpiresAtUtc,
                IsActive = invShare.IsActive,
                Status = DeriveStatus(invShare.IsActive, invShare.ExpiresAtUtc)
            });
        }

        // Sort by most recent first
        links = links.OrderByDescending(l => l.CreatedAtUtc).ToList();

        return View(links);
    }

    [HttpPost("cancel-proposal/{id}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelProposal(int id)
    {
        var businessId = _tenantService.CurrentBusinessId;
        await _proposalShareRepository.DeactivateByIdAsync(id, businessId);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("cancel-invoice/{id}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelInvoice(int id)
    {
        await _invoiceSharingService.CancelShareAsync(id);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("reactivate-proposal/{id}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReactivateProposal(int id)
    {
        var businessId = _tenantService.CurrentBusinessId;
        await _proposalShareRepository.ReactivateByIdAsync(id, businessId);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("reactivate-invoice/{id}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReactivateInvoice(int id)
    {
        var businessId = _tenantService.CurrentBusinessId;
        await _invoiceSharingService.ReactivateShareAsync(id);
        return RedirectToAction(nameof(Index));
    }

    private static string DeriveStatus(bool isActive, DateTimeOffset expiresAtUtc)
    {
        if (!isActive) return "Cancelled";
        if (expiresAtUtc <= DateTimeOffset.UtcNow) return "Expired";
        return "Active";
    }
}
