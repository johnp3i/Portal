using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Models.Outreach;

// Phase B reporting (task 23.3, mockup tabs 6 and 16): request bodies and view models.

/// <summary>Add one campaign note (R27.10, R27.11).</summary>
public class CampaignNoteRequest
{
    public int CampaignId { get; set; }
    public byte Category { get; set; }
    public string? NoteText { get; set; }
}

/// <summary>Save the attribution of one prospect. Counts are text so a blank stays Unknown and a bad value is named (R27.2, R27.3).</summary>
public class ProspectAttributionRequest
{
    public int ProspectId { get; set; }
    public string? TrialRegistrations { get; set; }
    public string? ActivatedTrials { get; set; }
    public string? PaidSubscriptions { get; set; }
    public string? Note { get; set; }
}

/// <summary>One membership choice of the group form: "included", "excluded" or "notchosen".</summary>
public class GroupMembershipRequest
{
    public int CampaignId { get; set; }
    public string? Membership { get; set; }
    public string? ExclusionNote { get; set; }
}

/// <summary>Create or update an evaluation group and its memberships (R27.14 to R27.18).</summary>
public class SaveEvaluationGroupRequest
{
    public int? GroupId { get; set; }
    public string? Name { get; set; }
    public string? MarketCode { get; set; }
    public string? RegionLabel { get; set; }
    public List<GroupMembershipRequest> Memberships { get; set; } = new();
}

/// <summary>The Email results card and campaign notes on the campaign Overview page (mockup tab 16 A).</summary>
public class CampaignEmailResultsViewModel
{
    public int CampaignId { get; init; }
    public string CampaignName { get; init; } = string.Empty;
    public DateOnly ReportDate { get; init; }
    public CampaignResults Results { get; init; } = null!;
    public Dictionary<string, string> UserNames { get; init; } = new();

    public static string CategoryPill(CampaignNoteCategory category) => category switch
    {
        CampaignNoteCategory.Objections => "pill-amber",
        CampaignNoteCategory.ReplyPatterns => "pill-blue",
        CampaignNoteCategory.OnboardingFriction => "pill-red",
        _ => "pill-grey"
    };
}

/// <summary>The evaluation groups list (mockup tab 16 C).</summary>
public class EvaluationGroupsViewModel
{
    public List<GroupListRow> Rows { get; init; } = new();
    public int TotalCount { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int TotalPages => TotalCount == 0 ? 1 : (int)Math.Ceiling((double)TotalCount / PageSize);
}

/// <summary>Shared display helpers of the reporting pages.</summary>
public static class OutreachReportFormat
{
    private static readonly System.Globalization.CultureInfo Culture = System.Globalization.CultureInfo.InvariantCulture;

    /// <summary>"3.33%" or "Not available" when nobody was contacted (R27.6, R27.23).</summary>
    public static string Conversion(ReportFigures figures) =>
        figures.ConversionRatePercent.HasValue ? figures.ConversionRatePercent.Value.ToString("0.00", Culture) + "%" : "Not available";

    /// <summary>"2 Oct – 18 Dec 2026", or "No real email yet" when the window has no start.</summary>
    public static string Window(ReportFigures figures) => figures.WindowStart.HasValue
        ? figures.WindowStart.Value.ToString(figures.WindowStart.Value.Year == figures.WindowEnd.Year ? "d MMM" : "d MMM yyyy", Culture)
          + " – " + figures.WindowEnd.ToString("d MMM yyyy", Culture)
        : "No real email yet";

    public static string CampaignStatus(byte status) => status switch { 1 => "DRAFT", 2 => "ACTIVE", 3 => "CLOSED", _ => "STATUS " + status };

    public static string CampaignStatusPill(byte status) => status switch { 2 => "pill-green", 3 => "pill-grey", _ => "pill-amber" };
}
