using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>Which sources the suppression list shows (mockup tab 12).</summary>
public enum SuppressionSourceGroup
{
    All,
    /// <summary>Opt-out page and opt-out by reply together.</summary>
    OptOuts,
    OptOutPage,
    Reply,
    HardBounce,
    Objection,
    Manual
}

/// <summary>Filters of the suppression list; every value is passed as a parameter.</summary>
public record SuppressionListFilter
{
    public SuppressionSourceGroup Source { get; init; } = SuppressionSourceGroup.All;
    public SuppressionKeyType? KeyType { get; init; }
    public int? CampaignId { get; init; }
    public DateOnly? FromDate { get; init; }
    public DateOnly? ToDate { get; init; }
    public string? Search { get; init; }
}

/// <summary>
/// One suppression entry with the prospect and campaign it came from. The suppression table stores
/// neither, so they are taken from the newest email to the address (or to any address at the domain),
/// real emails first. <see cref="ProspectId"/> is null for an entry added by hand with no email.
/// </summary>
public record SuppressionListRow
{
    public int Id { get; init; }
    public SuppressionKeyType KeyType { get; init; }
    public string KeyValue { get; init; } = string.Empty;
    public SuppressionSource Source { get; init; }
    public string? Reason { get; init; }
    public string? CreatedByUserId { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public int? ProspectId { get; init; }
    public string? ProspectName { get; init; }
    public byte? ProspectStatus { get; init; }
    public int? CampaignId { get; init; }
    public string? CampaignName { get; init; }

    /// <summary>Other prospects emailed at the same domain (domain entries only).</summary>
    public int OtherProspects { get; init; }

    /// <summary>Emails cancelled because of a suppression of this key.</summary>
    public int CancelledEmails { get; init; }
}

/// <summary>The four summary figures, for the whole business.</summary>
public record SuppressionSummary(int OptOutsPage, int OptOutsReply, int HardBounces, int Domains, int LastThirtyDays);

/// <summary>Opt-outs of one campaign's contacted prospects (real emails only).</summary>
public record CampaignOptOutStats(int OptOutsPage, int OptOutsReply, int Contacted)
{
    public int OptOuts => OptOutsPage + OptOutsReply;

    /// <summary>Percentage of contacted prospects who opted out, or null before anyone was contacted.</summary>
    public decimal? Rate => Contacted == 0 ? null : Math.Round(OptOuts * 100m / Contacted, 1);
}

/// <summary>
/// Read-only queries of the suppression list page (task 18.2) and the campaign opt-out figure.
/// Every query is scoped to one business. Address keys match the stored normalised recipient; domain
/// keys match exactly the part after the @ (never subdomains, R21.3). Writes stay in
/// <see cref="SuppressionRepository"/>.
/// </summary>
public class SuppressionListRepository : OutreachRepositoryBase<Suppression>
{
    public const int DefaultPageSize = 15;

    // The email the entry came from: the newest message to the key, real before dry-run, and the
    // filtered campaign first when one is chosen.
    private const string MatchedMessageApply = @"
        OUTER APPLY (
            SELECT TOP (1) [outreach].[OutreachMessage].[ProspectId], [outreach].[OutreachMessage].[ProspectCampaignId]
            FROM [outreach].[OutreachMessage]
            WHERE [outreach].[OutreachMessage].[BusinessId] = [outreach].[Suppression].[BusinessId]
              AND (([outreach].[Suppression].[SuppressionKeyTypeId] = 1
                    AND [outreach].[OutreachMessage].[RecipientAddress] = [outreach].[Suppression].[KeyValue])
                OR ([outreach].[Suppression].[SuppressionKeyTypeId] = 2
                    AND SUBSTRING([outreach].[OutreachMessage].[RecipientAddress],
                                  CHARINDEX(N'@', [outreach].[OutreachMessage].[RecipientAddress]) + 1, 320) = [outreach].[Suppression].[KeyValue]))
            ORDER BY CASE WHEN [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId THEN 0 ELSE 1 END,
                     [outreach].[OutreachMessage].[IsDryRun],
                     [outreach].[OutreachMessage].[Id] DESC
        ) AS MatchedMessage";

    private const string KeyMatchesMessage = @"
        (([outreach].[Suppression].[SuppressionKeyTypeId] = 1
          AND [outreach].[OutreachMessage].[RecipientAddress] = [outreach].[Suppression].[KeyValue])
      OR ([outreach].[Suppression].[SuppressionKeyTypeId] = 2
          AND SUBSTRING([outreach].[OutreachMessage].[RecipientAddress],
                        CHARINDEX(N'@', [outreach].[OutreachMessage].[RecipientAddress]) + 1, 320) = [outreach].[Suppression].[KeyValue]))";

    private const string FilterWhere = @"
        WHERE [outreach].[Suppression].[BusinessId] = @BusinessId
          AND (@SourceFrom IS NULL OR [outreach].[Suppression].[SuppressionSourceTypeId] BETWEEN @SourceFrom AND @SourceTo)
          AND (@KeyType IS NULL OR [outreach].[Suppression].[SuppressionKeyTypeId] = @KeyType)
          AND (@FromUtc IS NULL OR [outreach].[Suppression].[CreatedAtUtc] >= @FromUtc)
          AND (@ToUtc IS NULL OR [outreach].[Suppression].[CreatedAtUtc] < @ToUtc)
          AND (@Search IS NULL OR CHARINDEX(@Search, [outreach].[Suppression].[KeyValue]) > 0)
          AND (@CampaignId IS NULL OR EXISTS (
                SELECT 1 FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = [outreach].[Suppression].[BusinessId]
                  AND [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId
                  AND " + KeyMatchesMessage + "))";

    public SuppressionListRepository(DbContext context) : base(context) { }

    public async Task<(List<SuppressionListRow> Rows, int TotalCount)> GetPageAsync(int businessId, SuppressionListFilter filter,
        int page, int pageSize = DefaultPageSize)
    {
        try
        {
            var total = await ScalarAsync<int>("SELECT COUNT(*) FROM [outreach].[Suppression] " + FilterWhere, Parameters(businessId, filter));
            if (total == 0)
                return (new List<SuppressionListRow>(), 0);

            var totalPages = (int)Math.Ceiling((double)total / pageSize);
            page = Math.Clamp(page, 1, totalPages);

            var query = $@"
                SELECT [outreach].[Suppression].[Id], [outreach].[Suppression].[SuppressionKeyTypeId], [outreach].[Suppression].[KeyValue],
                       [outreach].[Suppression].[SuppressionSourceTypeId], [outreach].[Suppression].[Reason],
                       [outreach].[Suppression].[CreatedByUserId], [outreach].[Suppression].[CreatedAtUtc],
                       MatchedMessage.[ProspectId], [sales].[Prospect].[Name], [sales].[Prospect].[Status],
                       MatchedMessage.[ProspectCampaignId], [sales].[ProspectCampaign].[Name],
                       CASE WHEN [outreach].[Suppression].[SuppressionKeyTypeId] = 2 AND MatchedMessage.[ProspectId] IS NOT NULL THEN (
                           SELECT COUNT(DISTINCT [outreach].[OutreachMessage].[ProspectId])
                           FROM [outreach].[OutreachMessage]
                           WHERE [outreach].[OutreachMessage].[BusinessId] = [outreach].[Suppression].[BusinessId]
                             AND [outreach].[OutreachMessage].[ProspectId] <> MatchedMessage.[ProspectId]
                             AND {KeyMatchesMessage}) ELSE 0 END,
                       (SELECT COUNT(*)
                        FROM [outreach].[OutreachMessage]
                        WHERE [outreach].[OutreachMessage].[BusinessId] = [outreach].[Suppression].[BusinessId]
                          AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Cancelled
                          AND [outreach].[OutreachMessage].[StatusReason] LIKE N'Suppressed:%'
                          AND {KeyMatchesMessage})
                FROM [outreach].[Suppression]
                {MatchedMessageApply}
                LEFT JOIN [sales].[Prospect] ON [sales].[Prospect].[Id] = MatchedMessage.[ProspectId]
                LEFT JOIN [sales].[ProspectCampaign] ON [sales].[ProspectCampaign].[Id] = MatchedMessage.[ProspectCampaignId]
                {FilterWhere}
                ORDER BY [outreach].[Suppression].[CreatedAtUtc] DESC, [outreach].[Suppression].[Id] DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

            var parameters = Parameters(businessId, filter).ToList();
            parameters.Add(new SqlParameter("@Cancelled", (byte)OutreachMessageStatus.Cancelled));
            parameters.Add(new SqlParameter("@Offset", (page - 1) * pageSize));
            parameters.Add(new SqlParameter("@PageSize", pageSize));

            var rows = await ReadAsync(query, reader => new SuppressionListRow
            {
                Id = reader.GetInt32(0),
                KeyType = (SuppressionKeyType)reader.GetByte(1),
                KeyValue = reader.GetString(2),
                Source = (SuppressionSource)reader.GetByte(3),
                Reason = reader.IsDBNull(4) ? null : reader.GetString(4),
                CreatedByUserId = reader.IsDBNull(5) ? null : reader.GetString(5),
                CreatedAtUtc = reader.GetDateTime(6),
                ProspectId = reader.IsDBNull(7) ? null : reader.GetInt32(7),
                ProspectName = reader.IsDBNull(8) ? null : reader.GetString(8),
                ProspectStatus = reader.IsDBNull(9) ? null : Convert.ToByte(reader.GetValue(9)),
                CampaignId = reader.IsDBNull(10) ? null : reader.GetInt32(10),
                CampaignName = reader.IsDBNull(11) ? null : reader.GetString(11),
                OtherProspects = reader.GetInt32(12),
                CancelledEmails = reader.GetInt32(13)
            }, parameters.ToArray());

            return (rows, total);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The summary figures of the whole business (not filtered).</summary>
    public async Task<SuppressionSummary> GetSummaryAsync(int businessId, DateTime nowUtc)
    {
        try
        {
            const string query = @"
                SELECT
                    SUM(CASE WHEN [outreach].[Suppression].[SuppressionKeyTypeId] = 1 AND [outreach].[Suppression].[SuppressionSourceTypeId] = 1 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN [outreach].[Suppression].[SuppressionKeyTypeId] = 1 AND [outreach].[Suppression].[SuppressionSourceTypeId] = 2 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN [outreach].[Suppression].[SuppressionSourceTypeId] = 3 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN [outreach].[Suppression].[SuppressionKeyTypeId] = 2 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN [outreach].[Suppression].[CreatedAtUtc] >= @Since THEN 1 ELSE 0 END)
                FROM [outreach].[Suppression]
                WHERE [outreach].[Suppression].[BusinessId] = @BusinessId";

            var rows = await ReadAsync(query, reader => new SuppressionSummary(
                    reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                    reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                    reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                    reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                    reader.IsDBNull(4) ? 0 : reader.GetInt32(4)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Since", System.Data.SqlDbType.DateTime) { Value = nowUtc.AddDays(-30) });
            return rows.Count == 0 ? new SuppressionSummary(0, 0, 0, 0, 0) : rows[0];
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Opt-outs (page and reply, address entries) among the addresses this campaign emailed for real,
    /// and the prospects contacted (a real email accepted by the mail server). Dry runs never count.
    /// </summary>
    public async Task<CampaignOptOutStats> GetCampaignOptOutStatsAsync(int businessId, int campaignId)
    {
        try
        {
            const string query = @"
                SELECT
                    (SELECT COUNT(*)
                     FROM [outreach].[Suppression]
                     WHERE [outreach].[Suppression].[BusinessId] = @BusinessId
                       AND [outreach].[Suppression].[SuppressionKeyTypeId] = 1
                       AND [outreach].[Suppression].[SuppressionSourceTypeId] = 1
                       AND [outreach].[Suppression].[KeyValue] IN (
                           SELECT [outreach].[OutreachMessage].[RecipientAddress] FROM [outreach].[OutreachMessage]
                           WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                             AND [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId
                             AND [outreach].[OutreachMessage].[IsDryRun] = 0)),
                    (SELECT COUNT(*)
                     FROM [outreach].[Suppression]
                     WHERE [outreach].[Suppression].[BusinessId] = @BusinessId
                       AND [outreach].[Suppression].[SuppressionKeyTypeId] = 1
                       AND [outreach].[Suppression].[SuppressionSourceTypeId] = 2
                       AND [outreach].[Suppression].[KeyValue] IN (
                           SELECT [outreach].[OutreachMessage].[RecipientAddress] FROM [outreach].[OutreachMessage]
                           WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                             AND [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId
                             AND [outreach].[OutreachMessage].[IsDryRun] = 0)),
                    (SELECT COUNT(DISTINCT [outreach].[OutreachMessage].[ProspectId])
                     FROM [outreach].[OutreachMessage]
                     WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                       AND [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId
                       AND [outreach].[OutreachMessage].[IsDryRun] = 0
                       AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Accepted)";

            var rows = await ReadAsync(query, reader => new CampaignOptOutStats(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId),
                new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted));
            return rows.Count == 0 ? new CampaignOptOutStats(0, 0, 0) : rows[0];
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Campaigns that have at least one email, for the filter list.</summary>
    public async Task<List<EmailLogOption>> GetCampaignOptionsAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT DISTINCT [sales].[ProspectCampaign].[Id], [sales].[ProspectCampaign].[Name]
                FROM [outreach].[OutreachMessage]
                INNER JOIN [sales].[ProspectCampaign] ON [sales].[ProspectCampaign].[Id] = [outreach].[OutreachMessage].[ProspectCampaignId]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                ORDER BY [sales].[ProspectCampaign].[Name]";

            return await ReadAsync(query, reader => new EmailLogOption(reader.GetInt32(0), reader.GetString(1)),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static SqlParameter[] Parameters(int businessId, SuppressionListFilter filter)
    {
        // Source groups map to a contiguous range of source ids: 1 page, 2 reply, 3 bounce, 4 objection, 5 manual.
        (byte? from, byte? to) = filter.Source switch
        {
            SuppressionSourceGroup.OptOuts => ((byte)SuppressionSource.OptOutPage, (byte)SuppressionSource.Reply),
            SuppressionSourceGroup.OptOutPage => ((byte)SuppressionSource.OptOutPage, (byte)SuppressionSource.OptOutPage),
            SuppressionSourceGroup.Reply => ((byte)SuppressionSource.Reply, (byte)SuppressionSource.Reply),
            SuppressionSourceGroup.HardBounce => ((byte)SuppressionSource.HardBounce, (byte)SuppressionSource.HardBounce),
            SuppressionSourceGroup.Objection => ((byte)SuppressionSource.Objection, (byte)SuppressionSource.Objection),
            SuppressionSourceGroup.Manual => ((byte)SuppressionSource.Manual, (byte)SuppressionSource.Manual),
            _ => ((byte?)null, (byte?)null)
        };

        var search = string.IsNullOrWhiteSpace(filter.Search) ? null : filter.Search.Trim().ToLowerInvariant();
        DateTime? fromUtc = filter.FromDate?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        DateTime? toUtc = filter.ToDate?.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        return new[]
        {
            new SqlParameter("@BusinessId", businessId),
            new SqlParameter("@SourceFrom", System.Data.SqlDbType.TinyInt) { Value = from ?? (object)DBNull.Value },
            new SqlParameter("@SourceTo", System.Data.SqlDbType.TinyInt) { Value = to ?? (object)DBNull.Value },
            new SqlParameter("@KeyType", System.Data.SqlDbType.TinyInt) { Value = filter.KeyType.HasValue ? (byte)filter.KeyType.Value : (object)DBNull.Value },
            new SqlParameter("@CampaignId", System.Data.SqlDbType.Int) { Value = filter.CampaignId ?? (object)DBNull.Value },
            new SqlParameter("@FromUtc", System.Data.SqlDbType.DateTime) { Value = fromUtc ?? (object)DBNull.Value },
            new SqlParameter("@ToUtc", System.Data.SqlDbType.DateTime) { Value = toUtc ?? (object)DBNull.Value },
            new SqlParameter("@Search", System.Data.SqlDbType.NVarChar, 320) { Value = search ?? (object)DBNull.Value }
        };
    }
}
