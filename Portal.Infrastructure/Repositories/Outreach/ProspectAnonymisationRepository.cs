using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[ProspectAnonymisation] (R26.3, R26.15): which prospects were
/// anonymised, why and by whom. The anonymisation itself is done by the anonymiser in one transaction.
/// </summary>
public class ProspectAnonymisationRepository : OutreachRepositoryBase<ProspectAnonymisation>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ProspectId], [AnonymisationReasonTypeId], [IsIdentityRemoved], [ActedByUserId], [UpdatedAtUtc], [CreatedAtUtc]";

    public ProspectAnonymisationRepository(DbContext context) : base(context) { }

    public async Task<ProspectAnonymisation?> GetAsync(int businessId, int prospectId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[ProspectAnonymisation]
                WHERE [outreach].[ProspectAnonymisation].[BusinessId] = @BusinessId
                  AND [outreach].[ProspectAnonymisation].[ProspectId] = @ProspectId";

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
    /// Records the anonymisation of a prospect. A row for research-only clearing is upgraded when the
    /// prospect is later anonymised in full; a fully anonymised row is never downgraded.
    /// </summary>
    public async Task UpsertAsync(int businessId, int prospectId, AnonymisationReason reason, bool isIdentityRemoved, string? actedByUserId)
    {
        try
        {
            const string query = @"
                MERGE [outreach].[ProspectAnonymisation] WITH (HOLDLOCK) AS target
                USING (SELECT @ProspectId AS [ProspectId]) AS source
                ON target.[ProspectId] = source.[ProspectId] AND target.[BusinessId] = @BusinessId
                WHEN MATCHED AND target.[IsIdentityRemoved] = 0 AND @IsIdentityRemoved = 1 THEN
                    UPDATE SET [AnonymisationReasonTypeId] = @Reason, [IsIdentityRemoved] = 1,
                               [ActedByUserId] = @UserId, [UpdatedAtUtc] = GETUTCDATE()
                WHEN NOT MATCHED THEN
                    INSERT ([BusinessId], [ProspectId], [AnonymisationReasonTypeId], [IsIdentityRemoved], [ActedByUserId])
                    VALUES (@BusinessId, @ProspectId, @Reason, @IsIdentityRemoved, @UserId);";

            await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@Reason", (byte)reason),
                new SqlParameter("@IsIdentityRemoved", isIdentityRemoved),
                new SqlParameter("@UserId", Db(actedByUserId)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
