using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Models.Outreach;

/// <summary>A team member who can be designated as an outcome reviewer.</summary>
public record ReviewerOption(string UserId, string DisplayName, bool IsSelected);

/// <summary>The Outcome review page (mockup tab 9).</summary>
public class OutcomeReviewViewModel
{
    public required OutcomeReviewPage Pending { get; init; }
    public required IReadOnlyList<ReplyReceivedRow> Replies { get; init; }
    public required IReadOnlyList<ReviewerOption> ReviewerOptions { get; init; }

    /// <summary>"Reading", "Pending approval", "Failing" or "Not set up", for the Reply mailbox figure.</summary>
    public required string MailboxState { get; init; }

    public DateTime? LastReadAtUtc { get; init; }
    public bool CanReview { get; init; }
    public bool CanEditReviewers { get; init; }
    public int EscalationHours { get; init; }
    public int DigestMinutes { get; init; }

    public int PageSize => OutcomeReviewService.PageSize;
}

public class OutcomeReviewRequest
{
    public int Id { get; set; }
    public string? Reason { get; set; }
}

public class SaveOutcomeReviewersRequest
{
    public List<string>? UserIds { get; set; }
}
