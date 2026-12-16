using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>Result of creating a suppression entry.</summary>
/// <param name="IsCreated">False when an entry for the same key already existed (it is left unchanged).</param>
/// <param name="SuppressionId">The id of the new or the existing entry.</param>
public record SuppressionInsertResult(bool IsCreated, int SuppressionId);

/// <summary>
/// Raw-SQL repository for [outreach].[Suppression] (R21). Keys are stored normalised. An address
/// entry matches that address; a domain entry matches exactly that domain and never its
/// subdomains (R21.3). Re-import never changes suppression rows; removal is a Super_Admin action
/// audited by SuppressionService.
/// </summary>
public class SuppressionRepository : OutreachRepositoryBase<Suppression>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [SuppressionKeyTypeId], [KeyValue], [Reason], [SuppressionSourceTypeId], [OutcomeRecordId], [CreatedByUserId], [CreatedAtUtc]";

    public SuppressionRepository(DbContext context) : base(context) { }

    /// <summary>
    /// Entries that block <paramref name="normalizedAddress"/>: its address entry and the entry for
    /// its exact domain. Address entries come first.
    /// </summary>
    public async Task<List<Suppression>> FindMatchesAsync(int businessId, string normalizedAddress)
    {
        try
        {
            var atIndex = normalizedAddress.LastIndexOf('@');
            var domain = atIndex >= 0 && atIndex < normalizedAddress.Length - 1
                ? normalizedAddress[(atIndex + 1)..]
                : null;

            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[Suppression]
                WHERE [outreach].[Suppression].[BusinessId] = @BusinessId
                  AND (([outreach].[Suppression].[SuppressionKeyTypeId] = @AddressType AND [outreach].[Suppression].[KeyValue] = @Address)
                    OR (@Domain IS NOT NULL AND [outreach].[Suppression].[SuppressionKeyTypeId] = @DomainType
                        AND [outreach].[Suppression].[KeyValue] = @Domain))
                ORDER BY [outreach].[Suppression].[SuppressionKeyTypeId], [outreach].[Suppression].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Address", normalizedAddress),
                new SqlParameter("@Domain", Db(domain)),
                new SqlParameter("@AddressType", (byte)SuppressionKeyType.Address),
                new SqlParameter("@DomainType", (byte)SuppressionKeyType.Domain));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<Suppression?> GetByIdAsync(int id, int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[Suppression]
                WHERE [outreach].[Suppression].[Id] = @Id
                  AND [outreach].[Suppression].[BusinessId] = @BusinessId";

            return await QuerySingleAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Creates the entry when none exists for the key; an existing entry is never changed.</summary>
    public async Task<SuppressionInsertResult> InsertIfMissingAsync(Suppression entity)
    {
        try
        {
            const string query = @"
                DECLARE @ExistingId INT = (
                    SELECT [outreach].[Suppression].[Id]
                    FROM [outreach].[Suppression] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [outreach].[Suppression].[BusinessId] = @BusinessId
                      AND [outreach].[Suppression].[SuppressionKeyTypeId] = @KeyType
                      AND [outreach].[Suppression].[KeyValue] = @KeyValue);

                IF @ExistingId IS NOT NULL
                BEGIN
                    SELECT CAST(0 AS BIT), @ExistingId;
                    RETURN;
                END

                INSERT INTO [outreach].[Suppression] ([BusinessId], [SuppressionKeyTypeId], [KeyValue], [Reason], [SuppressionSourceTypeId], [OutcomeRecordId], [CreatedByUserId])
                VALUES (@BusinessId, @KeyType, @KeyValue, @Reason, @Source, @OutcomeRecordId, @CreatedByUserId);

                SELECT CAST(1 AS BIT), CAST(SCOPE_IDENTITY() AS INT);";

            return await InTransactionAsync(async () =>
            {
                var rows = await ReadAsync(query,
                    reader => new SuppressionInsertResult(reader.GetBoolean(0), reader.GetInt32(1)),
                    new SqlParameter("@BusinessId", entity.BusinessId),
                    new SqlParameter("@KeyType", (byte)entity.KeyType),
                    new SqlParameter("@KeyValue", entity.KeyValue),
                    new SqlParameter("@Reason", Db(entity.Reason)),
                    new SqlParameter("@Source", (byte)entity.Source),
                    new SqlParameter("@OutcomeRecordId", Db(entity.OutcomeRecordId)),
                    new SqlParameter("@CreatedByUserId", Db(entity.CreatedByUserId)));
                return rows[0];
            });
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Paged list with an optional substring search on the key, 15 rows per page by default.</summary>
    public async Task<PagedResult<Suppression>> GetPageAsync(int businessId, string? search, int page, int pageSize = 15)
    {
        try
        {
            var searchValue = string.IsNullOrWhiteSpace(search) ? null : search.Trim().ToLowerInvariant();

            const string countQuery = @"
                SELECT COUNT(*)
                FROM [outreach].[Suppression]
                WHERE [outreach].[Suppression].[BusinessId] = @BusinessId
                  AND (@Search IS NULL OR CHARINDEX(@Search, [outreach].[Suppression].[KeyValue]) > 0)";

            var total = await ScalarAsync<int>(countQuery,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Search", Db(searchValue)));

            if (total == 0)
                return new PagedResult<Suppression> { Items = new List<Suppression>(), CurrentPage = 1, PageSize = pageSize, TotalCount = 0 };

            var totalPages = (int)Math.Ceiling((double)total / pageSize);
            page = Math.Clamp(page, 1, totalPages);

            var dataQuery = $@"
                SELECT {SelectColumns}
                FROM [outreach].[Suppression]
                WHERE [outreach].[Suppression].[BusinessId] = @BusinessId
                  AND (@Search IS NULL OR CHARINDEX(@Search, [outreach].[Suppression].[KeyValue]) > 0)
                ORDER BY [outreach].[Suppression].[Id] DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

            var items = await QueryListAsync(dataQuery,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Search", Db(searchValue)),
                new SqlParameter("@Offset", (page - 1) * pageSize),
                new SqlParameter("@PageSize", pageSize));

            return new PagedResult<Suppression> { Items = items, CurrentPage = page, PageSize = pageSize, TotalCount = total };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Removes one entry (Super_Admin action; the service requires a reason and audits it, R21.12).</summary>
    public async Task<bool> DeleteAsync(int id, int businessId)
    {
        try
        {
            const string query = @"
                DELETE FROM [outreach].[Suppression]
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Removes only the entries created by one outcome, used when an automatic outcome is rejected
    /// (R34). Entries that existed before the outcome are never touched.
    /// </summary>
    public async Task<int> DeleteByOutcomeRecordAsync(int businessId, int outcomeRecordId)
    {
        try
        {
            const string query = @"
                DELETE FROM [outreach].[Suppression]
                WHERE [BusinessId] = @BusinessId AND [OutcomeRecordId] = @OutcomeRecordId";

            return await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@OutcomeRecordId", outcomeRecordId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
