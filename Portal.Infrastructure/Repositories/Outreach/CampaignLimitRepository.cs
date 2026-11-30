using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[CampaignLimit] (Campaign_Limits, R14, R28), following the
/// Get, GetAll and Upsert pattern of BusinessAssistantSettingRepository. A missing row means
/// "use the Outreach_Options defaults"; the caller applies the fallback.
/// </summary>
public class CampaignLimitRepository : OutreachRepositoryBase<CampaignLimit>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ProspectCampaignId], [EmailDailyLimit], [FollowUpDelayBusinessDays],
        [UpdatedByUserId], [UpdatedAtUtc], [CreatedAtUtc]";

    public CampaignLimitRepository(DbContext context) : base(context) { }

    public async Task<CampaignLimit?> GetAsync(int businessId, int campaignId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[CampaignLimit]
                WHERE [outreach].[CampaignLimit].[BusinessId] = @BusinessId
                  AND [outreach].[CampaignLimit].[ProspectCampaignId] = @CampaignId";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<CampaignLimit>> GetAllForBusinessAsync(int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[CampaignLimit]
                WHERE [outreach].[CampaignLimit].[BusinessId] = @BusinessId";

            return await QueryListAsync(query, new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task UpsertAsync(CampaignLimit entity)
    {
        try
        {
            const string query = @"
                MERGE [outreach].[CampaignLimit] WITH (HOLDLOCK) AS target
                USING (SELECT @CampaignId AS [ProspectCampaignId]) AS source
                ON target.[ProspectCampaignId] = source.[ProspectCampaignId] AND target.[BusinessId] = @BusinessId
                WHEN MATCHED THEN
                    UPDATE SET [EmailDailyLimit] = @EmailDailyLimit,
                               [FollowUpDelayBusinessDays] = @FollowUpDelayBusinessDays,
                               [UpdatedByUserId] = @UpdatedByUserId,
                               [UpdatedAtUtc] = GETUTCDATE()
                WHEN NOT MATCHED THEN
                    INSERT ([BusinessId], [ProspectCampaignId], [EmailDailyLimit], [FollowUpDelayBusinessDays], [UpdatedByUserId], [UpdatedAtUtc])
                    VALUES (@BusinessId, @CampaignId, @EmailDailyLimit, @FollowUpDelayBusinessDays, @UpdatedByUserId, GETUTCDATE());";

            await ExecuteAsync(query,
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@CampaignId", entity.ProspectCampaignId),
                new SqlParameter("@EmailDailyLimit", entity.EmailDailyLimit),
                new SqlParameter("@FollowUpDelayBusinessDays", entity.FollowUpDelayBusinessDays),
                new SqlParameter("@UpdatedByUserId", Db(entity.UpdatedByUserId)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
