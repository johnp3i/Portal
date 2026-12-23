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

    /// <summary>
    /// True when the business has an enabled assistant setting for the assistant type with
    /// <paramref name="assistantTypeKey"/> (R28). A missing setting row counts as disabled: the
    /// Cold Outreach assistant is opt-in, unlike the notification assistants.
    /// </summary>
    public async Task<bool> IsAssistantEnabledAsync(int businessId, string assistantTypeKey)
    {
        try
        {
            const string query = @"
                SELECT CASE WHEN EXISTS (
                    SELECT 1
                    FROM [notification].[BusinessAssistantSetting]
                    INNER JOIN [notification].[AssistantType]
                        ON [notification].[AssistantType].[Id] = [notification].[BusinessAssistantSetting].[AssistantTypeId]
                    WHERE [notification].[BusinessAssistantSetting].[BusinessId] = @BusinessId
                      AND [notification].[AssistantType].[Key] = @Key
                      AND [notification].[BusinessAssistantSetting].[IsEnabled] = 1) THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END";

            return await ScalarAsync<bool>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Key", assistantTypeKey));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The recipient override list and the owner flag of the assistant's setting, or null when the business has no row (R34.23).</summary>
    public async Task<(string? RecipientOverride, bool IsOwnerIncluded)?> GetAssistantRecipientSettingAsync(int businessId, string assistantTypeKey)
    {
        try
        {
            const string query = @"
                SELECT [notification].[BusinessAssistantSetting].[RecipientOverride], [notification].[BusinessAssistantSetting].[IsRecipientOwnerIncluded]
                FROM [notification].[BusinessAssistantSetting]
                INNER JOIN [notification].[AssistantType]
                    ON [notification].[AssistantType].[Id] = [notification].[BusinessAssistantSetting].[AssistantTypeId]
                WHERE [notification].[BusinessAssistantSetting].[BusinessId] = @BusinessId
                  AND [notification].[AssistantType].[Key] = @Key";

            var rows = await ReadAsync(query,
                reader => (RecipientOverride: reader.IsDBNull(0) ? null : reader.GetString(0), IsOwnerIncluded: reader.GetBoolean(1)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Key", assistantTypeKey));

            return rows.Count == 0 ? null : rows[0];
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Sets the business's assistant setting for <paramref name="assistantTypeKey"/>, creating the row
    /// with the column defaults when missing (R28). Returns false when the assistant type does not exist.
    /// </summary>
    public async Task<bool> SetAssistantEnabledAsync(int businessId, string assistantTypeKey, bool isEnabled)
    {
        try
        {
            const string query = @"
                DECLARE @AssistantTypeId INT = (
                    SELECT [notification].[AssistantType].[Id] FROM [notification].[AssistantType]
                    WHERE [notification].[AssistantType].[Key] = @Key);
                IF @AssistantTypeId IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END

                UPDATE [notification].[BusinessAssistantSetting] WITH (UPDLOCK, HOLDLOCK)
                SET [IsEnabled] = @IsEnabled
                WHERE [BusinessId] = @BusinessId AND [AssistantTypeId] = @AssistantTypeId;

                IF @@ROWCOUNT = 0
                    INSERT INTO [notification].[BusinessAssistantSetting] ([BusinessId], [AssistantTypeId], [IsEnabled])
                    VALUES (@BusinessId, @AssistantTypeId, @IsEnabled);

                SELECT CAST(1 AS BIT);";

            return await ScalarAsync<bool>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Key", assistantTypeKey),
                new SqlParameter("@IsEnabled", isEnabled));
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
