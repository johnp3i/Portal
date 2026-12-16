using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[DeliveryFailureRule] (R33). Rules are platform-wide, so
/// there is no businessId. Validation (permanent classes have no retry, retry count within the
/// platform maximum), Super_Admin checks and audit entries belong to DeliveryFailureService; the
/// database check constraints back the permanent-class rule up.
/// </summary>
public class DeliveryFailureRuleRepository : OutreachRepositoryBase<DeliveryFailureRule>
{
    public const string SelectColumns = @"
        [Id], [ReasonName], [EnhancedStatusCode], [SmtpReplyCode], [ResponseTextPattern], [DeliveryFailureClassTypeId], [RetryCount],
        [InitialBackoffSeconds], [DeliveryFailureActionTypeId], [IsHardBounce], [Priority], [IsActive], [UpdatedByUserId], [UpdatedAtUtc], [CreatedAtUtc]";

    public DeliveryFailureRuleRepository(DbContext context) : base(context) { }

    /// <summary>Active rules, highest priority first; read every dispatcher cycle so edits apply without a restart (R33.10).</summary>
    public async Task<List<DeliveryFailureRule>> GetActiveAsync()
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[DeliveryFailureRule]
                WHERE [outreach].[DeliveryFailureRule].[IsActive] = 1
                ORDER BY [outreach].[DeliveryFailureRule].[Priority] DESC, [outreach].[DeliveryFailureRule].[Id]";

            return await QueryListAsync(query);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<DeliveryFailureRule>> GetAllAsync()
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[DeliveryFailureRule]
                ORDER BY [outreach].[DeliveryFailureRule].[ReasonName], [outreach].[DeliveryFailureRule].[Priority] DESC,
                         [outreach].[DeliveryFailureRule].[Id]";

            return await QueryListAsync(query);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<DeliveryFailureRule?> GetByIdAsync(int id)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[DeliveryFailureRule]
                WHERE [outreach].[DeliveryFailureRule].[Id] = @Id";

            return await QuerySingleAsync(query, new SqlParameter("@Id", id));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<int> InsertAsync(DeliveryFailureRule entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[DeliveryFailureRule]
                    ([ReasonName], [EnhancedStatusCode], [SmtpReplyCode], [ResponseTextPattern], [DeliveryFailureClassTypeId], [RetryCount],
                     [InitialBackoffSeconds], [DeliveryFailureActionTypeId], [IsHardBounce], [Priority], [IsActive], [UpdatedByUserId], [UpdatedAtUtc])
                VALUES
                    (@ReasonName, @EnhancedCode, @ReplyCode, @Pattern, @FailureClass, @RetryCount,
                     @Backoff, @Action, @IsHardBounce, @Priority, @IsActive, @UserId, GETUTCDATE());
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            return await ScalarAsync<int>(query, BuildParameters(entity, includeId: false));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<bool> UpdateAsync(DeliveryFailureRule entity)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[DeliveryFailureRule]
                SET [ReasonName] = @ReasonName,
                    [EnhancedStatusCode] = @EnhancedCode,
                    [SmtpReplyCode] = @ReplyCode,
                    [ResponseTextPattern] = @Pattern,
                    [DeliveryFailureClassTypeId] = @FailureClass,
                    [RetryCount] = @RetryCount,
                    [InitialBackoffSeconds] = @Backoff,
                    [DeliveryFailureActionTypeId] = @Action,
                    [IsHardBounce] = @IsHardBounce,
                    [Priority] = @Priority,
                    [IsActive] = @IsActive,
                    [UpdatedByUserId] = @UserId,
                    [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id";

            var rows = await ExecuteAsync(query, BuildParameters(entity, includeId: true));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static SqlParameter[] BuildParameters(DeliveryFailureRule entity, bool includeId)
    {
        var parameters = new List<SqlParameter>
        {
            new("@ReasonName", entity.ReasonName),
            new("@EnhancedCode", Db(entity.EnhancedStatusCode)),
            new("@ReplyCode", Db(entity.SmtpReplyCode)),
            new("@Pattern", Db(entity.ResponseTextPattern)),
            new("@FailureClass", (byte)entity.FailureClass),
            new("@RetryCount", entity.RetryCount),
            new("@Backoff", entity.InitialBackoffSeconds),
            new("@Action", (byte)entity.Action),
            new("@IsHardBounce", entity.IsHardBounce),
            new("@Priority", entity.Priority),
            new("@IsActive", entity.IsActive),
            new("@UserId", Db(entity.UpdatedByUserId))
        };
        if (includeId)
            parameters.Add(new SqlParameter("@Id", entity.Id));
        return parameters.ToArray();
    }
}
