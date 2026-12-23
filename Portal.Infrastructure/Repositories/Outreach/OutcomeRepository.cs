using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>One automatic outcome waiting for review, with what the review page shows (mockup tab 9).</summary>
public record PendingOutcomeRow(int OutcomeId, int ProspectId, string ProspectName, string? ProspectEmail, OutcomeType Type,
    string? RuleReason, string? Evidence, InboundMatchKind MatchKind, bool IsSuppressed, DateTime RecordedAtUtc);

/// <summary>A reply the reader found: certain by Message-ID, or uncertain by address or domain.</summary>
public record ReplyReceivedRow(int ProspectId, string ProspectName, bool IsCertain, DateTime ReceivedAtUtc);

/// <summary>A Pending outcome as the digest and the reminder see it.</summary>
public record PendingOutcomeNotice(int OutcomeId, string ProspectName, OutcomeType Type, DateTime RecordedAtUtc, DateTime? LastReminderAtUtc);

/// <summary>
/// Raw-SQL repository for [outreach].[OutcomeRecord] (R22; review columns used in phase D, R34).
/// </summary>
public class OutcomeRepository : OutreachRepositoryBase<OutcomeRecord>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ProspectId], [ProspectCampaignId], [OutreachMessageId], [OutcomeTypeId], [DeliveryFailureRuleId],
        [Note], [RecordedByUserId], [RecordedAtUtc], [IsAutoRecorded], [OutcomeReviewStatusTypeId], [ReviewedByUserId], [ReviewedAtUtc],
        [ReviewReason], [InboundMessageId], [LastReminderAtUtc], [CreatedAtUtc]";

    public OutcomeRepository(DbContext context) : base(context) { }

    public async Task<int> InsertAsync(OutcomeRecord entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[OutcomeRecord]
                    ([BusinessId], [ProspectId], [ProspectCampaignId], [OutreachMessageId], [OutcomeTypeId], [DeliveryFailureRuleId],
                     [Note], [RecordedByUserId], [RecordedAtUtc], [IsAutoRecorded], [OutcomeReviewStatusTypeId], [InboundMessageId])
                VALUES
                    (@BusinessId, @ProspectId, @CampaignId, @MessageId, @OutcomeType, @RuleId,
                     @Note, @RecordedByUserId, GETUTCDATE(), @IsAutoRecorded, @ReviewStatus, @InboundMessageId);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@ProspectId", entity.ProspectId),
                new SqlParameter("@CampaignId", entity.ProspectCampaignId),
                new SqlParameter("@MessageId", Db(entity.OutreachMessageId)),
                new SqlParameter("@OutcomeType", (byte)entity.OutcomeType),
                new SqlParameter("@RuleId", Db(entity.DeliveryFailureRuleId)),
                new SqlParameter("@Note", Db(entity.Note)),
                new SqlParameter("@RecordedByUserId", Db(entity.RecordedByUserId)),
                new SqlParameter("@IsAutoRecorded", entity.IsAutoRecorded),
                new SqlParameter("@ReviewStatus", (byte)entity.ReviewStatus),
                new SqlParameter("@InboundMessageId", Db(entity.InboundMessageId)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<OutcomeRecord?> GetByIdAsync(int id, int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutcomeRecord]
                WHERE [outreach].[OutcomeRecord].[Id] = @Id
                  AND [outreach].[OutcomeRecord].[BusinessId] = @BusinessId";

            return await QuerySingleAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<OutcomeRecord>> GetForProspectAsync(int businessId, int prospectId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutcomeRecord]
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[ProspectId] = @ProspectId
                ORDER BY [outreach].[OutcomeRecord].[RecordedAtUtc] DESC, [outreach].[OutcomeRecord].[Id] DESC";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<OutcomeRecord>> GetForCampaignAsync(int businessId, int campaignId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutcomeRecord]
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[ProspectCampaignId] = @CampaignId
                ORDER BY [outreach].[OutcomeRecord].[RecordedAtUtc] DESC, [outreach].[OutcomeRecord].[Id] DESC";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ outcome review (phase D, R34.19 to R34.24)

    public async Task<int> CountPendingAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*) FROM [outreach].[OutcomeRecord]
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] = @Pending";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Pending", (byte)OutcomeReviewStatus.Pending));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<DateTime?> GetOldestPendingAtUtcAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT MIN([outreach].[OutcomeRecord].[RecordedAtUtc]) FROM [outreach].[OutcomeRecord]
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] = @Pending";

            return await ScalarAsync<DateTime?>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Pending", (byte)OutcomeReviewStatus.Pending));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Pending automatic outcomes, oldest first, with what the review page shows. Offset and take are integers.</summary>
    public async Task<List<PendingOutcomeRow>> GetPendingPageAsync(int businessId, int offset, int take)
    {
        try
        {
            const string query = @"
                SELECT [outreach].[OutcomeRecord].[Id], [outreach].[OutcomeRecord].[ProspectId], [sales].[Prospect].[Name],
                       [sales].[Prospect].[Email], [outreach].[OutcomeRecord].[OutcomeTypeId],
                       [outreach].[DeliveryFailureRule].[ReasonName], [outreach].[InboundMessage].[Evidence],
                       [outreach].[InboundMessage].[InboundMatchKindTypeId],
                       CASE WHEN EXISTS (SELECT 1 FROM [outreach].[Suppression]
                                         WHERE [outreach].[Suppression].[OutcomeRecordId] = [outreach].[OutcomeRecord].[Id])
                            THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END,
                       [outreach].[OutcomeRecord].[RecordedAtUtc]
                FROM [outreach].[OutcomeRecord]
                INNER JOIN [sales].[Prospect] ON [sales].[Prospect].[Id] = [outreach].[OutcomeRecord].[ProspectId]
                LEFT JOIN [outreach].[DeliveryFailureRule] ON [outreach].[DeliveryFailureRule].[Id] = [outreach].[OutcomeRecord].[DeliveryFailureRuleId]
                LEFT JOIN [outreach].[InboundMessage] ON [outreach].[InboundMessage].[Id] = [outreach].[OutcomeRecord].[InboundMessageId]
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] = @Pending
                ORDER BY [outreach].[OutcomeRecord].[RecordedAtUtc], [outreach].[OutcomeRecord].[Id]
                OFFSET @Offset ROWS FETCH NEXT @Take ROWS ONLY";

            return await ReadAsync(query, reader => new PendingOutcomeRow(
                    reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                    (OutcomeType)reader.GetByte(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? InboundMatchKind.None : (InboundMatchKind)reader.GetByte(7), reader.GetBoolean(8), reader.GetDateTime(9)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Pending", (byte)OutcomeReviewStatus.Pending),
                new SqlParameter("@Offset", offset),
                new SqlParameter("@Take", take));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// The replies the reader found, newest first: certain ones (the email carries the reply flag) and uncertain ones
    /// (same address or domain, no Message-ID), so the Operator can decide the outcome by hand (R34.15).
    /// </summary>
    public async Task<List<ReplyReceivedRow>> GetRepliesReceivedAsync(int businessId, int take)
    {
        try
        {
            const string query = @"
                SELECT TOP (@Take) ProspectId, ProspectName, IsCertain, ReceivedAtUtc FROM (
                    SELECT [outreach].[OutreachMessage].[ProspectId] AS ProspectId, [sales].[Prospect].[Name] AS ProspectName,
                           CAST(1 AS BIT) AS IsCertain, [outreach].[OutreachMessage].[ReplyReceivedAtUtc] AS ReceivedAtUtc
                    FROM [outreach].[OutreachMessage]
                    INNER JOIN [sales].[Prospect] ON [sales].[Prospect].[Id] = [outreach].[OutreachMessage].[ProspectId]
                    WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                      AND [outreach].[OutreachMessage].[IsReplyReceived] = 1
                      AND [outreach].[OutreachMessage].[IsDryRun] = 0
                    UNION ALL
                    SELECT [outreach].[OutreachMessage].[ProspectId], [sales].[Prospect].[Name],
                           CAST(0 AS BIT), [outreach].[InboundMessage].[ReceivedAtUtc]
                    FROM [outreach].[InboundMessage]
                    INNER JOIN [outreach].[OutreachMessage] ON [outreach].[OutreachMessage].[Id] = [outreach].[InboundMessage].[OutreachMessageId]
                    INNER JOIN [sales].[Prospect] ON [sales].[Prospect].[Id] = [outreach].[OutreachMessage].[ProspectId]
                    WHERE [outreach].[InboundMessage].[BusinessId] = @BusinessId
                      AND [outreach].[InboundMessage].[InboundMatchKindTypeId] = @AddressOrDomain
                      AND [outreach].[OutreachMessage].[IsDryRun] = 0
                ) AS Replies
                ORDER BY ReceivedAtUtc DESC";

            return await ReadAsync(query, reader => new ReplyReceivedRow(
                    reader.GetInt32(0), reader.GetString(1), reader.GetBoolean(2), reader.GetDateTime(3)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Take", take),
                new SqlParameter("@AddressOrDomain", (byte)InboundMatchKind.AddressOrDomain));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<int>> GetBusinessIdsWithPendingAsync()
    {
        try
        {
            const string query = @"
                SELECT DISTINCT [outreach].[OutcomeRecord].[BusinessId] FROM [outreach].[OutcomeRecord]
                WHERE [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] = @Pending";

            return await ReadAsync(query, reader => reader.GetInt32(0),
                new SqlParameter("@Pending", (byte)OutcomeReviewStatus.Pending));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Every Pending automatic outcome of the business, for the digest and the reminder.</summary>
    public async Task<List<PendingOutcomeNotice>> GetPendingNoticesAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT [outreach].[OutcomeRecord].[Id], [sales].[Prospect].[Name], [outreach].[OutcomeRecord].[OutcomeTypeId],
                       [outreach].[OutcomeRecord].[RecordedAtUtc], [outreach].[OutcomeRecord].[LastReminderAtUtc]
                FROM [outreach].[OutcomeRecord]
                INNER JOIN [sales].[Prospect] ON [sales].[Prospect].[Id] = [outreach].[OutcomeRecord].[ProspectId]
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] = @Pending
                ORDER BY [outreach].[OutcomeRecord].[RecordedAtUtc], [outreach].[OutcomeRecord].[Id]";

            return await ReadAsync(query, reader => new PendingOutcomeNotice(
                    reader.GetInt32(0), reader.GetString(1), (OutcomeType)reader.GetByte(2), reader.GetDateTime(3),
                    reader.IsDBNull(4) ? null : reader.GetDateTime(4)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Pending", (byte)OutcomeReviewStatus.Pending));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Stamps the notification time on Pending outcomes (the ids are integers, so they are written into the statement).</summary>
    public async Task MarkNotifiedAsync(int businessId, IReadOnlyCollection<int> outcomeIds)
    {
        try
        {
            if (outcomeIds.Count == 0)
                return;

            var idList = string.Join(",", outcomeIds.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            var query = $@"
                UPDATE [outreach].[OutcomeRecord]
                SET [LastReminderAtUtc] = GETUTCDATE()
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] = @Pending
                  AND [outreach].[OutcomeRecord].[Id] IN ({idList})";

            await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Pending", (byte)OutcomeReviewStatus.Pending));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Confirms or rejects a Pending automatic outcome (phase D, R34). Returns false when it was not Pending.</summary>
    public async Task<bool> SetReviewAsync(int id, int businessId, OutcomeReviewStatus reviewStatus, string reviewedByUserId, string? reviewReason)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutcomeRecord]
                SET [OutcomeReviewStatusTypeId] = @ReviewStatus, [ReviewedByUserId] = @UserId, [ReviewedAtUtc] = GETUTCDATE(),
                    [ReviewReason] = @Reason
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [OutcomeReviewStatusTypeId] = @Pending";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ReviewStatus", (byte)reviewStatus),
                new SqlParameter("@UserId", reviewedByUserId),
                new SqlParameter("@Reason", Db(reviewReason)),
                new SqlParameter("@Pending", (byte)OutcomeReviewStatus.Pending));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
