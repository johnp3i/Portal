using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[OutcomeRecord] (R22; review columns used in phase D, R34).
/// </summary>
public class OutcomeRepository : OutreachRepositoryBase<OutcomeRecord>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ProspectId], [ProspectCampaignId], [OutreachMessageId], [OutcomeTypeId], [DeliveryFailureRuleId],
        [Note], [RecordedByUserId], [RecordedAtUtc], [IsAutoRecorded], [OutcomeReviewStatusTypeId], [ReviewedByUserId], [ReviewedAtUtc],
        [ReviewReason], [InboundMessageId], [LastReminderAtUtc], [CreatedAtUtc]";

    public OutcomeRepository(DbContext context) : base(context) { }

    public async Task<int> InsertAsync(OutcomeRecord entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[OutcomeRecord]
                    ([BusinessId], [ProspectId], [ProspectCampaignId], [OutreachMessageId], [OutcomeTypeId], [DeliveryFailureRuleId],
                     [Note], [RecordedByUserId], [RecordedAtUtc], [IsAutoRecorded], [OutcomeReviewStatusTypeId], [InboundMessageId])
                VALUES
                    (@BusinessId, @ProspectId, @CampaignId, @MessageId, @OutcomeType, @RuleId,
                     @Note, @RecordedByUserId, GETUTCDATE(), @IsAutoRecorded, @ReviewStatus, @InboundMessageId);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@ProspectId", entity.ProspectId),
                new SqlParameter("@CampaignId", entity.ProspectCampaignId),
                new SqlParameter("@MessageId", Db(entity.OutreachMessageId)),
                new SqlParameter("@OutcomeType", (byte)entity.OutcomeType),
                new SqlParameter("@RuleId", Db(entity.DeliveryFailureRuleId)),
                new SqlParameter("@Note", Db(entity.Note)),
                new SqlParameter("@RecordedByUserId", Db(entity.RecordedByUserId)),
                new SqlParameter("@IsAutoRecorded", entity.IsAutoRecorded),
                new SqlParameter("@ReviewStatus", (byte)entity.ReviewStatus),
                new SqlParameter("@InboundMessageId", Db(entity.InboundMessageId)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<OutcomeRecord?> GetByIdAsync(int id, int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutcomeRecord]
                WHERE [outreach].[OutcomeRecord].[Id] = @Id
                  AND [outreach].[OutcomeRecord].[BusinessId] = @BusinessId";

            return await QuerySingleAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<OutcomeRecord>> GetForProspectAsync(int businessId, int prospectId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutcomeRecord]
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[ProspectId] = @ProspectId
                ORDER BY [outreach].[OutcomeRecord].[RecordedAtUtc] DESC, [outreach].[OutcomeRecord].[Id] DESC";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<OutcomeRecord>> GetForCampaignAsync(int businessId, int campaignId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutcomeRecord]
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[ProspectCampaignId] = @CampaignId
                ORDER BY [outreach].[OutcomeRecord].[RecordedAtUtc] DESC, [outreach].[OutcomeRecord].[Id] DESC";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Confirms or rejects a Pending automatic outcome (phase D, R34). Returns false when it was not Pending.</summary>
    public async Task<bool> SetReviewAsync(int id, int businessId, OutcomeReviewStatus reviewStatus, string reviewedByUserId, string? reviewReason)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutcomeRecord]
                SET [OutcomeReviewStatusTypeId] = @ReviewStatus, [ReviewedByUserId] = @UserId, [ReviewedAtUtc] = GETUTCDATE(),
                    [ReviewReason] = @Reason
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [OutcomeReviewStatusTypeId] = @Pending";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ReviewStatus", (byte)reviewStatus),
                new SqlParameter("@UserId", reviewedByUserId),
                new SqlParameter("@Reason", Db(reviewReason)),
                new SqlParameter("@Pending", (byte)OutcomeReviewStatus.Pending));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
