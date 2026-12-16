using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>Result of approving a Compliance_Policy version.</summary>
/// <param name="IsApproved">False when the version was not in Draft or Suspended status.</param>
/// <param name="SupersededPolicyId">The previously Approved version that became Superseded, if any.</param>
public record CompliancePolicyApprovalResult(bool IsApproved, int? SupersededPolicyId);

/// <summary>
/// Raw-SQL repository for [outreach].[CompliancePolicy] (R32). At most one Approved version per
/// business and market: approval supersedes the current one in the same transaction, and a
/// filtered unique index backs it up. Validation (document references, launch gates, Super_Admin)
/// and auditing belong to the service.
/// </summary>
public class CompliancePolicyRepository : OutreachRepositoryBase<CompliancePolicy>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [MarketCode], [VersionNumber], [CompliancePolicyStatusTypeId], [ApprovedByUserId], [ApprovedAtUtc],
        [DocumentRefs], [Note], [UpdatedAtUtc], [CreatedAtUtc]";

    public CompliancePolicyRepository(DbContext context) : base(context) { }

    public async Task<CompliancePolicy?> GetByIdAsync(int id, int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[CompliancePolicy]
                WHERE [outreach].[CompliancePolicy].[Id] = @Id
                  AND [outreach].[CompliancePolicy].[BusinessId] = @BusinessId";

            return await QuerySingleAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The Approved version for a market, or null (a Draft, Suspended or missing policy blocks sending).</summary>
    public async Task<CompliancePolicy?> GetApprovedAsync(int businessId, string marketCode)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[CompliancePolicy]
                WHERE [outreach].[CompliancePolicy].[BusinessId] = @BusinessId
                  AND [outreach].[CompliancePolicy].[MarketCode] = @MarketCode
                  AND [outreach].[CompliancePolicy].[CompliancePolicyStatusTypeId] = @Approved";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@MarketCode", marketCode),
                new SqlParameter("@Approved", (byte)CompliancePolicyStatus.Approved));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<CompliancePolicy>> GetAllForBusinessAsync(int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[CompliancePolicy]
                WHERE [outreach].[CompliancePolicy].[BusinessId] = @BusinessId
                ORDER BY [outreach].[CompliancePolicy].[MarketCode], [outreach].[CompliancePolicy].[VersionNumber] DESC";

            return await QueryListAsync(query, new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Creates the next Draft version for a market and returns its id.</summary>
    public async Task<int> InsertDraftAsync(int businessId, string marketCode, string? documentRefs, string? note)
    {
        try
        {
            const string query = @"
                DECLARE @NextVersion INT = 1 + ISNULL((
                    SELECT MAX([outreach].[CompliancePolicy].[VersionNumber])
                    FROM [outreach].[CompliancePolicy] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [outreach].[CompliancePolicy].[BusinessId] = @BusinessId
                      AND [outreach].[CompliancePolicy].[MarketCode] = @MarketCode), 0);

                INSERT INTO [outreach].[CompliancePolicy] ([BusinessId], [MarketCode], [VersionNumber], [CompliancePolicyStatusTypeId], [DocumentRefs], [Note])
                VALUES (@BusinessId, @MarketCode, @NextVersion, @Draft, @DocumentRefs, @Note);

                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            return await InTransactionAsync(async () => await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@MarketCode", marketCode),
                new SqlParameter("@Draft", (byte)CompliancePolicyStatus.Draft),
                new SqlParameter("@DocumentRefs", Db(documentRefs)),
                new SqlParameter("@Note", Db(note))));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Updates the document references and note of a Draft version.</summary>
    public async Task<bool> UpdateDraftAsync(int id, int businessId, string? documentRefs, string? note)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[CompliancePolicy]
                SET [DocumentRefs] = @DocumentRefs, [Note] = @Note, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [CompliancePolicyStatusTypeId] = @Draft";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Draft", (byte)CompliancePolicyStatus.Draft),
                new SqlParameter("@DocumentRefs", Db(documentRefs)),
                new SqlParameter("@Note", Db(note)));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Approves a Draft or Suspended version and, in the same transaction, sets the currently
    /// Approved version of that market (if any) to Superseded (R32.2).
    /// </summary>
    public async Task<CompliancePolicyApprovalResult> ApproveAsync(int id, int businessId, string approvedByUserId)
    {
        try
        {
            const string query = @"
                DECLARE @MarketCode CHAR(2) = (
                    SELECT [outreach].[CompliancePolicy].[MarketCode]
                    FROM [outreach].[CompliancePolicy] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [outreach].[CompliancePolicy].[Id] = @Id
                      AND [outreach].[CompliancePolicy].[BusinessId] = @BusinessId
                      AND [outreach].[CompliancePolicy].[CompliancePolicyStatusTypeId] IN (@Draft, @Suspended));

                IF @MarketCode IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT) AS [IsApproved], CAST(NULL AS INT) AS [SupersededPolicyId];
                    RETURN;
                END

                DECLARE @SupersededPolicyId INT = (
                    SELECT [outreach].[CompliancePolicy].[Id]
                    FROM [outreach].[CompliancePolicy] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [outreach].[CompliancePolicy].[BusinessId] = @BusinessId
                      AND [outreach].[CompliancePolicy].[MarketCode] = @MarketCode
                      AND [outreach].[CompliancePolicy].[CompliancePolicyStatusTypeId] = @Approved);

                UPDATE [outreach].[CompliancePolicy]
                SET [CompliancePolicyStatusTypeId] = @Superseded, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @SupersededPolicyId;

                UPDATE [outreach].[CompliancePolicy]
                SET [CompliancePolicyStatusTypeId] = @Approved, [ApprovedByUserId] = @UserId, [ApprovedAtUtc] = GETUTCDATE(), [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId;

                SELECT CAST(1 AS BIT) AS [IsApproved], @SupersededPolicyId AS [SupersededPolicyId];";

            return await InTransactionAsync(async () =>
            {
                var rows = await ReadAsync(query,
                    reader => new CompliancePolicyApprovalResult(
                        reader.GetBoolean(0),
                        reader.IsDBNull(1) ? null : reader.GetInt32(1)),
                    new SqlParameter("@Id", id),
                    new SqlParameter("@BusinessId", businessId),
                    new SqlParameter("@UserId", approvedByUserId),
                    new SqlParameter("@Draft", (byte)CompliancePolicyStatus.Draft),
                    new SqlParameter("@Approved", (byte)CompliancePolicyStatus.Approved),
                    new SqlParameter("@Suspended", (byte)CompliancePolicyStatus.Suspended),
                    new SqlParameter("@Superseded", (byte)CompliancePolicyStatus.Superseded));
                return rows.FirstOrDefault() ?? new CompliancePolicyApprovalResult(false, null);
            });
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Suspends the Approved version (R32.5). Returns false when it was not Approved.</summary>
    public async Task<bool> SuspendAsync(int id, int businessId)
    {
        try
        {
            return await SetStatusAsync(id, businessId,
                new[] { CompliancePolicyStatus.Approved }, CompliancePolicyStatus.Suspended);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Retires a Draft, Approved or Suspended version without approving another.</summary>
    public async Task<bool> SupersedeAsync(int id, int businessId)
    {
        try
        {
            return await SetStatusAsync(id, businessId,
                new[] { CompliancePolicyStatus.Draft, CompliancePolicyStatus.Approved, CompliancePolicyStatus.Suspended },
                CompliancePolicyStatus.Superseded);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private async Task<bool> SetStatusAsync(int id, int businessId, CompliancePolicyStatus[] from, CompliancePolicyStatus to)
    {
        var fromList = string.Join(", ", from.Select(status => ((byte)status).ToString()));
        var query = $@"
            UPDATE [outreach].[CompliancePolicy]
            SET [CompliancePolicyStatusTypeId] = @To, [UpdatedAtUtc] = GETUTCDATE()
            WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [CompliancePolicyStatusTypeId] IN ({fromList})";

        var rows = await ExecuteAsync(query,
            new SqlParameter("@Id", id),
            new SqlParameter("@BusinessId", businessId),
            new SqlParameter("@To", (byte)to));
        return rows == 1;
    }
}
