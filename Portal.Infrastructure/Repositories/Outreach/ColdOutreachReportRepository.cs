using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>The figures of one business-local day, given as a UTC range [FromUtc, ToUtc).</summary>
public record ColdOutreachDayFigures
{
    public int AcceptedReal { get; init; }
    public int AcceptedDryRun { get; init; }
    public int Failed { get; init; }
    public int Unknown { get; init; }
    public int PositiveReplies { get; init; }
    public int Questions { get; init; }
    public int NeutralReplies { get; init; }
    public int NegativeReplies { get; init; }
    public int OptOutsPage { get; init; }
    public int OptOutsReply { get; init; }
    public int HardBounces { get; init; }

    /// <summary>Any outcome recorded that day, of any type (including out-of-office and no response).</summary>
    public int OutcomesRecorded { get; init; }

    /// <summary>Any suppression entry added that day, of any source.</summary>
    public int NewSuppressions { get; init; }
}

/// <summary>Real emails since the start (R37.3).</summary>
public record ColdOutreachTotals(int Contacted, int RepliedProspects, int OptOuts, int HardBounces);

/// <summary>An open item for the "Needs your attention" list.</summary>
public record ColdOutreachAttentionRow(string Kind, string Name, string? Detail);

/// <summary>
/// Read-only queries of the Cold Outreach Daily Report (R37). Every query is scoped to one business;
/// nothing returns message bodies or secrets.
/// </summary>
public class ColdOutreachReportRepository : OutreachRepositoryBase<OutreachMessage>
{
    public const string AttentionCampaignPaused = "CampaignPaused";
    public const string AttentionSenderPaused = "SenderPaused";
    public const string AttentionUnknown = "Unknown";
    public const string AttentionReply = "Reply";

    public ColdOutreachReportRepository(DbContext context) : base(context) { }

    private const string OutcomeInDay = @"[outreach].[OutcomeRecord].[BusinessId] = @BusinessId
        AND [outreach].[OutcomeRecord].[RecordedAtUtc] >= @From AND [outreach].[OutcomeRecord].[RecordedAtUtc] < @To
        AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] <> @Rejected";

    public async Task<ColdOutreachDayFigures> GetDayFiguresAsync(int businessId, DateTime fromUtc, DateTime toUtc)
    {
        try
        {
            const string query = @"
                SELECT
                    (SELECT COUNT(*) FROM [outreach].[OutreachMessage]
                     WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId AND [outreach].[OutreachMessage].[IsDryRun] = 0
                       AND [outreach].[OutreachMessage].[AcceptedAtUtc] >= @From AND [outreach].[OutreachMessage].[AcceptedAtUtc] < @To),
                    (SELECT COUNT(*) FROM [outreach].[OutreachMessage]
                     WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId AND [outreach].[OutreachMessage].[IsDryRun] = 1
                       AND [outreach].[OutreachMessage].[AcceptedAtUtc] >= @From AND [outreach].[OutreachMessage].[AcceptedAtUtc] < @To),
                    (SELECT COUNT(*) FROM [outreach].[OutreachMessage]
                     WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Failed
                       AND [outreach].[OutreachMessage].[UpdatedAtUtc] >= @From AND [outreach].[OutreachMessage].[UpdatedAtUtc] < @To),
                    (SELECT COUNT(*) FROM [outreach].[OutreachMessage]
                     WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Unknown
                       AND [outreach].[OutreachMessage].[UpdatedAtUtc] >= @From AND [outreach].[OutreachMessage].[UpdatedAtUtc] < @To),
                    (SELECT COUNT(*) FROM [outreach].[OutcomeRecord] WHERE " + OutcomeInDay + @" AND [outreach].[OutcomeRecord].[OutcomeTypeId] = 1),
                    (SELECT COUNT(*) FROM [outreach].[OutcomeRecord] WHERE " + OutcomeInDay + @" AND [outreach].[OutcomeRecord].[OutcomeTypeId] = 2),
                    (SELECT COUNT(*) FROM [outreach].[OutcomeRecord] WHERE " + OutcomeInDay + @" AND [outreach].[OutcomeRecord].[OutcomeTypeId] = 3),
                    (SELECT COUNT(*) FROM [outreach].[OutcomeRecord] WHERE " + OutcomeInDay + @" AND [outreach].[OutcomeRecord].[OutcomeTypeId] = 4),
                    (SELECT COUNT(*) FROM [outreach].[OutcomeRecord] WHERE " + OutcomeInDay + @"),
                    (SELECT COUNT(*) FROM [outreach].[Suppression]
                     WHERE [outreach].[Suppression].[BusinessId] = @BusinessId AND [outreach].[Suppression].[SuppressionKeyTypeId] = 1
                       AND [outreach].[Suppression].[SuppressionSourceTypeId] = 1
                       AND [outreach].[Suppression].[CreatedAtUtc] >= @From AND [outreach].[Suppression].[CreatedAtUtc] < @To),
                    (SELECT COUNT(*) FROM [outreach].[Suppression]
                     WHERE [outreach].[Suppression].[BusinessId] = @BusinessId AND [outreach].[Suppression].[SuppressionKeyTypeId] = 1
                       AND [outreach].[Suppression].[SuppressionSourceTypeId] = 2
                       AND [outreach].[Suppression].[CreatedAtUtc] >= @From AND [outreach].[Suppression].[CreatedAtUtc] < @To),
                    (SELECT COUNT(*) FROM [outreach].[Suppression]
                     WHERE [outreach].[Suppression].[BusinessId] = @BusinessId AND [outreach].[Suppression].[SuppressionSourceTypeId] = 3
                       AND [outreach].[Suppression].[CreatedAtUtc] >= @From AND [outreach].[Suppression].[CreatedAtUtc] < @To),
                    (SELECT COUNT(*) FROM [outreach].[Suppression]
                     WHERE [outreach].[Suppression].[BusinessId] = @BusinessId
                       AND [outreach].[Suppression].[CreatedAtUtc] >= @From AND [outreach].[Suppression].[CreatedAtUtc] < @To)";

            var rows = await ReadAsync(query, reader => new ColdOutreachDayFigures
            {
                AcceptedReal = reader.GetInt32(0),
                AcceptedDryRun = reader.GetInt32(1),
                Failed = reader.GetInt32(2),
                Unknown = reader.GetInt32(3),
                PositiveReplies = reader.GetInt32(4),
                Questions = reader.GetInt32(5),
                NeutralReplies = reader.GetInt32(6),
                NegativeReplies = reader.GetInt32(7),
                OutcomesRecorded = reader.GetInt32(8),
                OptOutsPage = reader.GetInt32(9),
                OptOutsReply = reader.GetInt32(10),
                HardBounces = reader.GetInt32(11),
                NewSuppressions = reader.GetInt32(12)
            },
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@From", SqlDbType.DateTime) { Value = fromUtc },
                new SqlParameter("@To", SqlDbType.DateTime) { Value = toUtc },
                new SqlParameter("@Failed", (byte)OutreachMessageStatus.Failed),
                new SqlParameter("@Unknown", (byte)OutreachMessageStatus.Unknown),
                new SqlParameter("@Rejected", (byte)OutcomeReviewStatus.Rejected));
            return rows[0];
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Real emails since the start: contacted prospects, prospects who replied, opt-outs and hard bounces among the emailed addresses.</summary>
    public async Task<ColdOutreachTotals> GetTotalsAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT
                    (SELECT COUNT(DISTINCT [outreach].[OutreachMessage].[ProspectId]) FROM [outreach].[OutreachMessage]
                     WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId AND [outreach].[OutreachMessage].[IsDryRun] = 0
                       AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Accepted),
                    (SELECT COUNT(DISTINCT [outreach].[OutcomeRecord].[ProspectId]) FROM [outreach].[OutcomeRecord]
                     WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId AND [outreach].[OutcomeRecord].[OutcomeTypeId] IN (1, 2, 3)
                       AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] <> @Rejected),
                    (SELECT COUNT(*) FROM [outreach].[Suppression]
                     WHERE [outreach].[Suppression].[BusinessId] = @BusinessId AND [outreach].[Suppression].[SuppressionKeyTypeId] = 1
                       AND [outreach].[Suppression].[SuppressionSourceTypeId] IN (1, 2)
                       AND [outreach].[Suppression].[KeyValue] IN (
                           SELECT [outreach].[OutreachMessage].[RecipientAddress] FROM [outreach].[OutreachMessage]
                           WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId AND [outreach].[OutreachMessage].[IsDryRun] = 0
                             AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Accepted)),
                    (SELECT COUNT(*) FROM [outreach].[Suppression]
                     WHERE [outreach].[Suppression].[BusinessId] = @BusinessId AND [outreach].[Suppression].[SuppressionSourceTypeId] = 3
                       AND [outreach].[Suppression].[KeyValue] IN (
                           SELECT [outreach].[OutreachMessage].[RecipientAddress] FROM [outreach].[OutreachMessage]
                           WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId AND [outreach].[OutreachMessage].[IsDryRun] = 0
                             AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN (@Accepted, @Failed)))";

            var rows = await ReadAsync(query, reader => new ColdOutreachTotals(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted),
                new SqlParameter("@Failed", (byte)OutreachMessageStatus.Failed),
                new SqlParameter("@Rejected", (byte)OutcomeReviewStatus.Rejected));
            return rows[0];
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Open items: paused email campaigns, paused or failing senders, Unknown emails (grouped by
    /// campaign), and positive replies and questions recorded in [fromUtc, toUtc).
    /// </summary>
    public async Task<List<ColdOutreachAttentionRow>> GetAttentionAsync(int businessId, DateTime fromUtc, DateTime toUtc)
    {
        try
        {
            const string query = @"
                SELECT N'CampaignPaused', [sales].[ProspectCampaign].[Name], CAST(NULL AS NVARCHAR(500))
                FROM [sales].[ProspectCampaign]
                WHERE [sales].[ProspectCampaign].[BusinessId] = @BusinessId
                  AND [sales].[ProspectCampaign].[OutreachChannelTypeId] = 2
                  AND [sales].[ProspectCampaign].[IsOutreachPaused] = 1
                  AND [sales].[ProspectCampaign].[Status] <> 3
                UNION ALL
                SELECT N'SenderPaused', [outreach].[SenderAccount].[FromAddress],
                       COALESCE([outreach].[SenderAccount].[PauseReason], [outreach].[SenderAccount].[StatusDetail])
                FROM [outreach].[SenderAccount]
                WHERE [outreach].[SenderAccount].[BusinessId] = @BusinessId
                  AND [outreach].[SenderAccount].[SenderAccountStatusTypeId] IN (3, 4)
                UNION ALL
                SELECT N'Unknown', [sales].[ProspectCampaign].[Name], CAST(COUNT(*) AS NVARCHAR(500))
                FROM [outreach].[OutreachMessage]
                INNER JOIN [sales].[ProspectCampaign] ON [sales].[ProspectCampaign].[Id] = [outreach].[OutreachMessage].[ProspectCampaignId]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Unknown
                GROUP BY [sales].[ProspectCampaign].[Name]
                UNION ALL
                SELECT N'Reply', [sales].[Prospect].[Name],
                       CASE [outreach].[OutcomeRecord].[OutcomeTypeId] WHEN 1 THEN N'Positive reply' ELSE N'Question' END
                FROM [outreach].[OutcomeRecord]
                INNER JOIN [sales].[Prospect] ON [sales].[Prospect].[Id] = [outreach].[OutcomeRecord].[ProspectId]
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[OutcomeTypeId] IN (1, 2)
                  AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] <> @Rejected
                  AND [outreach].[OutcomeRecord].[RecordedAtUtc] >= @From AND [outreach].[OutcomeRecord].[RecordedAtUtc] < @To";

            return await ReadAsync(query, reader => new ColdOutreachAttentionRow(
                    reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@From", SqlDbType.DateTime) { Value = fromUtc },
                new SqlParameter("@To", SqlDbType.DateTime) { Value = toUtc },
                new SqlParameter("@Unknown", (byte)OutreachMessageStatus.Unknown),
                new SqlParameter("@Rejected", (byte)OutcomeReviewStatus.Rejected));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Approved and Queued emails now, real and dry run (R37.4).</summary>
    public async Task<int> GetWaitingCountAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*) FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN (@Approved, @Queued)";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Approved", (byte)OutreachMessageStatus.Approved),
                new SqlParameter("@Queued", (byte)OutreachMessageStatus.Queued));
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
