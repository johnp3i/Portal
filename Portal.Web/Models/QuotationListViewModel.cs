using Portal.Infrastructure.Entities;
using Portal.Infrastructure.Models;

namespace Portal.Web.Models;

public class QuotationListViewModel
{
    public List<QuotationListDto> Quotations { get; set; } = new();
    public PagedResult<QuotationListDto> PagedQuotations { get; set; } = new();
    public int? StatusFilter { get; set; }
    public int? CustomerFilter { get; set; }
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    /// <summary>The remembered period name ("this_month", "all", "custom", or empty for no period filter).</summary>
    public string Range { get; set; } = string.Empty;
    public string? SearchTerm { get; set; }
    public List<Customer> Customers { get; set; } = new();
    public List<QuotationStatusType> Statuses { get; set; } = new();
}
