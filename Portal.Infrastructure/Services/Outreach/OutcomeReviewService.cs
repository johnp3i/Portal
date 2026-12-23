using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>One page of Pending automatic outcomes for the review page (mockup tab 9).</summary>
public record OutcomeReviewPage(List<PendingOutcomeRow> Rows, int Total, int Page, int TotalPages, DateTime? OldestPendingAtUtc);

/// <summary>
/// Review of automatic outcomes (R34.19 to R34.22): the Pending list, Confirm and Reject, and the designated reviewers.
/// Only a Super_Admin, the founder user of Outreach_Options and a designated reviewer may confirm or reject (R34.22).
/// A reject needs a reason, restores the address by removing exactly the suppression the outcome created, and is audited;
/// it never restores messages the outcome cancelled (R34.21).
/// </summary>
public class OutcomeReviewService
{
    public const int PageSize = 15;
    public const int MaxReasonLength = 500;
    public const int MaxReviewers = 20;
    private const string AuditEntity = "OutcomeReview";

    private readonly OutcomeRepository _outcomeRepository;
    private readonly OutcomeReviewerRepository _reviewerRepository;
    private readonly SuppressionRepository _suppressionRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;
    private readonly OutreachOptions _options;

    public OutcomeReviewService(
        OutcomeRepository outcomeRepository,
        OutcomeReviewerRepository reviewerRepository,
        SuppressionRepository suppressionRepository,
        AuditEntryRepository auditRepository,
        OutreachTransaction transaction,
        OutreachOptions options)
    {
        _outcomeRepository = outcomeRepository;
        _reviewerRepository = reviewerRepository;
        _suppressionRepository = suppressionRepository;
        _auditRepository = auditRepository;
        _transaction = transaction;
        _options = options;
    }

    public Task<int> CountPendingAsync(int businessId) => _outcomeRepository.CountPendingAsync(businessId);

    /// <summary>True for a Super_Admin, the founder user and a designated reviewer (R34.22).</summary>
    public async Task<bool> CanReviewAsync(int businessId, string userId, bool isSuperAdmin)
    {
        try
        {
            if (isSuperAdmin)
                return true;
            if (string.IsNullOrEmpty(userId))
                return false;
            if (!string.IsNullOrEmpty(_options.FounderUserId) && string.Equals(_options.FounderUserId, userId, StringComparison.Ordinal))
                return true;

            return await _reviewerRepository.IsReviewerAsync(businessId, userId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<OutcomeReviewPage> GetPendingPageAsync(int businessId, int page)
    {
        try
        {
            var total = await _outcomeRepository.CountPendingAsync(businessId);
            var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)PageSize));
            var current = Math.Clamp(page, 1, totalPages);
            var rows = total == 0
                ? new List<PendingOutcomeRow>()
                : await _outcomeRepository.GetPendingPageAsync(businessId, (current - 1) * PageSize, PageSize);

            return new OutcomeReviewPage(rows, total, current, totalPages,
                total == 0 ? null : await _outcomeRepository.GetOldestPendingAtUtcAsync(businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public Task<List<ReplyReceivedRow>> GetRepliesAsync(int businessId) =>
        _outcomeRepository.GetRepliesReceivedAsync(businessId, PageSize);

    public async Task<ServiceResult> ConfirmAsync(int businessId, int outcomeId, string userId, bool isSuperAdmin)
    {
        try
        {
            if (!await CanReviewAsync(businessId, userId, isSuperAdmin))
                return ServiceResult.Fail("Only a Super Admin, the founder or a designated reviewer can confirm an outcome.");

            var done = await _transaction.RunAsync(async () =>
            {
                if (!await _outcomeRepository.SetReviewAsync(outcomeId, businessId, OutcomeReviewStatus.Confirmed, userId, null))
                    return false;
                await AuditAsync(businessId, outcomeId, "Confirmed", userId, "Automatic outcome confirmed.");
                return true;
            });

            return done ? ServiceResult.Ok() : ServiceResult.Fail("This outcome is no longer waiting for review.");
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> RejectAsync(int businessId, int outcomeId, string? reason, string userId, bool isSuperAdmin)
    {
        try
        {
            if (!await CanReviewAsync(businessId, userId, isSuperAdmin))
                return ServiceResult.Fail("Only a Super Admin, the founder or a designated reviewer can reject an outcome.");

            var trimmed = reason?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
                return ServiceResult.Fail($"A reason of 1 to {MaxReasonLength} characters is required to reject an outcome.");

            var removed = -1;
            var done = await _transaction.RunAsync(async () =>
            {
                if (!await _outcomeRepository.SetReviewAsync(outcomeId, businessId, OutcomeReviewStatus.Rejected, userId, trimmed))
                    return false;

                // Only the entry this outcome created; entries that existed before it are never touched.
                removed = await _suppressionRepository.DeleteByOutcomeRecordAsync(businessId, outcomeId);
                await AuditAsync(businessId, outcomeId, "Rejected", userId,
                    $"Automatic outcome rejected: {trimmed} {removed} suppression entry(ies) removed; cancelled emails are not restored.");
                return true;
            });

            return done ? ServiceResult.Ok() : ServiceResult.Fail("This outcome is no longer waiting for review.");
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public Task<List<OutcomeReviewer>> GetReviewersAsync(int businessId) => _reviewerRepository.GetForBusinessAsync(businessId);

    /// <summary>Super_Admin and the founder user designate the reviewers (R34.22). The list replaces the previous one.</summary>
    public async Task<ServiceResult> SaveReviewersAsync(int businessId, IReadOnlyCollection<string> userIds, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            var isFounder = !string.IsNullOrEmpty(_options.FounderUserId) && string.Equals(_options.FounderUserId, actorUserId, StringComparison.Ordinal);
            if (!isSuperAdmin && !isFounder)
                return ServiceResult.Fail("Only a Super Admin or the founder can designate reviewers.");

            var cleaned = userIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToList();
            if (cleaned.Count > MaxReviewers || cleaned.Any(id => id.Length > 450))
                return ServiceResult.Fail($"Designate at most {MaxReviewers} reviewers.");

            await _transaction.RunAsync(async () =>
            {
                await _reviewerRepository.ReplaceAsync(businessId, cleaned, actorUserId);
                await AuditAsync(businessId, 0, "ReviewersChanged", actorUserId, $"Outcome reviewers set: {cleaned.Count} user(s).");
            });

            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private Task<int> AuditAsync(int businessId, int outcomeId, string action, string userId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            EntityId = outcomeId,
            ActionType = action,
            ActedByUserId = userId,
            Detail = detail.Length > 1000 ? detail[..1000] : detail
        });
}
