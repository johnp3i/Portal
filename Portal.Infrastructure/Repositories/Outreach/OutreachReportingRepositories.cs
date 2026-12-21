using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[ProspectAttribution] (R27.2 to R27.4): one row per prospect.
/// Validation (whole numbers from 0, note length) belongs to the report service.
/// </summary>
public class ProspectAttributionRepository : OutreachRepositoryBase<ProspectAttribution>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ProspectId], [TrialRegistrations], [ActivatedTrials], [PaidSubscriptions],
        [Note], [RecordedByUserId], [RecordedAtUtc], [UpdatedAtUtc], [CreatedAtUtc]";

    public ProspectAttributionRepository(DbContext context) : base(context) { }

    public async Task<ProspectAttribution?> GetAsync(int businessId, int prospectId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[ProspectAttribution]
                WHERE [outreach].[ProspectAttribution].[BusinessId] = @BusinessId
                  AND [outreach].[ProspectAttribution].[ProspectId] = @ProspectId";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Inserts or replaces the attribution of a prospect, recording the user and the time.</summary>
    public async Task UpsertAsync(ProspectAttribution entity)
    {
        try
        {
            const string query = @"
                MERGE [outreach].[ProspectAttribution] WITH (HOLDLOCK) AS target
                USING (SELECT @ProspectId AS [ProspectId]) AS source
                ON target.[ProspectId] = source.[ProspectId] AND target.[BusinessId] = @BusinessId
                WHEN MATCHED THEN
                    UPDATE SET [TrialRegistrations] = @Trials, [ActivatedTrials] = @Activated, [PaidSubscriptions] = @Paid,
                               [Note] = @Note, [RecordedByUserId] = @UserId, [RecordedAtUtc] = @RecordedAt, [UpdatedAtUtc] = GETUTCDATE()
                WHEN NOT MATCHED THEN
                    INSERT ([BusinessId], [ProspectId], [TrialRegistrations], [ActivatedTrials], [PaidSubscriptions], [Note],
                            [RecordedByUserId], [RecordedAtUtc])
                    VALUES (@BusinessId, @ProspectId, @Trials, @Activated, @Paid, @Note, @UserId, @RecordedAt);";

            await ExecuteAsync(query,
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@ProspectId", entity.ProspectId),
                new SqlParameter("@Trials", Db(entity.TrialRegistrations)),
                new SqlParameter("@Activated", Db(entity.ActivatedTrials)),
                new SqlParameter("@Paid", Db(entity.PaidSubscriptions)),
                new SqlParameter("@Note", Db(entity.Note)),
                new SqlParameter("@UserId", entity.RecordedByUserId),
                DateTimeParam("@RecordedAt", entity.RecordedAtUtc));
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}

/// <summary>Raw-SQL repository for [outreach].[CampaignNote] (R27.10), newest first, 15 per page.</summary>
public class CampaignNoteRepository : OutreachRepositoryBase<CampaignNote>
{
    public const int DefaultPageSize = 15;

    public const string SelectColumns = @"
        [Id], [BusinessId], [ProspectCampaignId], [CampaignNoteCategoryTypeId], [NoteText], [CreatedByUserId], [CreatedAtUtc]";

    public CampaignNoteRepository(DbContext context) : base(context) { }

    public async Task<int> InsertAsync(CampaignNote entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[CampaignNote]
                    ([BusinessId], [ProspectCampaignId], [CampaignNoteCategoryTypeId], [NoteText], [CreatedByUserId])
                VALUES (@BusinessId, @CampaignId, @Category, @NoteText, @UserId);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@CampaignId", entity.ProspectCampaignId),
                new SqlParameter("@Category", (byte)entity.Category),
                new SqlParameter("@NoteText", entity.NoteText),
                new SqlParameter("@UserId", entity.CreatedByUserId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<(List<CampaignNote> Rows, int TotalCount)> GetPageAsync(int businessId, int campaignId, int page, int pageSize = DefaultPageSize)
    {
        try
        {
            const string where = @"
                WHERE [outreach].[CampaignNote].[BusinessId] = @BusinessId
                  AND [outreach].[CampaignNote].[ProspectCampaignId] = @CampaignId";

            var total = await ScalarAsync<int>("SELECT COUNT(*) FROM [outreach].[CampaignNote] " + where,
                new SqlParameter("@BusinessId", businessId), new SqlParameter("@CampaignId", campaignId));
            if (total == 0)
                return (new List<CampaignNote>(), 0);

            page = Math.Clamp(page, 1, (int)Math.Ceiling((double)total / pageSize));
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[CampaignNote]
                {where}
                ORDER BY [outreach].[CampaignNote].[CreatedAtUtc] DESC, [outreach].[CampaignNote].[Id] DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

            var rows = await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId),
                new SqlParameter("@Offset", (page - 1) * pageSize),
                new SqlParameter("@PageSize", pageSize));
            return (rows, total);
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}

/// <summary>
/// Raw-SQL repository for [outreach].[EvaluationGroup] and [outreach].[EvaluationGroupCampaign]
/// (R27.13 to R27.19). Validation, the fixed market and audit entries belong to the service.
/// </summary>
public class EvaluationGroupRepository : OutreachRepositoryBase<EvaluationGroup>
{
    public const int DefaultPageSize = 15;

    public const string SelectColumns = @"
        [Id], [BusinessId], [Name], [MarketCode], [RegionLabel], [CreatedByUserId], [UpdatedByUserId], [UpdatedAtUtc], [CreatedAtUtc]";

    public EvaluationGroupRepository(DbContext context) : base(context) { }

    public async Task<EvaluationGroup?> GetByIdAsync(int id, int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[EvaluationGroup]
                WHERE [outreach].[EvaluationGroup].[Id] = @Id
                  AND [outreach].[EvaluationGroup].[BusinessId] = @BusinessId";

            return await QuerySingleAsync(query, new SqlParameter("@Id", id), new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<(List<EvaluationGroup> Rows, int TotalCount)> GetPageAsync(int businessId, int page, int pageSize = DefaultPageSize)
    {
        try
        {
            var total = await ScalarAsync<int>(
                "SELECT COUNT(*) FROM [outreach].[EvaluationGroup] WHERE [outreach].[EvaluationGroup].[BusinessId] = @BusinessId",
                new SqlParameter("@BusinessId", businessId));
            if (total == 0)
                return (new List<EvaluationGroup>(), 0);

            page = Math.Clamp(page, 1, (int)Math.Ceiling((double)total / pageSize));
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[EvaluationGroup]
                WHERE [outreach].[EvaluationGroup].[BusinessId] = @BusinessId
                ORDER BY [outreach].[EvaluationGroup].[Name]
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

            var rows = await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Offset", (page - 1) * pageSize),
                new SqlParameter("@PageSize", pageSize));
            return (rows, total);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>True when another group of the business already uses the name (R27.14).</summary>
    public async Task<bool> IsNameUsedAsync(int businessId, string name, int? exceptGroupId)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*)
                FROM [outreach].[EvaluationGroup]
                WHERE [outreach].[EvaluationGroup].[BusinessId] = @BusinessId
                  AND [outreach].[EvaluationGroup].[Name] = @Name
                  AND (@ExceptId IS NULL OR [outreach].[EvaluationGroup].[Id] <> @ExceptId)";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Name", name),
                new SqlParameter("@ExceptId", Db(exceptGroupId))) > 0;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<int> InsertAsync(EvaluationGroup entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[EvaluationGroup] ([BusinessId], [Name], [MarketCode], [RegionLabel], [CreatedByUserId])
                VALUES (@BusinessId, @Name, @MarketCode, @RegionLabel, @UserId);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@Name", entity.Name),
                new SqlParameter("@MarketCode", entity.MarketCode),
                new SqlParameter("@RegionLabel", Db(entity.RegionLabel)),
                new SqlParameter("@UserId", entity.CreatedByUserId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Name and region only; the market is fixed once the group has campaigns (the service enforces it).</summary>
    public async Task<bool> UpdateAsync(EvaluationGroup entity)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[EvaluationGroup]
                SET [Name] = @Name, [MarketCode] = @MarketCode, [RegionLabel] = @RegionLabel,
                    [UpdatedByUserId] = @UserId, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            return await ExecuteAsync(query,
                new SqlParameter("@Id", entity.Id),
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@Name", entity.Name),
                new SqlParameter("@MarketCode", entity.MarketCode),
                new SqlParameter("@RegionLabel", Db(entity.RegionLabel)),
                new SqlParameter("@UserId", Db(entity.UpdatedByUserId))) == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ membership

    /// <summary>True when the campaign is a member (included or excluded) of any group of the business.</summary>
    public async Task<bool> IsCampaignInAnyGroupAsync(int businessId, int campaignId)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*)
                FROM [outreach].[EvaluationGroupCampaign]
                INNER JOIN [outreach].[EvaluationGroup]
                        ON [outreach].[EvaluationGroup].[Id] = [outreach].[EvaluationGroupCampaign].[EvaluationGroupId]
                WHERE [outreach].[EvaluationGroup].[BusinessId] = @BusinessId
                  AND [outreach].[EvaluationGroupCampaign].[ProspectCampaignId] = @CampaignId";

            return await ScalarAsync<int>(query, new SqlParameter("@BusinessId", businessId), new SqlParameter("@CampaignId", campaignId)) > 0;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The campaigns of a group (included and excluded). The group's business is checked by the join.</summary>
    public async Task<List<EvaluationGroupCampaign>> GetMembersAsync(int businessId, int groupId)
    {
        try
        {
            const string query = @"
                SELECT [outreach].[EvaluationGroupCampaign].[Id], [outreach].[EvaluationGroupCampaign].[EvaluationGroupId],
                       [outreach].[EvaluationGroupCampaign].[ProspectCampaignId], [outreach].[EvaluationGroupCampaign].[IsIncluded],
                       [outreach].[EvaluationGroupCampaign].[ExclusionNote], [outreach].[EvaluationGroupCampaign].[UpdatedByUserId],
                       [outreach].[EvaluationGroupCampaign].[UpdatedAtUtc], [outreach].[EvaluationGroupCampaign].[CreatedAtUtc]
                FROM [outreach].[EvaluationGroupCampaign]
                INNER JOIN [outreach].[EvaluationGroup] ON [outreach].[EvaluationGroup].[Id] = [outreach].[EvaluationGroupCampaign].[EvaluationGroupId]
                WHERE [outreach].[EvaluationGroup].[BusinessId] = @BusinessId
                  AND [outreach].[EvaluationGroupCampaign].[EvaluationGroupId] = @GroupId";

            return await ReadAsync(query, reader => new EvaluationGroupCampaign
            {
                Id = reader.GetInt32(0),
                EvaluationGroupId = reader.GetInt32(1),
                ProspectCampaignId = reader.GetInt32(2),
                IsIncluded = reader.GetBoolean(3),
                ExclusionNote = reader.IsDBNull(4) ? null : reader.GetString(4),
                UpdatedByUserId = reader.GetString(5),
                UpdatedAtUtc = reader.GetDateTime(6),
                CreatedAtUtc = reader.GetDateTime(7)
            }, new SqlParameter("@BusinessId", businessId), new SqlParameter("@GroupId", groupId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Adds or changes one campaign's membership; the exclusion note is cleared when included.</summary>
    public async Task UpsertMemberAsync(int groupId, int campaignId, bool isIncluded, string? exclusionNote, string userId)
    {
        try
        {
            const string query = @"
                MERGE [outreach].[EvaluationGroupCampaign] WITH (HOLDLOCK) AS target
                USING (SELECT @GroupId AS [EvaluationGroupId], @CampaignId AS [ProspectCampaignId]) AS source
                ON target.[EvaluationGroupId] = source.[EvaluationGroupId] AND target.[ProspectCampaignId] = source.[ProspectCampaignId]
                WHEN MATCHED THEN
                    UPDATE SET [IsIncluded] = @IsIncluded, [ExclusionNote] = @Note, [UpdatedByUserId] = @UserId, [UpdatedAtUtc] = GETUTCDATE()
                WHEN NOT MATCHED THEN
                    INSERT ([EvaluationGroupId], [ProspectCampaignId], [IsIncluded], [ExclusionNote], [UpdatedByUserId], [UpdatedAtUtc])
                    VALUES (@GroupId, @CampaignId, @IsIncluded, @Note, @UserId, GETUTCDATE());";

            await ExecuteAsync(query,
                new SqlParameter("@GroupId", groupId),
                new SqlParameter("@CampaignId", campaignId),
                new SqlParameter("@IsIncluded", isIncluded),
                new SqlParameter("@Note", Db(isIncluded ? null : exclusionNote)),
                new SqlParameter("@UserId", userId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Removes a campaign from a group ("not chosen").</summary>
    public async Task<bool> RemoveMemberAsync(int groupId, int campaignId)
    {
        try
        {
            const string query = @"
                DELETE FROM [outreach].[EvaluationGroupCampaign]
                WHERE [EvaluationGroupId] = @GroupId AND [ProspectCampaignId] = @CampaignId";

            return await ExecuteAsync(query, new SqlParameter("@GroupId", groupId), new SqlParameter("@CampaignId", campaignId)) == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
