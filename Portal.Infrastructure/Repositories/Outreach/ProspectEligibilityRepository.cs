using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[ProspectEligibility] (R7, R8). The eligibility decision
/// itself lives in EligibilityService.
/// </summary>
public class ProspectEligibilityRepository : OutreachRepositoryBase<ProspectEligibility>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ProspectId], [CorporateLegalStatus], [EligibilityEvidenceUrl], [IsEmailVerified],
        [VerifiedByUserId], [VerifiedAtUtc], [VerifiedPageUrl], [IsRetentionHold], [DomainOverrideReason],
        [DomainOverrideByUserId], [DomainOverrideAtUtc], [UpdatedAtUtc], [CreatedAtUtc]";

    public ProspectEligibilityRepository(DbContext context) : base(context) { }

    public async Task<ProspectEligibility?> GetByProspectAsync(int businessId, int prospectId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[ProspectEligibility]
                WHERE [outreach].[ProspectEligibility].[BusinessId] = @BusinessId
                  AND [outreach].[ProspectEligibility].[ProspectId] = @ProspectId";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Sentiment of the prospect's most recent activity (1 Positive, 2 Neutral, 3 Negative) or null.
    /// A negative last activity is the "stop point" that makes a prospect not email-eligible (R21.14).
    /// </summary>
    public async Task<byte?> GetLastActivitySentimentAsync(int businessId, int prospectId)
    {
        try
        {
            const string query = @"
                SELECT TOP (1) [sales].[ProspectActivity].[Sentiment]
                FROM [sales].[ProspectActivity]
                WHERE [sales].[ProspectActivity].[BusinessId] = @BusinessId
                  AND [sales].[ProspectActivity].[ProspectId] = @ProspectId
                ORDER BY [sales].[ProspectActivity].[OccurredAtUtc] DESC, [sales].[ProspectActivity].[Id] DESC";

            var rows = await ReadAsync(query,
                reader => reader.IsDBNull(0) ? (byte?)null : Convert.ToByte(reader.GetValue(0)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId));
            return rows.Count == 0 ? null : rows[0];
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<ProspectEligibility>> GetForCampaignAsync(int businessId, int campaignId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumnsQualified}
                FROM [outreach].[ProspectEligibility]
                INNER JOIN [sales].[Prospect] ON [sales].[Prospect].[Id] = [outreach].[ProspectEligibility].[ProspectId]
                WHERE [outreach].[ProspectEligibility].[BusinessId] = @BusinessId
                  AND [sales].[Prospect].[BusinessId] = @BusinessId
                  AND [sales].[Prospect].[ProspectCampaignId] = @CampaignId";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Writes the import columns (corporate legal status and evidence URL), creating the row when
    /// needed. Verification, override and retention state are left untouched.
    /// </summary>
    public async Task UpsertImportFieldsAsync(int businessId, int prospectId, string? corporateLegalStatus, string? eligibilityEvidenceUrl)
    {
        try
        {
            const string query = @"
                MERGE [outreach].[ProspectEligibility] WITH (HOLDLOCK) AS target
                USING (SELECT @ProspectId AS [ProspectId]) AS source
                ON target.[ProspectId] = source.[ProspectId] AND target.[BusinessId] = @BusinessId
                WHEN MATCHED THEN
                    UPDATE SET [CorporateLegalStatus] = @LegalStatus,
                               [EligibilityEvidenceUrl] = @EvidenceUrl,
                               [UpdatedAtUtc] = GETUTCDATE()
                WHEN NOT MATCHED THEN
                    INSERT ([BusinessId], [ProspectId], [CorporateLegalStatus], [EligibilityEvidenceUrl])
                    VALUES (@BusinessId, @ProspectId, @LegalStatus, @EvidenceUrl);";

            await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@LegalStatus", Db(corporateLegalStatus)),
                new SqlParameter("@EvidenceUrl", Db(eligibilityEvidenceUrl)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Records that an Operator verified the address on the given page (R8).</summary>
    public async Task<bool> SetVerifiedAsync(int businessId, int prospectId, string verifiedByUserId, string verifiedPageUrl)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ProspectEligibility]
                SET [IsEmailVerified] = 1, [VerifiedByUserId] = @UserId, [VerifiedAtUtc] = GETUTCDATE(),
                    [VerifiedPageUrl] = @PageUrl, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@UserId", verifiedByUserId),
                new SqlParameter("@PageUrl", verifiedPageUrl));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Clears verification, for example after the address was corrected (R8.6, R33.15).</summary>
    public async Task ClearVerificationAsync(int businessId, int prospectId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ProspectEligibility]
                SET [IsEmailVerified] = 0, [VerifiedByUserId] = NULL, [VerifiedAtUtc] = NULL,
                    [VerifiedPageUrl] = NULL, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId AND [IsEmailVerified] = 1";

            await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sets or clears (null reason) the documented override of the company domain duplicate flag.</summary>
    public async Task<bool> SetDomainOverrideAsync(int businessId, int prospectId, string? reason, string? userId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ProspectEligibility]
                SET [DomainOverrideReason] = @Reason,
                    [DomainOverrideByUserId] = CASE WHEN @Reason IS NULL THEN NULL ELSE @UserId END,
                    [DomainOverrideAtUtc] = CASE WHEN @Reason IS NULL THEN NULL ELSE GETUTCDATE() END,
                    [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@Reason", Db(reason)),
                new SqlParameter("@UserId", Db(userId)));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<bool> SetRetentionHoldAsync(int businessId, int prospectId, bool isRetentionHold)
    {
        try
        {
            // A prospect may have no eligibility row yet (it is created by the import or the first
            // verification), so the hold creates it. The prospect must belong to the business.
            const string query = @"
                UPDATE [outreach].[ProspectEligibility]
                SET [IsRetentionHold] = @IsHold, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId;

                IF @@ROWCOUNT = 0
                    INSERT INTO [outreach].[ProspectEligibility] ([BusinessId], [ProspectId], [IsRetentionHold])
                    SELECT [sales].[Prospect].[BusinessId], [sales].[Prospect].[Id], @IsHold
                    FROM [sales].[Prospect]
                    WHERE [sales].[Prospect].[Id] = @ProspectId AND [sales].[Prospect].[BusinessId] = @BusinessId;

                SELECT COUNT(*) FROM [outreach].[ProspectEligibility]
                WHERE [outreach].[ProspectEligibility].[BusinessId] = @BusinessId
                  AND [outreach].[ProspectEligibility].[ProspectId] = @ProspectId
                  AND [outreach].[ProspectEligibility].[IsRetentionHold] = @IsHold;";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@IsHold", isRetentionHold)) == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public const string SelectColumnsQualified = @"
        [outreach].[ProspectEligibility].[Id], [outreach].[ProspectEligibility].[BusinessId],
        [outreach].[ProspectEligibility].[ProspectId], [outreach].[ProspectEligibility].[CorporateLegalStatus],
        [outreach].[ProspectEligibility].[EligibilityEvidenceUrl], [outreach].[ProspectEligibility].[IsEmailVerified],
        [outreach].[ProspectEligibility].[VerifiedByUserId], [outreach].[ProspectEligibility].[VerifiedAtUtc],
        [outreach].[ProspectEligibility].[VerifiedPageUrl], [outreach].[ProspectEligibility].[IsRetentionHold],
        [outreach].[ProspectEligibility].[DomainOverrideReason], [outreach].[ProspectEligibility].[DomainOverrideByUserId],
        [outreach].[ProspectEligibility].[DomainOverrideAtUtc], [outreach].[ProspectEligibility].[UpdatedAtUtc],
        [outreach].[ProspectEligibility].[CreatedAtUtc]";
}
