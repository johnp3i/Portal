using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[BusinessEnhancedModule] (Business_Grant, R1).
/// Enabling is refused by SQL until terms acceptance is recorded (and by a check constraint).
/// </summary>
public class BusinessEnhancedModuleRepository : OutreachRepositoryBase<BusinessEnhancedModule>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ModuleKey], [IsEnabled], [IsPlatformSmtpAllowed], [GrantedByUserId], [GrantedAtUtc],
        [TermsAcceptedAtUtc], [TermsAcceptedByUserId], [UpdatedAtUtc], [CreatedAtUtc]";

    public BusinessEnhancedModuleRepository(DbContext context) : base(context) { }

    public async Task<BusinessEnhancedModule?> GetAsync(int businessId, string moduleKey)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[BusinessEnhancedModule]
                WHERE [outreach].[BusinessEnhancedModule].[BusinessId] = @BusinessId
                  AND [outreach].[BusinessEnhancedModule].[ModuleKey] = @ModuleKey";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ModuleKey", moduleKey));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>All grants of a module across businesses, for the Super_Admin grant page.</summary>
    public async Task<List<BusinessEnhancedModule>> GetAllForModuleAsync(string moduleKey)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[BusinessEnhancedModule]
                WHERE [outreach].[BusinessEnhancedModule].[ModuleKey] = @ModuleKey
                ORDER BY [outreach].[BusinessEnhancedModule].[BusinessId]";

            return await QueryListAsync(query, new SqlParameter("@ModuleKey", moduleKey));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Business ids with an enabled grant; the dispatcher entry point (no tenant).</summary>
    public async Task<List<int>> GetEnabledBusinessIdsAsync(string moduleKey)
    {
        try
        {
            const string query = @"
                SELECT [outreach].[BusinessEnhancedModule].[BusinessId]
                FROM [outreach].[BusinessEnhancedModule]
                WHERE [outreach].[BusinessEnhancedModule].[ModuleKey] = @ModuleKey
                  AND [outreach].[BusinessEnhancedModule].[IsEnabled] = 1";

            return await ReadAsync(query, reader => reader.GetInt32(0), new SqlParameter("@ModuleKey", moduleKey));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Creates a disabled grant when none exists. Returns false when one already exists.</summary>
    public async Task<bool> InsertGrantAsync(int businessId, string moduleKey, string grantedByUserId)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[BusinessEnhancedModule]
                    ([BusinessId], [ModuleKey], [IsEnabled], [IsPlatformSmtpAllowed], [GrantedByUserId], [GrantedAtUtc])
                SELECT @BusinessId, @ModuleKey, 0, 0, @GrantedByUserId, GETUTCDATE()
                WHERE NOT EXISTS (
                    SELECT 1 FROM [outreach].[BusinessEnhancedModule] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [outreach].[BusinessEnhancedModule].[BusinessId] = @BusinessId
                      AND [outreach].[BusinessEnhancedModule].[ModuleKey] = @ModuleKey)";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ModuleKey", moduleKey),
                new SqlParameter("@GrantedByUserId", grantedByUserId));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Records terms acceptance (R1.10). Returns false when no grant exists.</summary>
    public async Task<bool> RecordTermsAcceptanceAsync(int businessId, string moduleKey, string acceptedByUserId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[BusinessEnhancedModule]
                SET [TermsAcceptedAtUtc] = GETUTCDATE(),
                    [TermsAcceptedByUserId] = @UserId,
                    [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ModuleKey] = @ModuleKey";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ModuleKey", moduleKey),
                new SqlParameter("@UserId", acceptedByUserId));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Enables or disables the grant. Enabling only succeeds when terms acceptance is recorded
    /// (R1.9); returns false when nothing changed for that reason or because no grant exists.
    /// </summary>
    public async Task<bool> SetEnabledAsync(int businessId, string moduleKey, bool isEnabled)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[BusinessEnhancedModule]
                SET [IsEnabled] = @IsEnabled,
                    [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ModuleKey] = @ModuleKey
                  AND (@IsEnabled = 0 OR ([TermsAcceptedAtUtc] IS NOT NULL AND [TermsAcceptedByUserId] IS NOT NULL))";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ModuleKey", moduleKey),
                new SqlParameter("@IsEnabled", isEnabled));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<bool> SetPlatformSmtpAllowedAsync(int businessId, string moduleKey, bool isAllowed)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[BusinessEnhancedModule]
                SET [IsPlatformSmtpAllowed] = @IsAllowed,
                    [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ModuleKey] = @ModuleKey";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ModuleKey", moduleKey),
                new SqlParameter("@IsAllowed", isAllowed));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
