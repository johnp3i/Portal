using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Portal.Infrastructure.Entities.Sales;

namespace Portal.Infrastructure.Repositories.Sales;

/// <summary>
/// Repository for [sales].[ProspectCampaign] — prospecting campaigns.
/// </summary>
public class ProspectCampaignRepository : GenericStoredProcedureRepository<ProspectCampaign>
{
    // Full entity column list — FromSqlRaw materializes every mapped property, so all SELECTs
    // that map to ProspectCampaign must project this exact set.
    public const string SelectColumns =
        "[Id], [BusinessId], [Name], [SalesProductId], [Description], [Market], " +
        "[StartDate], [EndDate], [WeeklyCallTarget], [OwnerUserId], [Status], [Notes], [CreatedAtUtc], " +
        // Cold email outreach columns (migration 236). Insert and the generic update leave them to
        // their defaults / current values; the outreach services write them through their own methods.
        "[OutreachChannelTypeId], [SenderAccountId], [OutreachProfileId], [MarketCode], [RegionLabel], " +
        "[MaxFollowUps], [IsDryRun], [IsOutreachPaused], [IsAutoApprove], [ActivatedByUserId], [ActivatedAtUtc]";

    public ProspectCampaignRepository(DbContext context) : base(context) { }

    public async Task<int> InsertAsync(ProspectCampaign entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [sales].[ProspectCampaign]
                    ([BusinessId], [Name], [SalesProductId], [Description], [Market], [MarketCode],
                     [StartDate], [EndDate], [WeeklyCallTarget], [OwnerUserId], [Status], [Notes], [CreatedAtUtc])
                VALUES
                    (@BusinessId, @Name, @SalesProductId, @Description, @Market, @MarketCode,
                     @StartDate, @EndDate, @WeeklyCallTarget, @OwnerUserId, @Status, @Notes, @CreatedAtUtc);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            var connection = _context.Database.GetDbConnection();
            try
            {
                if (connection.State != ConnectionState.Open)
                    await connection.OpenAsync();

                using var command = connection.CreateCommand();
                command.CommandText = query;
                var transaction = _context.Database.CurrentTransaction;
                if (transaction != null)
                    command.Transaction = transaction.GetDbTransaction();

                command.Parameters.Add(new SqlParameter("@BusinessId", entity.BusinessId));
                command.Parameters.Add(new SqlParameter("@Name", entity.Name));
                command.Parameters.Add(new SqlParameter("@SalesProductId", entity.SalesProductId ?? (object)DBNull.Value));
                command.Parameters.Add(new SqlParameter("@Description", entity.Description ?? (object)DBNull.Value));
                command.Parameters.Add(new SqlParameter("@Market", entity.Market ?? (object)DBNull.Value));
                command.Parameters.Add(new SqlParameter("@MarketCode", entity.MarketCode ?? (object)DBNull.Value));
                command.Parameters.Add(new SqlParameter("@StartDate", entity.StartDate.HasValue ? entity.StartDate.Value.ToDateTime(TimeOnly.MinValue) : (object)DBNull.Value));
                command.Parameters.Add(new SqlParameter("@EndDate", entity.EndDate.HasValue ? entity.EndDate.Value.ToDateTime(TimeOnly.MinValue) : (object)DBNull.Value));
                command.Parameters.Add(new SqlParameter("@WeeklyCallTarget", entity.WeeklyCallTarget));
                command.Parameters.Add(new SqlParameter("@OwnerUserId", entity.OwnerUserId ?? (object)DBNull.Value));
                command.Parameters.Add(new SqlParameter("@Status", entity.Status));
                command.Parameters.Add(new SqlParameter("@Notes", entity.Notes ?? (object)DBNull.Value));
                command.Parameters.Add(new SqlParameter("@CreatedAtUtc", DateTime.UtcNow));

                var result = await command.ExecuteScalarAsync();
                return (int)result!;
            }
            finally
            {
                if (connection.State == ConnectionState.Open && _context.Database.CurrentTransaction == null)
                    await connection.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task UpdateAsync(ProspectCampaign entity)
    {
        try
        {
            const string query = @"
                UPDATE [sales].[ProspectCampaign]
                SET [ActivatedByUserId] = CASE WHEN ISNULL([MarketCode], '') <> ISNULL(@MarketCode, '') THEN NULL ELSE [ActivatedByUserId] END,
                    [ActivatedAtUtc] = CASE WHEN ISNULL([MarketCode], '') <> ISNULL(@MarketCode, '') THEN NULL ELSE [ActivatedAtUtc] END,
                    [Name] = @Name,
                    [SalesProductId] = @SalesProductId,
                    [Description] = @Description,
                    [Market] = @Market,
                    [MarketCode] = @MarketCode,
                    [StartDate] = @StartDate,
                    [EndDate] = @EndDate,
                    [WeeklyCallTarget] = @WeeklyCallTarget,
                    [OwnerUserId] = @OwnerUserId,
                    [Status] = @Status,
                    [Notes] = @Notes
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            await _context.Database.ExecuteSqlRawAsync(query,
                new SqlParameter("@Id", entity.Id),
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@Name", entity.Name),
                new SqlParameter("@SalesProductId", entity.SalesProductId ?? (object)DBNull.Value),
                new SqlParameter("@Description", entity.Description ?? (object)DBNull.Value),
                new SqlParameter("@Market", entity.Market ?? (object)DBNull.Value),
                new SqlParameter("@MarketCode", entity.MarketCode ?? (object)DBNull.Value),
                new SqlParameter("@StartDate", entity.StartDate.HasValue ? entity.StartDate.Value.ToDateTime(TimeOnly.MinValue) : (object)DBNull.Value),
                new SqlParameter("@EndDate", entity.EndDate.HasValue ? entity.EndDate.Value.ToDateTime(TimeOnly.MinValue) : (object)DBNull.Value),
                new SqlParameter("@WeeklyCallTarget", entity.WeeklyCallTarget),
                new SqlParameter("@OwnerUserId", entity.OwnerUserId ?? (object)DBNull.Value),
                new SqlParameter("@Status", entity.Status),
                new SqlParameter("@Notes", entity.Notes ?? (object)DBNull.Value)
            );
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ProspectCampaign?> GetByIdAsync(int id, int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [sales].[ProspectCampaign]
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            return await ExecuteSingleRecordStoredProcedure(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Tenant-less read for the outreach dispatcher, which runs without a tenant: bypasses the
    /// global query filter and filters on the explicit businessId instead. Not tracked.
    /// </summary>
    public async Task<ProspectCampaign?> GetByIdUnfilteredAsync(int id, int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [sales].[ProspectCampaign]
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            var results = await _context.Set<ProspectCampaign>()
                .FromSqlRaw(query, new SqlParameter("@Id", id), new SqlParameter("@BusinessId", businessId))
                .IgnoreQueryFilters()
                .AsNoTracking()
                .ToListAsync();
            return results.FirstOrDefault();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Every campaign of a business, bypassing the global query filter and filtering on the explicit
    /// businessId instead (outreach reads, like <see cref="GetByIdUnfilteredAsync"/>). Not tracked;
    /// the caller orders the result.
    /// </summary>
    public async Task<List<ProspectCampaign>> GetAllByBusinessUnfilteredAsync(int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [sales].[ProspectCampaign]
                WHERE [BusinessId] = @BusinessId";

            return await _context.Set<ProspectCampaign>()
                .FromSqlRaw(query, new SqlParameter("@BusinessId", businessId))
                .IgnoreQueryFilters()
                .AsNoTracking()
                .ToListAsync();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ cold email outreach writes
    // The generic InsertAsync/UpdateAsync never touch the outreach columns; these methods are the
    // only writers, each scoped by the explicit businessId.

    /// <summary>
    /// Saves the email settings of a campaign. Activation is cleared whenever the channel, sender,
    /// profile or market changes, so the campaign must be activated again under the new settings.
    /// </summary>
    public async Task<bool> UpdateOutreachSettingsAsync(int id, int businessId, byte outreachChannel, int? senderAccountId,
        int? outreachProfileId, string? marketCode, string? regionLabel)
    {
        try
        {
            const string query = @"
                UPDATE [sales].[ProspectCampaign]
                SET [ActivatedByUserId] = CASE WHEN [OutreachChannelTypeId] <> @Channel
                                                 OR ISNULL([SenderAccountId], 0) <> ISNULL(@SenderAccountId, 0)
                                                 OR ISNULL([OutreachProfileId], 0) <> ISNULL(@OutreachProfileId, 0)
                                                 OR ISNULL([MarketCode], '') <> ISNULL(@MarketCode, '')
                                               THEN NULL ELSE [ActivatedByUserId] END,
                    [ActivatedAtUtc] = CASE WHEN [OutreachChannelTypeId] <> @Channel
                                              OR ISNULL([SenderAccountId], 0) <> ISNULL(@SenderAccountId, 0)
                                              OR ISNULL([OutreachProfileId], 0) <> ISNULL(@OutreachProfileId, 0)
                                              OR ISNULL([MarketCode], '') <> ISNULL(@MarketCode, '')
                                            THEN NULL ELSE [ActivatedAtUtc] END,
                    [OutreachChannelTypeId] = @Channel,
                    [SenderAccountId] = @SenderAccountId,
                    [OutreachProfileId] = @OutreachProfileId,
                    [MarketCode] = @MarketCode,
                    [RegionLabel] = @RegionLabel
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            var rows = await _context.Database.ExecuteSqlRawAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Channel", outreachChannel),
                new SqlParameter("@SenderAccountId", (object?)senderAccountId ?? DBNull.Value),
                new SqlParameter("@OutreachProfileId", (object?)outreachProfileId ?? DBNull.Value),
                new SqlParameter("@MarketCode", (object?)marketCode ?? DBNull.Value),
                new SqlParameter("@RegionLabel", (object?)regionLabel ?? DBNull.Value));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Records email activation (R5.16) or clears it (null user).</summary>
    public async Task<bool> SetActivationAsync(int id, int businessId, string? activatedByUserId)
    {
        try
        {
            const string query = @"
                UPDATE [sales].[ProspectCampaign]
                SET [ActivatedByUserId] = @UserId,
                    [ActivatedAtUtc] = CASE WHEN @UserId IS NULL THEN NULL ELSE GETUTCDATE() END
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            var rows = await _context.Database.ExecuteSqlRawAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@UserId", (object?)activatedByUserId ?? DBNull.Value));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sets the weekly target (planning only; it never raises a daily limit, R14.13).</summary>
    public async Task<bool> SetWeeklyTargetAsync(int id, int businessId, int weeklyTarget)
    {
        try
        {
            const string query = @"
                UPDATE [sales].[ProspectCampaign] SET [WeeklyCallTarget] = @WeeklyTarget
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            var rows = await _context.Database.ExecuteSqlRawAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@WeeklyTarget", weeklyTarget));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sets the dry-run flag; returns false when it already had that value.</summary>
    public async Task<bool> SetDryRunAsync(int id, int businessId, bool isDryRun)
    {
        try
        {
            const string query = @"
                UPDATE [sales].[ProspectCampaign]
                SET [IsDryRun] = @IsDryRun
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [IsDryRun] <> @IsDryRun";

            var rows = await _context.Database.ExecuteSqlRawAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@IsDryRun", isDryRun));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sets Auto_Approve; returns false when it already had that value (R5.20, R5.22).</summary>
    public async Task<bool> SetAutoApproveAsync(int id, int businessId, bool isAutoApprove)
    {
        try
        {
            const string query = @"
                UPDATE [sales].[ProspectCampaign]
                SET [IsAutoApprove] = @IsAutoApprove
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [IsAutoApprove] <> @IsAutoApprove";

            var rows = await _context.Database.ExecuteSqlRawAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@IsAutoApprove", isAutoApprove));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Email campaigns with Auto_Approve on that are live: not a dry run and not paused. Across all businesses, for the
    /// dispatcher's cycle (R11.11); each is checked again against its own business when it is processed.
    /// </summary>
    public async Task<List<ProspectCampaign>> GetAutoApproveCampaignsUnfilteredAsync()
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [sales].[ProspectCampaign]
                WHERE [IsAutoApprove] = 1 AND [IsDryRun] = 0 AND [IsOutreachPaused] = 0 AND [OutreachChannelTypeId] = 2";

            return await _context.Set<ProspectCampaign>()
                .FromSqlRaw(query)
                .IgnoreQueryFilters()
                .AsNoTracking()
                .ToListAsync();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sets the campaign kill switch; returns false when it already had that value.</summary>
    public async Task<bool> SetOutreachPausedAsync(int id, int businessId, bool isPaused)
    {
        try
        {
            const string query = @"
                UPDATE [sales].[ProspectCampaign]
                SET [IsOutreachPaused] = @IsPaused
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [IsOutreachPaused] <> @IsPaused";

            var rows = await _context.Database.ExecuteSqlRawAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@IsPaused", isPaused));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<ProspectCampaign>> GetAllByBusinessAsync(int businessId)
    {
        try
        {
            // NOTE: no ORDER BY in the raw SQL. Because ProspectCampaign has a global query
            // filter, EF wraps this statement as a subquery and SQL Server rejects an ORDER BY
            // inside a subquery/derived table (unless TOP/OFFSET is present). Order in LINQ on
            // the composed IQueryable instead, so the sort lands on the outer query.
            var query = $@"
                SELECT {SelectColumns}
                FROM [sales].[ProspectCampaign]
                WHERE [BusinessId] = @BusinessId";

            var results = await _context.Set<ProspectCampaign>()
                .FromSqlRaw(query, new SqlParameter("@BusinessId", businessId))
                .OrderBy(c => c.Status)
                .ThenByDescending(c => c.CreatedAtUtc)
                .ToListAsync();
            return results;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Tenant-less list for the outreach dispatcher: email campaigns of the business whose end date
    /// lies between <paramref name="fromDate"/> and <paramref name="toDate"/> inclusive. Not tracked.
    /// </summary>
    public async Task<List<ProspectCampaign>> GetEmailCampaignsEndingBetweenAsync(int businessId, DateOnly fromDate, DateOnly toDate)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [sales].[ProspectCampaign]
                WHERE [BusinessId] = @BusinessId
                  AND [OutreachChannelTypeId] = 2
                  AND [EndDate] IS NOT NULL AND [EndDate] BETWEEN @FromDate AND @ToDate";

            return await _context.Set<ProspectCampaign>()
                .FromSqlRaw(query,
                    new SqlParameter("@BusinessId", businessId),
                    new SqlParameter("@FromDate", System.Data.SqlDbType.Date) { Value = fromDate.ToDateTime(TimeOnly.MinValue) },
                    new SqlParameter("@ToDate", System.Data.SqlDbType.Date) { Value = toDate.ToDateTime(TimeOnly.MinValue) })
                .IgnoreQueryFilters()
                .AsNoTracking()
                .ToListAsync();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Returns prospect counts grouped by prospect Status for one campaign, for the funnel.
    /// Key = prospect Status (1..6), Value = count.
    /// </summary>
    public async Task<Dictionary<byte, int>> GetFunnelCountsAsync(int campaignId, int businessId)
    {
        try
        {
            const string query = @"
                SELECT [Status], COUNT(*) AS [Cnt]
                FROM [sales].[Prospect]
                WHERE [ProspectCampaignId] = @CampaignId AND [BusinessId] = @BusinessId
                GROUP BY [Status]";

            var result = new Dictionary<byte, int>();
            var connection = _context.Database.GetDbConnection();
            try
            {
                if (connection.State != ConnectionState.Open)
                    await connection.OpenAsync();

                using var command = connection.CreateCommand();
                command.CommandText = query;
                var transaction = _context.Database.CurrentTransaction;
                if (transaction != null)
                    command.Transaction = transaction.GetDbTransaction();

                command.Parameters.Add(new SqlParameter("@CampaignId", campaignId));
                command.Parameters.Add(new SqlParameter("@BusinessId", businessId));

                using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    result[(byte)reader.GetByte(0)] = reader.GetInt32(1);
                }
            }
            finally
            {
                if (connection.State == ConnectionState.Open && _context.Database.CurrentTransaction == null)
                    await connection.CloseAsync();
            }
            return result;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Count of prospects in a campaign whose NextActionDate is on or before the given date (follow-ups due).</summary>
    public async Task<int> GetFollowUpsDueCountAsync(int campaignId, int businessId, DateTime onOrBefore)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*)
                FROM [sales].[Prospect]
                WHERE [ProspectCampaignId] = @CampaignId AND [BusinessId] = @BusinessId
                  AND [Status] NOT IN (5, 6)
                  AND [NextActionDate] IS NOT NULL
                  AND [NextActionDate] <= @OnOrBefore";

            var connection = _context.Database.GetDbConnection();
            try
            {
                if (connection.State != ConnectionState.Open)
                    await connection.OpenAsync();

                using var command = connection.CreateCommand();
                command.CommandText = query;
                var transaction = _context.Database.CurrentTransaction;
                if (transaction != null)
                    command.Transaction = transaction.GetDbTransaction();

                command.Parameters.Add(new SqlParameter("@CampaignId", campaignId));
                command.Parameters.Add(new SqlParameter("@BusinessId", businessId));
                command.Parameters.Add(new SqlParameter("@OnOrBefore", onOrBefore.Date));

                var result = await command.ExecuteScalarAsync();
                return result != null && result != DBNull.Value ? (int)result : 0;
            }
            finally
            {
                if (connection.State == ConnectionState.Open && _context.Database.CurrentTransaction == null)
                    await connection.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
