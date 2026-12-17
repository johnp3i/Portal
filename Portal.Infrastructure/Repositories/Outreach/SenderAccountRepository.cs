using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>Result of saving Sender_Account settings.</summary>
/// <param name="IsUpdated">False when the account does not exist for the business.</param>
/// <param name="IsApprovalReset">True when a connection field changed and the account went back to Pending approval (R2.14).</param>
public record SenderAccountUpdateResult(bool IsUpdated, bool IsApprovalReset);

/// <summary>
/// Raw-SQL repository for [outreach].[SenderAccount] (R2, R3, R13, R14, R17).
/// Validation, encryption and auditing belong to SenderAccountService; this class stores the
/// ciphertext it is given and never returns it outside the entity.
/// </summary>
public class SenderAccountRepository : OutreachRepositoryBase<SenderAccount>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [Host], [Port], [SmtpSecurityModeTypeId], [Username], [PasswordCipher], [FromAddress], [DisplayName],
        [ReplyToAddress], [DailyCap], [SendDaysMask], [SendWindowStartLocal], [SendWindowEndLocal], [TimeZoneId],
        [SenderAccountStatusTypeId], [PauseReason], [StatusDetail], [ConsecutiveFailureCount], [LastTestResult], [LastTestAtUtc],
        [IsLastTestPassed], [ApprovedByUserId], [ApprovedAtUtc], [Signature], [NextSendAtUtc], [LeaseOwner], [LeaseExpiresAtUtc],
        [UpdatedAtUtc], [CreatedAtUtc]";

    public SenderAccountRepository(DbContext context) : base(context) { }

    public async Task<SenderAccount?> GetByIdAsync(int id, int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[SenderAccount]
                WHERE [outreach].[SenderAccount].[Id] = @Id
                  AND [outreach].[SenderAccount].[BusinessId] = @BusinessId";

            return await QuerySingleAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<SenderAccount>> GetAllForBusinessAsync(int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[SenderAccount]
                WHERE [outreach].[SenderAccount].[BusinessId] = @BusinessId
                ORDER BY [outreach].[SenderAccount].[DisplayName], [outreach].[SenderAccount].[Id]";

            return await QueryListAsync(query, new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<SenderAccount>> GetByStatusAsync(int businessId, SenderAccountStatus status)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[SenderAccount]
                WHERE [outreach].[SenderAccount].[BusinessId] = @BusinessId
                  AND [outreach].[SenderAccount].[SenderAccountStatusTypeId] = @Status
                ORDER BY [outreach].[SenderAccount].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Status", (byte)status));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Active plus Pending approval accounts, for the per-business maximum (R2.12).</summary>
    public async Task<int> CountActiveOrPendingAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*)
                FROM [outreach].[SenderAccount]
                WHERE [outreach].[SenderAccount].[BusinessId] = @BusinessId
                  AND [outreach].[SenderAccount].[SenderAccountStatusTypeId] IN (@Pending, @Active)";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Pending", (byte)SenderAccountStatus.PendingApproval),
                new SqlParameter("@Active", (byte)SenderAccountStatus.Active));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Creates the account in Pending approval (R2.5) and returns its id.</summary>
    public async Task<int> InsertAsync(SenderAccount entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[SenderAccount]
                    ([BusinessId], [Host], [Port], [SmtpSecurityModeTypeId], [Username], [PasswordCipher], [FromAddress], [DisplayName],
                     [ReplyToAddress], [DailyCap], [SendDaysMask], [SendWindowStartLocal], [SendWindowEndLocal], [TimeZoneId],
                     [SenderAccountStatusTypeId], [ConsecutiveFailureCount], [Signature])
                VALUES
                    (@BusinessId, @Host, @Port, @SecurityMode, @Username, @PasswordCipher, @FromAddress, @DisplayName,
                     @ReplyToAddress, @DailyCap, @SendDaysMask, @SendWindowStartLocal, @SendWindowEndLocal, @TimeZoneId,
                     @Pending, 0, @Signature);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@Host", entity.Host),
                new SqlParameter("@Port", entity.Port),
                new SqlParameter("@SecurityMode", (byte)entity.SecurityMode),
                new SqlParameter("@Username", entity.Username),
                new SqlParameter("@PasswordCipher", Db(entity.PasswordCipher)),
                new SqlParameter("@FromAddress", entity.FromAddress),
                new SqlParameter("@DisplayName", entity.DisplayName),
                new SqlParameter("@ReplyToAddress", Db(entity.ReplyToAddress)),
                new SqlParameter("@DailyCap", entity.DailyCap),
                new SqlParameter("@SendDaysMask", entity.SendDaysMask),
                TimeParam("@SendWindowStartLocal", entity.SendWindowStartLocal),
                TimeParam("@SendWindowEndLocal", entity.SendWindowEndLocal),
                new SqlParameter("@TimeZoneId", entity.TimeZoneId),
                new SqlParameter("@Pending", (byte)SenderAccountStatus.PendingApproval),
                new SqlParameter("@Signature", Db(entity.Signature)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Saves the editable settings. A null <paramref name="newPasswordCipher"/> keeps the stored
    /// password (R3.3). A change of host, port, security mode, username, password or from address
    /// sets the account back to Pending approval and clears the approver (R2.14).
    /// </summary>
    public async Task<SenderAccountUpdateResult> UpdateSettingsAsync(SenderAccount entity, string? newPasswordCipher)
    {
        try
        {
            // The connection change is detected in C# against the stored row (ordinal comparison, so
            // any edit of host, username or from address re-approves) inside the same transaction.
            const string query = @"
                DECLARE @Result TABLE ([OldStatus] TINYINT, [NewStatus] TINYINT);

                UPDATE [outreach].[SenderAccount]
                SET [SenderAccountStatusTypeId] = CASE WHEN @IsConnectionChanged = 1 THEN @Pending ELSE [SenderAccountStatusTypeId] END,
                    [ApprovedByUserId] = CASE WHEN @IsConnectionChanged = 1 THEN NULL ELSE [ApprovedByUserId] END,
                    [ApprovedAtUtc] = CASE WHEN @IsConnectionChanged = 1 THEN NULL ELSE [ApprovedAtUtc] END,
                    -- R2.19: new connection settings must be tested again before the next approval.
                    [IsLastTestPassed] = CASE WHEN @IsConnectionChanged = 1 THEN 0 ELSE [IsLastTestPassed] END,
                    [LastTestResult] = CASE WHEN @IsConnectionChanged = 1 THEN NULL ELSE [LastTestResult] END,
                    [LastTestAtUtc] = CASE WHEN @IsConnectionChanged = 1 THEN NULL ELSE [LastTestAtUtc] END,
                    [Host] = @Host,
                    [Port] = @Port,
                    [SmtpSecurityModeTypeId] = @SecurityMode,
                    [Username] = @Username,
                    [PasswordCipher] = COALESCE(@PasswordCipher, [PasswordCipher]),
                    [FromAddress] = @FromAddress,
                    [DisplayName] = @DisplayName,
                    [ReplyToAddress] = @ReplyToAddress,
                    [DailyCap] = @DailyCap,
                    [SendDaysMask] = @SendDaysMask,
                    [SendWindowStartLocal] = @SendWindowStartLocal,
                    [SendWindowEndLocal] = @SendWindowEndLocal,
                    [TimeZoneId] = @TimeZoneId,
                    [Signature] = @Signature,
                    [UpdatedAtUtc] = GETUTCDATE()
                OUTPUT deleted.[SenderAccountStatusTypeId], inserted.[SenderAccountStatusTypeId] INTO @Result
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId;

                SELECT [OldStatus], [NewStatus] FROM @Result;";

            return await InTransactionAsync(async () =>
            {
                var isConnectionChanged = await IsConnectionChangedAsync(entity, newPasswordCipher);
                if (isConnectionChanged == null)
                    return new SenderAccountUpdateResult(false, false);

                var rows = await ReadAsync(query,
                    reader => (Old: reader.GetByte(0), New: reader.GetByte(1)),
                    new SqlParameter("@Id", entity.Id),
                    new SqlParameter("@BusinessId", entity.BusinessId),
                    new SqlParameter("@IsConnectionChanged", isConnectionChanged.Value),
                    new SqlParameter("@Pending", (byte)SenderAccountStatus.PendingApproval),
                    new SqlParameter("@Host", entity.Host),
                    new SqlParameter("@Port", entity.Port),
                    new SqlParameter("@SecurityMode", (byte)entity.SecurityMode),
                    new SqlParameter("@Username", entity.Username),
                    new SqlParameter("@PasswordCipher", Db(newPasswordCipher)),
                    new SqlParameter("@FromAddress", entity.FromAddress),
                    new SqlParameter("@DisplayName", entity.DisplayName),
                    new SqlParameter("@ReplyToAddress", Db(entity.ReplyToAddress)),
                    new SqlParameter("@DailyCap", entity.DailyCap),
                    new SqlParameter("@SendDaysMask", entity.SendDaysMask),
                    TimeParam("@SendWindowStartLocal", entity.SendWindowStartLocal),
                    TimeParam("@SendWindowEndLocal", entity.SendWindowEndLocal),
                    new SqlParameter("@TimeZoneId", entity.TimeZoneId),
                    new SqlParameter("@Signature", Db(entity.Signature)));

                if (rows.Count == 0)
                    return new SenderAccountUpdateResult(false, false);

                // A reset means an approved (Active, Paused or Failing) account fell back to Pending approval.
                var isReset = isConnectionChanged.Value && rows[0].Old != (byte)SenderAccountStatus.PendingApproval;
                return new SenderAccountUpdateResult(true, isReset);
            });
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Null when the account does not exist; otherwise whether a connection field changes.</summary>
    private async Task<bool?> IsConnectionChangedAsync(SenderAccount entity, string? newPasswordCipher)
    {
        var current = await GetByIdAsync(entity.Id, entity.BusinessId);
        if (current == null)
            return null;

        return newPasswordCipher != null
            || !string.Equals(current.Host, entity.Host, StringComparison.Ordinal)
            || current.Port != entity.Port
            || current.SecurityMode != entity.SecurityMode
            || !string.Equals(current.Username, entity.Username, StringComparison.Ordinal)
            || !string.Equals(current.FromAddress, entity.FromAddress, StringComparison.Ordinal);
    }

    /// <summary>Pending approval -> Active, recording the approver (R2.6).</summary>
    public async Task<bool> ApproveAsync(int id, int businessId, string approvedByUserId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [SenderAccountStatusTypeId] = @Active, [ApprovedByUserId] = @UserId, [ApprovedAtUtc] = GETUTCDATE(),
                    [PauseReason] = NULL, [StatusDetail] = NULL, [ConsecutiveFailureCount] = 0, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [SenderAccountStatusTypeId] = @Pending
                  AND [IsLastTestPassed] = 1";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@UserId", approvedByUserId),
                new SqlParameter("@Active", (byte)SenderAccountStatus.Active),
                new SqlParameter("@Pending", (byte)SenderAccountStatus.PendingApproval));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Active, Pending approval or Failing -> Paused with a reason (R17, R33.8).</summary>
    public async Task<bool> PauseAsync(int id, int businessId, string reason)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [SenderAccountStatusTypeId] = @Paused, [PauseReason] = @Reason, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [SenderAccountStatusTypeId] IN (@Pending, @Active, @Failing)";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Reason", reason),
                new SqlParameter("@Paused", (byte)SenderAccountStatus.Paused),
                new SqlParameter("@Pending", (byte)SenderAccountStatus.PendingApproval),
                new SqlParameter("@Active", (byte)SenderAccountStatus.Active),
                new SqlParameter("@Failing", (byte)SenderAccountStatus.Failing));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Changes only the Daily_Cap (R2.16, R14.11). Not a connection field, so the approval and the
    /// status stay as they are; the dispatcher reads the new value on its next cycle.
    /// </summary>
    public async Task<bool> UpdateDailyCapAsync(int id, int businessId, int dailyCap)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [DailyCap] = @DailyCap, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@DailyCap", dailyCap));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Paused or Failing -> Active, only for an approved account; resets the failure counter.
    /// The service requires and audits the 1 to 500 character reason (R17).
    /// </summary>
    public async Task<bool> ResumeAsync(int id, int businessId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [SenderAccountStatusTypeId] = @Active, [PauseReason] = NULL, [StatusDetail] = NULL,
                    [ConsecutiveFailureCount] = 0, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [SenderAccountStatusTypeId] IN (@Paused, @Failing)
                  AND [ApprovedByUserId] IS NOT NULL";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Active", (byte)SenderAccountStatus.Active),
                new SqlParameter("@Paused", (byte)SenderAccountStatus.Paused),
                new SqlParameter("@Failing", (byte)SenderAccountStatus.Failing));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sets Failing with a detail that contains no secrets (R3.10).</summary>
    public async Task<bool> SetFailingAsync(int id, int businessId, string detail)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [SenderAccountStatusTypeId] = @Failing, [StatusDetail] = @Detail, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [SenderAccountStatusTypeId] <> @Failing";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Detail", Truncate(detail, 500)),
                new SqlParameter("@Failing", (byte)SenderAccountStatus.Failing));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task RecordTestResultAsync(int id, int businessId, string result, bool isPassed)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [LastTestResult] = @Result, [LastTestAtUtc] = GETUTCDATE(), [IsLastTestPassed] = @IsPassed
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Result", Truncate(result, 500)),
                new SqlParameter("@IsPassed", isPassed));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Pending approval accounts of every business, oldest first, for the Super_Admin page.</summary>
    public async Task<List<SenderAccount>> GetPendingApprovalAllBusinessesAsync()
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[SenderAccount]
                WHERE [outreach].[SenderAccount].[SenderAccountStatusTypeId] = @Pending
                ORDER BY COALESCE([outreach].[SenderAccount].[UpdatedAtUtc], [outreach].[SenderAccount].[CreatedAtUtc]), [outreach].[SenderAccount].[Id]";

            return await QueryListAsync(query, new SqlParameter("@Pending", (byte)SenderAccountStatus.PendingApproval));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Number of sender accounts per business, for the grants list.</summary>
    public async Task<Dictionary<int, int>> CountByBusinessAsync()
    {
        try
        {
            const string query = @"
                SELECT [outreach].[SenderAccount].[BusinessId], COUNT(*)
                FROM [outreach].[SenderAccount]
                GROUP BY [outreach].[SenderAccount].[BusinessId]";

            var rows = await ReadAsync(query, reader => (BusinessId: reader.GetInt32(0), Count: reader.GetInt32(1)));
            return rows.ToDictionary(row => row.BusinessId, row => row.Count);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Increments the consecutive failure counter and returns the new value (R17.1).</summary>
    public async Task<int> IncrementFailureCountAsync(int id, int businessId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [ConsecutiveFailureCount] = [ConsecutiveFailureCount] + 1
                OUTPUT inserted.[ConsecutiveFailureCount]
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            return await ScalarAsync<int>(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task ResetFailureCountAsync(int id, int businessId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [ConsecutiveFailureCount] = 0
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [ConsecutiveFailureCount] <> 0";

            await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Acquires the per-account lease (design flow 3, step 4.1). Returns false when another
    /// instance holds an unexpired lease; the caller then skips the account silently (R13.8).
    /// </summary>
    public async Task<bool> TryAcquireLeaseAsync(int id, int businessId, string instance, DateTime nowUtc, DateTime leaseEndUtc)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [LeaseOwner] = @Instance, [LeaseExpiresAtUtc] = @LeaseEnd
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId
                  AND ([LeaseExpiresAtUtc] IS NULL OR [LeaseExpiresAtUtc] < @Now OR [LeaseOwner] = @Instance)";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Instance", instance),
                DateTimeParam("@Now", nowUtc),
                DateTimeParam("@LeaseEnd", leaseEndUtc));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task ReleaseLeaseAsync(int id, int businessId, string instance)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [LeaseOwner] = NULL, [LeaseExpiresAtUtc] = NULL
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [LeaseOwner] = @Instance";

            await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Instance", instance));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Persists the pacing for the next message (R14.7).</summary>
    public async Task SetNextSendAtAsync(int id, int businessId, DateTime nextSendAtUtc)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderAccount]
                SET [NextSendAtUtc] = @NextSendAt
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                DateTimeParam("@NextSendAt", nextSendAtUtc));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length > maxLength ? value[..maxLength] : value;
}
