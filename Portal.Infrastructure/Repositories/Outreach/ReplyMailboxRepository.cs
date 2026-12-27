using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[ReplyMailbox] (R34). Validation, encryption and auditing belong to
/// ReplyMailboxService; this class stores the ciphertext it is given.
/// </summary>
public class ReplyMailboxRepository : OutreachRepositoryBase<ReplyMailbox>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [SenderAccountId], [ReplyMailboxModeTypeId], [ImapHost], [ImapPort], [SmtpSecurityModeTypeId], [Username],
        [PasswordCipher], [ReplyAddress], [IsBounceAddress], [FolderName], [ReplyMailboxStatusTypeId], [ApprovedByUserId], [ApprovedAtUtc],
        [LastUidValidity], [LastProcessedUid], [LastReadAtUtc], [LastTestResult], [LastTestAtUtc], [ConsecutiveFailureCount], [LastError],
        [UpdatedAtUtc], [CreatedAtUtc]";

    public ReplyMailboxRepository(DbContext context) : base(context) { }

    public async Task<ReplyMailbox?> GetBySenderAsync(int businessId, int senderAccountId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[ReplyMailbox]
                WHERE [outreach].[ReplyMailbox].[BusinessId] = @BusinessId
                  AND [outreach].[ReplyMailbox].[SenderAccountId] = @SenderAccountId";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@SenderAccountId", senderAccountId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ReplyMailbox?> GetByIdAsync(int businessId, int id)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[ReplyMailbox]
                WHERE [outreach].[ReplyMailbox].[BusinessId] = @BusinessId
                  AND [outreach].[ReplyMailbox].[Id] = @Id";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Id", id));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<ReplyMailbox>> GetAllForBusinessAsync(int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[ReplyMailbox]
                WHERE [outreach].[ReplyMailbox].[BusinessId] = @BusinessId
                ORDER BY [outreach].[ReplyMailbox].[Id]";

            return await QueryListAsync(query, new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Approved mailboxes that read mail, across all businesses, for the inbox reader (R34.9).</summary>
    public async Task<List<ReplyMailbox>> GetApprovedReadingMailboxesUnfilteredAsync()
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[ReplyMailbox]
                WHERE [outreach].[ReplyMailbox].[ReplyMailboxStatusTypeId] = @Approved
                  AND [outreach].[ReplyMailbox].[ReplyMailboxModeTypeId] <> @None
                ORDER BY [outreach].[ReplyMailbox].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@Approved", (byte)ReplyMailboxStatus.Approved),
                // Boxed: the constant 0 would otherwise select the SqlDbType overload and lose the value.
                new SqlParameter("@None", (object)(byte)ReplyMailboxMode.None));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Creates the configuration in Pending approval and returns its id.</summary>
    public async Task<int> InsertAsync(ReplyMailbox entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[ReplyMailbox]
                    ([BusinessId], [SenderAccountId], [ReplyMailboxModeTypeId], [ImapHost], [ImapPort], [SmtpSecurityModeTypeId], [Username],
                     [PasswordCipher], [ReplyAddress], [IsBounceAddress], [FolderName], [ReplyMailboxStatusTypeId], [ConsecutiveFailureCount], [UpdatedAtUtc])
                VALUES
                    (@BusinessId, @SenderAccountId, @Mode, @ImapHost, @ImapPort, @SecurityMode, @Username,
                     @PasswordCipher, @ReplyAddress, @IsBounceAddress, @FolderName, @Pending, 0, GETUTCDATE());
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@SenderAccountId", entity.SenderAccountId),
                new SqlParameter("@Mode", (byte)entity.Mode),
                new SqlParameter("@ImapHost", Db(entity.ImapHost)),
                new SqlParameter("@ImapPort", Db(entity.ImapPort)),
                new SqlParameter("@SecurityMode", Db(entity.SecurityMode.HasValue ? (byte)entity.SecurityMode.Value : null)),
                new SqlParameter("@Username", Db(entity.Username)),
                new SqlParameter("@PasswordCipher", Db(entity.PasswordCipher)),
                new SqlParameter("@ReplyAddress", Db(entity.ReplyAddress)),
                new SqlParameter("@IsBounceAddress", entity.IsBounceAddress),
                new SqlParameter("@FolderName", entity.FolderName),
                new SqlParameter("@Pending", (byte)ReplyMailboxStatus.PendingApproval));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Saves the settings. A null <paramref name="newPasswordCipher"/> keeps the stored one. Every save
    /// goes back to Pending approval, clears the approval, the failure state and the reader's cursor
    /// (R34.7); UpdatedAtUtc moves, so an older test result no longer counts as "after the last change".
    /// </summary>
    public async Task<bool> UpdateSettingsAsync(ReplyMailbox entity, string? newPasswordCipher)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ReplyMailbox]
                SET [ReplyMailboxModeTypeId] = @Mode,
                    [ImapHost] = @ImapHost,
                    [ImapPort] = @ImapPort,
                    [SmtpSecurityModeTypeId] = @SecurityMode,
                    [Username] = @Username,
                    -- Only a Separate mailbox keeps its own secret; leaving that mode removes it.
                    [PasswordCipher] = CASE WHEN @Mode <> @SeparateMode THEN NULL
                                            WHEN @PasswordCipher IS NULL THEN [PasswordCipher]
                                            ELSE @PasswordCipher END,
                    [ReplyAddress] = @ReplyAddress,
                    [IsBounceAddress] = @IsBounceAddress,
                    [FolderName] = @FolderName,
                    [ReplyMailboxStatusTypeId] = @Pending,
                    [ApprovedByUserId] = NULL,
                    [ApprovedAtUtc] = NULL,
                    [LastUidValidity] = NULL,
                    [LastProcessedUid] = NULL,
                    [ConsecutiveFailureCount] = 0,
                    [LastError] = NULL,
                    [UpdatedAtUtc] = GETUTCDATE()
                WHERE [outreach].[ReplyMailbox].[Id] = @Id
                  AND [outreach].[ReplyMailbox].[BusinessId] = @BusinessId";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", entity.Id),
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@Mode", (byte)entity.Mode),
                new SqlParameter("@ImapHost", Db(entity.ImapHost)),
                new SqlParameter("@ImapPort", Db(entity.ImapPort)),
                new SqlParameter("@SecurityMode", Db(entity.SecurityMode.HasValue ? (byte)entity.SecurityMode.Value : null)),
                new SqlParameter("@Username", Db(entity.Username)),
                new SqlParameter("@PasswordCipher", Db(newPasswordCipher)),
                new SqlParameter("@ReplyAddress", Db(entity.ReplyAddress)),
                new SqlParameter("@IsBounceAddress", entity.IsBounceAddress),
                new SqlParameter("@FolderName", entity.FolderName),
                new SqlParameter("@Pending", (byte)ReplyMailboxStatus.PendingApproval),
                new SqlParameter("@SeparateMode", (byte)ReplyMailboxMode.Separate));

            return rows > 0;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Pending approval -> Approved, recording the approver. False when it was not pending.</summary>
    public async Task<bool> ApproveAsync(int businessId, int id, string approvedByUserId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ReplyMailbox]
                SET [ReplyMailboxStatusTypeId] = @Approved,
                    [ApprovedByUserId] = @UserId,
                    [ApprovedAtUtc] = GETUTCDATE(),
                    [ConsecutiveFailureCount] = 0,
                    [LastError] = NULL,
                    [UpdatedAtUtc] = [UpdatedAtUtc]
                WHERE [outreach].[ReplyMailbox].[Id] = @Id
                  AND [outreach].[ReplyMailbox].[BusinessId] = @BusinessId
                  AND [outreach].[ReplyMailbox].[ReplyMailboxStatusTypeId] = @Pending";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@UserId", approvedByUserId),
                new SqlParameter("@Approved", (byte)ReplyMailboxStatus.Approved),
                new SqlParameter("@Pending", (byte)ReplyMailboxStatus.PendingApproval));

            return rows > 0;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task RecordTestResultAsync(int businessId, int id, string result)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ReplyMailbox]
                SET [LastTestResult] = @Result, [LastTestAtUtc] = GETUTCDATE()
                WHERE [outreach].[ReplyMailbox].[Id] = @Id
                  AND [outreach].[ReplyMailbox].[BusinessId] = @BusinessId";

            await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Result", Truncate(result, 500)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sets Failing with a detail that contains no secrets. The approval stays on record.</summary>
    public async Task<bool> SetFailingAsync(int businessId, int id, string detail)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ReplyMailbox]
                SET [ReplyMailboxStatusTypeId] = @Failing, [LastError] = @Detail
                WHERE [outreach].[ReplyMailbox].[Id] = @Id
                  AND [outreach].[ReplyMailbox].[BusinessId] = @BusinessId
                  AND [outreach].[ReplyMailbox].[ReplyMailboxStatusTypeId] <> @Pending";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Detail", Truncate(detail, 500)),
                new SqlParameter("@Failing", (byte)ReplyMailboxStatus.Failing),
                new SqlParameter("@Pending", (byte)ReplyMailboxStatus.PendingApproval));

            return rows > 0;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Stores the reader's position: the UID validity of the folder and the highest UID processed (R34.9).</summary>
    public async Task SetCursorAsync(int businessId, int id, long uidValidity, long lastProcessedUid)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ReplyMailbox]
                SET [LastUidValidity] = @UidValidity, [LastProcessedUid] = @LastProcessedUid
                WHERE [outreach].[ReplyMailbox].[Id] = @Id
                  AND [outreach].[ReplyMailbox].[BusinessId] = @BusinessId";

            await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@UidValidity", uidValidity),
                new SqlParameter("@LastProcessedUid", lastProcessedUid));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>A poll that connected and read: stamps the time and clears the failure state.</summary>
    public async Task RecordReadSuccessAsync(int businessId, int id)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ReplyMailbox]
                SET [LastReadAtUtc] = GETUTCDATE(), [ConsecutiveFailureCount] = 0, [LastError] = NULL
                WHERE [outreach].[ReplyMailbox].[Id] = @Id
                  AND [outreach].[ReplyMailbox].[BusinessId] = @BusinessId";

            await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>A poll that could not connect or authenticate: counts it, keeps a safe detail, returns the new count.</summary>
    public async Task<int> RecordReadFailureAsync(int businessId, int id, string detail)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[ReplyMailbox]
                SET [ConsecutiveFailureCount] = [ConsecutiveFailureCount] + 1, [LastError] = @Detail
                WHERE [outreach].[ReplyMailbox].[Id] = @Id
                  AND [outreach].[ReplyMailbox].[BusinessId] = @BusinessId;
                SELECT [ConsecutiveFailureCount] FROM [outreach].[ReplyMailbox]
                WHERE [outreach].[ReplyMailbox].[Id] = @Id
                  AND [outreach].[ReplyMailbox].[BusinessId] = @BusinessId;";

            return await ScalarAsync<int>(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Detail", Truncate(detail, 500)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
