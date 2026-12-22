using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Models.Outreach;

// Phase C data protection (task 25.1, mockup tab 17): request bodies and the page model.

/// <summary>Export, record an objection for, or erase one prospect.</summary>
public class SubjectRequest
{
    public int ProspectId { get; set; }

    /// <summary>For an erasure: the address typed to confirm.</summary>
    public string? TypedAddress { get; set; }
}

/// <summary>Set or remove the retention hold of a prospect.</summary>
public class RetentionHoldRequest
{
    public int ProspectId { get; set; }
    public bool IsHold { get; set; }
}

/// <summary>Switch the retention job on, or back to preview mode (Super Admin).</summary>
public class RetentionEnforcementRequest
{
    public bool IsEnforced { get; set; }
}

/// <summary>The Data requests page: the subject access search and the retention card.</summary>
public class DataRequestsViewModel
{
    public string SearchAddress { get; init; } = string.Empty;

    /// <summary>Null until an address was searched.</summary>
    public SubjectSearchResult? Search { get; init; }

    public RetentionOverview Retention { get; init; } = null!;

    /// <summary>A business owner or a Super Admin: may record an objection or erase.</summary>
    public bool CanAct { get; init; }

    public bool IsSuperAdmin { get; init; }
}
