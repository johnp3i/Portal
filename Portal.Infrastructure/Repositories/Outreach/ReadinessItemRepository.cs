using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[ReadinessItem], the recorded go-live items (R24).
/// Sender items (MailAuthentication, OptOutTested, DkimHeaderVerification) have SenderAccountId
/// set; the campaign item (DryRunPassed) has ProspectCampaignId set. "Policy approved" is computed
/// by ReadinessService from CompliancePolicy and never stored.
/// </summary>
public class ReadinessItemRepository : OutreachRepositoryBase<ReadinessItem>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ReadinessScopeTypeId], [SenderAccountId], [ProspectCampaignId], [ReadinessItemKeyTypeId], [IsCompleted],
        [CompletedByUserId], [CompletedAtUtc], [Note], [ClearedByUserId], [ClearedAtUtc], [ClearReason],
        [UpdatedAtUtc], [CreatedAtUtc]";

    public ReadinessItemRepository(DbContext context) : base(context) { }

    public async Task<List<ReadinessItem>> GetForSenderAsync(int businessId, int senderAccountId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[ReadinessItem]
                WHERE [outreach].[ReadinessItem].[BusinessId] = @BusinessId
                  AND [outreach].[ReadinessItem].[ReadinessScopeTypeId] = @Sender
                  AND [outreach].[ReadinessItem].[SenderAccountId] = @SenderAccountId";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Sender", (byte)ReadinessScope.Sender),
                new SqlParameter("@SenderAccountId", senderAccountId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<ReadinessItem>> GetForCampaignAsync(int businessId, int campaignId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[ReadinessItem]
                WHERE [outreach].[ReadinessItem].[BusinessId] = @BusinessId
                  AND [outreach].[ReadinessItem].[ReadinessScopeTypeId] = @Campaign
                  AND [outreach].[ReadinessItem].[ProspectCampaignId] = @CampaignId";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Campaign", (byte)ReadinessScope.Campaign),
                new SqlParameter("@CampaignId", campaignId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Marks a sender item completed, creating the row when needed.</summary>
    public Task CompleteSenderItemAsync(int businessId, int senderAccountId, ReadinessItemKey itemKey, string completedByUserId, string? note)
        => CompleteAsync(businessId, ReadinessScope.Sender, senderAccountId, null, itemKey, completedByUserId, note);

    /// <summary>Marks the campaign item (DryRunPassed) completed, creating the row when needed.</summary>
    public Task CompleteCampaignItemAsync(int businessId, int campaignId, ReadinessItemKey itemKey, string completedByUserId, string? note)
        => CompleteAsync(businessId, ReadinessScope.Campaign, null, campaignId, itemKey, completedByUserId, note);

    /// <summary>
    /// Clears a completed sender item. A null <paramref name="clearedByUserId"/> means it was
    /// cleared automatically by a settings change. Returns false when it was not completed.
    /// </summary>
    public Task<bool> ClearSenderItemAsync(int businessId, int senderAccountId, ReadinessItemKey itemKey, string? clearedByUserId, string reason)
        => ClearAsync(businessId, ReadinessScope.Sender, senderAccountId, null, itemKey, clearedByUserId, reason);

    public Task<bool> ClearCampaignItemAsync(int businessId, int campaignId, ReadinessItemKey itemKey, string? clearedByUserId, string reason)
        => ClearAsync(businessId, ReadinessScope.Campaign, null, campaignId, itemKey, clearedByUserId, reason);

    private async Task CompleteAsync(int businessId, ReadinessScope scope, int? senderAccountId, int? campaignId,
        ReadinessItemKey itemKey, string completedByUserId, string? note)
    {
        try
        {
            const string query = @"
                MERGE [outreach].[ReadinessItem] WITH (HOLDLOCK) AS target
                USING (SELECT @ScopeType AS [ReadinessScopeTypeId], @SenderAccountId AS [SenderAccountId],
                              @CampaignId AS [ProspectCampaignId], @ItemKey AS [ReadinessItemKeyTypeId]) AS source
                ON target.[ReadinessScopeTypeId] = source.[ReadinessScopeTypeId]
                   AND ISNULL(target.[SenderAccountId], 0) = ISNULL(source.[SenderAccountId], 0)
                   AND ISNULL(target.[ProspectCampaignId], 0) = ISNULL(source.[ProspectCampaignId], 0)
                   AND target.[ReadinessItemKeyTypeId] = source.[ReadinessItemKeyTypeId]
                   AND target.[BusinessId] = @BusinessId
                WHEN MATCHED THEN
                    UPDATE SET [IsCompleted] = 1, [CompletedByUserId] = @UserId, [CompletedAtUtc] = GETUTCDATE(),
                               [Note] = @Note, [ClearedByUserId] = NULL, [ClearedAtUtc] = NULL, [ClearReason] = NULL,
                               [UpdatedAtUtc] = GETUTCDATE()
                WHEN NOT MATCHED THEN
                    INSERT ([BusinessId], [ReadinessScopeTypeId], [SenderAccountId], [ProspectCampaignId], [ReadinessItemKeyTypeId], [IsCompleted],
                            [CompletedByUserId], [CompletedAtUtc], [Note])
                    VALUES (@BusinessId, @ScopeType, @SenderAccountId, @CampaignId, @ItemKey, 1,
                            @UserId, GETUTCDATE(), @Note);";

            await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ScopeType", (byte)scope),
                new SqlParameter("@SenderAccountId", Db(senderAccountId)),
                new SqlParameter("@CampaignId", Db(campaignId)),
                new SqlParameter("@ItemKey", (byte)itemKey),
                new SqlParameter("@UserId", completedByUserId),
                new SqlParameter("@Note", Db(note)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private async Task<bool> ClearAsync(int businessId, ReadinessScope scope, int? senderAccountId, int? campaignId,
        ReadinessItemKey itemKey, string? clearedByUserId, string reason)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ReadinessItem]
                SET [IsCompleted] = 0, [CompletedByUserId] = NULL, [CompletedAtUtc] = NULL,
                    [ClearedByUserId] = @UserId, [ClearedAtUtc] = GETUTCDATE(), [ClearReason] = @Reason,
                    [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId
                  AND [ReadinessScopeTypeId] = @ScopeType
                  AND ISNULL([SenderAccountId], 0) = ISNULL(@SenderAccountId, 0)
                  AND ISNULL([ProspectCampaignId], 0) = ISNULL(@CampaignId, 0)
                  AND [ReadinessItemKeyTypeId] = @ItemKey
                  AND [IsCompleted] = 1";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ScopeType", (byte)scope),
                new SqlParameter("@SenderAccountId", Db(senderAccountId)),
                new SqlParameter("@CampaignId", Db(campaignId)),
                new SqlParameter("@ItemKey", (byte)itemKey),
                new SqlParameter("@UserId", Db(clearedByUserId)),
                new SqlParameter("@Reason", reason.Length > 500 ? reason[..500] : reason));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
