using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL reads of [outreach].[Market] (migration 243). The table is the same for every business
/// and is edited in the database, so nothing here takes a business id.
/// </summary>
public class OutreachMarketRepository : OutreachRepositoryBase<OutreachMarket>
{
    public const string SelectColumns = "[Id], [Code], [Name], [IsActive], [SortOrder], [CreatedAtUtc]";

    public OutreachMarketRepository(DbContext context) : base(context) { }

    /// <summary>Every market, active first in the configured order.</summary>
    public async Task<List<OutreachMarket>> GetAllAsync()
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[Market]
                ORDER BY [outreach].[Market].[IsActive] DESC, [outreach].[Market].[SortOrder], [outreach].[Market].[Name]";
            return await QueryListAsync(query);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The market with this code (active or not), or null.</summary>
    public async Task<OutreachMarket?> GetByCodeAsync(string code)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[Market]
                WHERE [outreach].[Market].[Code] = @Code";
            return await QuerySingleAsync(query, new SqlParameter("@Code", code));
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
