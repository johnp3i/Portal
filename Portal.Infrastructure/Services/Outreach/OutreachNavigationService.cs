using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>The counts the outreach menu group and the page strip show (mockup tab 15, option A1).</summary>
public record OutreachNavigationCounts(IReadOnlyList<ReviewCampaignCount> Campaigns, int UnknownCount, int PendingOutcomeReviews = 0)
{
    public int ReviewTotal => Campaigns.Sum(campaign => campaign.Total);

    public static readonly OutreachNavigationCounts Empty = new(Array.Empty<ReviewCampaignCount>(), 0);
}

/// <summary>
/// Counts for the email outreach navigation: emails waiting for review per campaign and emails in
/// Unknown status. Scoped, and read once per request: the menu, the strip and the Campaigns page
/// share the same result. Failed emails are not counted, because they stay Failed until someone
/// retries them and the badge would never clear; Unknown always needs a decision.
/// </summary>
public class OutreachNavigationService
{
    private readonly OutreachMessageRepository _messageRepository;
    private readonly OutcomeRepository? _outcomeRepository;
    private readonly Dictionary<int, OutreachNavigationCounts> _perRequest = new();

    public OutreachNavigationService(OutreachMessageRepository messageRepository, OutcomeRepository? outcomeRepository = null)
    {
        _messageRepository = messageRepository;
        _outcomeRepository = outcomeRepository;
    }

    public async Task<OutreachNavigationCounts> GetCountsAsync(int businessId)
    {
        try
        {
            if (_perRequest.TryGetValue(businessId, out var cached))
                return cached;

            var counts = new OutreachNavigationCounts(
                await _messageRepository.GetReviewCountsAsync(businessId),
                await _messageRepository.CountByStatusAsync(businessId, OutreachMessageStatus.Unknown),
                _outcomeRepository == null ? 0 : await _outcomeRepository.CountPendingAsync(businessId));
            _perRequest[businessId] = counts;
            return counts;
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
