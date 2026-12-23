using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Append-only repository for [outreach].[AuditEntry]. Insert and select only: there is
/// deliberately no update or delete method. A null businessId means a platform-wide entry
/// (for example a Delivery_Failure_Rule change). Callers never pass secrets or message bodies.
/// </summary>
public class AuditEntryRepository : OutreachRepositoryBase<AuditEntry>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [EntityType], [EntityId], [ActionType], [ActedByUserId], [ContentHash], [Detail], [CreatedAtUtc]";

    private const int DetailMaxLength = 2000;

    public AuditEntryRepository(DbContext context) : base(context) { }

    public async Task<int> InsertAsync(AuditEntry entry)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[AuditEntry]
                    ([BusinessId], [EntityType], [EntityId], [ActionType], [ActedByUserId], [ContentHash], [Detail])
                VALUES
                    (@BusinessId, @EntityType, @EntityId, @ActionType, @ActedByUserId, @ContentHash, @Detail);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            var detail = entry.Detail is { Length: > DetailMaxLength } ? entry.Detail[..DetailMaxLength] : entry.Detail;

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", Db(entry.BusinessId)),
                new SqlParameter("@EntityType", entry.EntityType),
                new SqlParameter("@EntityId", Db(entry.EntityId)),
                new SqlParameter("@ActionType", entry.ActionType),
                new SqlParameter("@ActedByUserId", Db(entry.ActedByUserId)),
                new SqlParameter("@ContentHash", Db(entry.ContentHash)),
                new SqlParameter("@Detail", Db(detail)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Entries of one entity, newest first. A null businessId selects platform-wide entries.</summary>
    public async Task<List<AuditEntry>> GetForEntityAsync(int? businessId, string entityType, int entityId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[AuditEntry]
                WHERE ([outreach].[AuditEntry].[BusinessId] = @BusinessId
                       OR (@BusinessId IS NULL AND [outreach].[AuditEntry].[BusinessId] IS NULL))
                  AND [outreach].[AuditEntry].[EntityType] = @EntityType
                  AND [outreach].[AuditEntry].[EntityId] = @EntityId
                ORDER BY [outreach].[AuditEntry].[Id] DESC";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", Db(businessId)),
                new SqlParameter("@EntityType", entityType),
                new SqlParameter("@EntityId", entityId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The time of the newest entry of one action type for a business, or null (for example the last review digest).</summary>
    public async Task<DateTime?> GetLatestAtAsync(int businessId, string entityType, string actionType)
    {
        try
        {
            const string query = @"
                SELECT MAX([outreach].[AuditEntry].[CreatedAtUtc])
                FROM [outreach].[AuditEntry]
                WHERE [outreach].[AuditEntry].[BusinessId] = @BusinessId
                  AND [outreach].[AuditEntry].[EntityType] = @EntityType
                  AND [outreach].[AuditEntry].[ActionType] = @ActionType";

            return await ScalarAsync<DateTime?>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@EntityType", entityType),
                new SqlParameter("@ActionType", actionType));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Counts entries of one action type for a business (for example manual approvals for the Auto_Approve unlock).</summary>
    public async Task<int> CountByActionAsync(int businessId, string entityType, string actionType)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*)
                FROM [outreach].[AuditEntry]
                WHERE [outreach].[AuditEntry].[BusinessId] = @BusinessId
                  AND [outreach].[AuditEntry].[EntityType] = @EntityType
                  AND [outreach].[AuditEntry].[ActionType] = @ActionType";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@EntityType", entityType),
                new SqlParameter("@ActionType", actionType));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// One page of a business's entries, newest first, optionally limited to some entity types
    /// (the Cold Outreach activity log). The type list is passed as parameters, never inlined.
    /// </summary>
    public async Task<(List<AuditEntry> Rows, int TotalCount)> GetPageForBusinessAsync(int businessId,
        IReadOnlyCollection<string>? entityTypes, int page, int pageSize)
    {
        try
        {
            var parameters = new List<SqlParameter> { new("@BusinessId", businessId) };
            var typeFilter = string.Empty;
            if (entityTypes is { Count: > 0 })
            {
                var names = entityTypes.Select((type, index) =>
                {
                    parameters.Add(new SqlParameter("@Type" + index, type));
                    return "@Type" + index;
                }).ToList();
                typeFilter = $" AND [outreach].[AuditEntry].[EntityType] IN ({string.Join(", ", names)})";
            }

            var where = "WHERE [outreach].[AuditEntry].[BusinessId] = @BusinessId" + typeFilter;
            var total = await ScalarAsync<int>("SELECT COUNT(*) FROM [outreach].[AuditEntry] " + where,
                parameters.Select(Clone).ToArray());
            if (total == 0)
                return (new List<AuditEntry>(), 0);

            var totalPages = (int)Math.Ceiling((double)total / pageSize);
            page = Math.Clamp(page, 1, totalPages);
            var pageParameters = parameters.Select(Clone).ToList();
            pageParameters.Add(new SqlParameter("@Offset", (page - 1) * pageSize));
            pageParameters.Add(new SqlParameter("@PageSize", pageSize));

            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[AuditEntry]
                {where}
                ORDER BY [outreach].[AuditEntry].[Id] DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

            return (await QueryListAsync(query, pageParameters.ToArray()), total);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // A SqlParameter belongs to one command, so each query gets its own copies.
    private static SqlParameter Clone(SqlParameter parameter) => new(parameter.ParameterName, parameter.Value);

    /// <summary>Most recent entries of a business, newest first.</summary>
    public async Task<List<AuditEntry>> GetRecentForBusinessAsync(int businessId, int take)
    {
        try
        {
            var query = $@"
                SELECT TOP (@Take) {SelectColumns}
                FROM [outreach].[AuditEntry]
                WHERE [outreach].[AuditEntry].[BusinessId] = @BusinessId
                ORDER BY [outreach].[AuditEntry].[Id] DESC";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Take", Math.Clamp(take, 1, 500)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
