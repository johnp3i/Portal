using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>Raw-SQL repository for [outreach].[OutcomeReviewer] (R34.22): Operators who may confirm or reject automatic outcomes.</summary>
public class OutcomeReviewerRepository : OutreachRepositoryBase<OutcomeReviewer>
{
    public const string SelectColumns = "[Id], [BusinessId], [UserId], [AddedByUserId], [CreatedAtUtc]";

    public OutcomeReviewerRepository(DbContext context) : base(context) { }

    public async Task<List<OutcomeReviewer>> GetForBusinessAsync(int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutcomeReviewer]
                WHERE [outreach].[OutcomeReviewer].[BusinessId] = @BusinessId
                ORDER BY [outreach].[OutcomeReviewer].[Id]";

            return await QueryListAsync(query, new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<bool> IsReviewerAsync(int businessId, string userId)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*) FROM [outreach].[OutcomeReviewer]
                WHERE [outreach].[OutcomeReviewer].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeReviewer].[UserId] = @UserId";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@UserId", userId)) > 0;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Makes the reviewers of the business exactly <paramref name="userIds"/>, in one statement batch.</summary>
    public async Task ReplaceAsync(int businessId, IReadOnlyCollection<string> userIds, string addedByUserId)
    {
        try
        {
            await InTransactionAsync(async () =>
            {
                await ExecuteAsync(@"
                    DELETE FROM [outreach].[OutcomeReviewer]
                    WHERE [outreach].[OutcomeReviewer].[BusinessId] = @BusinessId",
                    new SqlParameter("@BusinessId", businessId));

                foreach (var userId in userIds)
                {
                    await ExecuteAsync(@"
                        INSERT INTO [outreach].[OutcomeReviewer] ([BusinessId], [UserId], [AddedByUserId])
                        VALUES (@BusinessId, @UserId, @AddedByUserId)",
                        new SqlParameter("@BusinessId", businessId),
                        new SqlParameter("@UserId", userId),
                        new SqlParameter("@AddedByUserId", addedByUserId));
                }

                return true;
            });
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
