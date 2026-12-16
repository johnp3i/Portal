using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>Status groups of the Email log filter (R35.4); Approved and Queued are one "waiting" group.</summary>
public enum EmailLogStatusGroup
{
    All,
    Draft,
    Waiting,
    Sending,
    Accepted,
    Failed,
    Unknown,
    Cancelled
}

/// <summary>Email log filters. Dates are UTC calendar days on the last change, both inclusive.</summary>
public record EmailLogFilter
{
    public int? CampaignId { get; init; }
    public EmailLogStatusGroup Status { get; init; } = EmailLogStatusGroup.All;
    public int? SenderAccountId { get; init; }
    public bool? IsDryRun { get; init; }
    public DateOnly? FromDate { get; init; }
    public DateOnly? ToDate { get; init; }
    public string? Search { get; init; }
}

/// <summary>One row of the Email log (R35.3). Never carries the body, the opt-out token or a password.</summary>
public record EmailLogRow(
    int MessageId,
    int ProspectId,
    string ProspectName,
    int CampaignId,
    string CampaignName,
    int? SenderAccountId,
    string? SenderFromAddress,
    string? SenderTimeZoneId,
    bool IsDryRun,
    byte MessageSequence,
    string RecipientAddress,
    int TestMailboxCount,
    string Subject,
    OutreachMessageStatus Status,
    string? StatusReason,
    DateTime LastChangeUtc);

public record EmailLogPage(List<EmailLogRow> Rows, int TotalCount);

public record EmailLogOption(int Id, string Name);

/// <summary>An Accepted message with its sender timezone, for the "accepted today" figures (sender local day).</summary>
public record EmailLogAccepted(bool IsDryRun, DateTime AcceptedAtUtc, string? SenderTimeZoneId);

/// <summary>
/// Read-only queries of the Email log (R35, design flow 15). Full table names, parameters only,
/// every query filtered on the business. The opt-out token and the password are never selected.
/// </summary>
public class EmailLogRepository : OutreachRepositoryBase<OutreachMessage>
{
    private const string LastChange = "COALESCE([outreach].[OutreachMessage].[UpdatedAtUtc], [outreach].[OutreachMessage].[CreatedAtUtc])";

    public EmailLogRepository(DbContext context) : base(context) { }

    public async Task<EmailLogPage> GetPageAsync(int businessId, EmailLogFilter filter, int page, int pageSize)
    {
        try
        {
            var where = new StringBuilder("[outreach].[OutreachMessage].[BusinessId] = @BusinessId");
            var parameters = new List<SqlParameter> { new("@BusinessId", businessId) };
            AddFilters(filter, where, parameters);

            var countQuery = $@"
                SELECT COUNT(*)
                FROM [outreach].[OutreachMessage]
                INNER JOIN [sales].[Prospect] ON [sales].[Prospect].[Id] = [outreach].[OutreachMessage].[ProspectId]
                WHERE {where}";
            var total = await ScalarAsync<int>(countQuery, Clone(parameters).ToArray());

            var pageQuery = $@"
                SELECT [outreach].[OutreachMessage].[Id], [outreach].[OutreachMessage].[ProspectId], [sales].[Prospect].[Name],
                       [outreach].[OutreachMessage].[ProspectCampaignId], [sales].[ProspectCampaign].[Name],
                       [outreach].[OutreachMessage].[SenderAccountId], [outreach].[SenderAccount].[FromAddress], [outreach].[SenderAccount].[TimeZoneId],
                       [outreach].[OutreachMessage].[IsDryRun], [outreach].[OutreachMessage].[MessageSequence],
                       [outreach].[OutreachMessage].[RecipientAddress],
                       (SELECT COUNT(*) FROM [outreach].[CampaignTestMailbox]
                        WHERE [outreach].[CampaignTestMailbox].[ProspectCampaignId] = [outreach].[OutreachMessage].[ProspectCampaignId]
                          AND [outreach].[CampaignTestMailbox].[BusinessId] = @BusinessId),
                       [outreach].[OutreachMessage].[Subject], [outreach].[OutreachMessage].[OutreachMessageStatusTypeId],
                       [outreach].[OutreachMessage].[StatusReason], {LastChange}
                FROM [outreach].[OutreachMessage]
                INNER JOIN [sales].[Prospect] ON [sales].[Prospect].[Id] = [outreach].[OutreachMessage].[ProspectId]
                INNER JOIN [sales].[ProspectCampaign] ON [sales].[ProspectCampaign].[Id] = [outreach].[OutreachMessage].[ProspectCampaignId]
                LEFT JOIN [outreach].[SenderAccount] ON [outreach].[SenderAccount].[Id] = [outreach].[OutreachMessage].[SenderAccountId]
                WHERE {where}
                ORDER BY {LastChange} DESC, [outreach].[OutreachMessage].[Id] DESC
                OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";

            var pageParameters = Clone(parameters);
            pageParameters.Add(new SqlParameter("@Skip", (Math.Max(page, 1) - 1) * pageSize));
            pageParameters.Add(new SqlParameter("@Take", pageSize));

            var rows = await ReadAsync(pageQuery, reader => new EmailLogRow(
                reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                reader.GetInt32(3), reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetBoolean(8), reader.GetByte(9), reader.GetString(10), reader.GetInt32(11),
                reader.GetString(12), (OutreachMessageStatus)reader.GetByte(13),
                reader.IsDBNull(14) ? null : reader.GetString(14), reader.GetDateTime(15)), pageParameters.ToArray());

            return new EmailLogPage(rows, total);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Campaigns and senders that have at least one message, for the filter lists.</summary>
    public async Task<(List<EmailLogOption> Campaigns, List<EmailLogOption> Senders)> GetFilterOptionsAsync(int businessId)
    {
        try
        {
            const string campaignQuery = @"
                SELECT DISTINCT [sales].[ProspectCampaign].[Id], [sales].[ProspectCampaign].[Name]
                FROM [outreach].[OutreachMessage]
                INNER JOIN [sales].[ProspectCampaign] ON [sales].[ProspectCampaign].[Id] = [outreach].[OutreachMessage].[ProspectCampaignId]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                ORDER BY [sales].[ProspectCampaign].[Name]";
            const string senderQuery = @"
                SELECT DISTINCT [outreach].[SenderAccount].[Id], [outreach].[SenderAccount].[FromAddress]
                FROM [outreach].[OutreachMessage]
                INNER JOIN [outreach].[SenderAccount] ON [outreach].[SenderAccount].[Id] = [outreach].[OutreachMessage].[SenderAccountId]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                ORDER BY [outreach].[SenderAccount].[FromAddress]";

            var campaigns = await ReadAsync(campaignQuery, reader => new EmailLogOption(reader.GetInt32(0), reader.GetString(1)),
                new SqlParameter("@BusinessId", businessId));
            var senders = await ReadAsync(senderQuery, reader => new EmailLogOption(reader.GetInt32(0), reader.GetString(1)),
                new SqlParameter("@BusinessId", businessId));
            return (campaigns, senders);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Approved plus Queued, and Failed plus Unknown counts (R35.6).</summary>
    public async Task<(int Waiting, int Problems)> GetOpenCountsAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT
                    SUM(CASE WHEN [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN (2, 3) THEN 1 ELSE 0 END),
                    SUM(CASE WHEN [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN (6, 7) THEN 1 ELSE 0 END)
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId";

            var rows = await ReadAsync(query, reader => (reader.IsDBNull(0) ? 0 : reader.GetInt32(0), reader.IsDBNull(1) ? 0 : reader.GetInt32(1)),
                new SqlParameter("@BusinessId", businessId));
            return rows.Count == 0 ? (0, 0) : rows[0];
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Messages accepted since <paramref name="sinceUtc"/>; the caller decides the sender local day.</summary>
    public async Task<List<EmailLogAccepted>> GetAcceptedSinceAsync(int businessId, DateTime sinceUtc)
    {
        try
        {
            const string query = @"
                SELECT [outreach].[OutreachMessage].[IsDryRun], [outreach].[OutreachMessage].[AcceptedAtUtc], [outreach].[SenderAccount].[TimeZoneId]
                FROM [outreach].[OutreachMessage]
                LEFT JOIN [outreach].[SenderAccount] ON [outreach].[SenderAccount].[Id] = [outreach].[OutreachMessage].[SenderAccountId]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = 5
                  AND [outreach].[OutreachMessage].[AcceptedAtUtc] >= @Since";

            return await ReadAsync(query, reader => new EmailLogAccepted(reader.GetBoolean(0), reader.GetDateTime(1), reader.IsDBNull(2) ? null : reader.GetString(2)),
                new SqlParameter("@BusinessId", businessId), DateTimeParam("@Since", sinceUtc));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static void AddFilters(EmailLogFilter filter, StringBuilder where, List<SqlParameter> parameters)
    {
        if (filter.CampaignId.HasValue)
        {
            where.Append(" AND [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId");
            parameters.Add(new SqlParameter("@CampaignId", filter.CampaignId.Value));
        }

        var statuses = StatusesOf(filter.Status);
        if (statuses.Length > 0)
        {
            // Fixed byte values from the enum, never user text.
            where.Append(" AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN (")
                 .Append(string.Join(", ", statuses.Select(status => (byte)status)))
                 .Append(')');
        }

        if (filter.SenderAccountId.HasValue)
        {
            where.Append(" AND [outreach].[OutreachMessage].[SenderAccountId] = @SenderAccountId");
            parameters.Add(new SqlParameter("@SenderAccountId", filter.SenderAccountId.Value));
        }

        if (filter.IsDryRun.HasValue)
        {
            where.Append(" AND [outreach].[OutreachMessage].[IsDryRun] = @IsDryRun");
            parameters.Add(new SqlParameter("@IsDryRun", filter.IsDryRun.Value));
        }

        if (filter.FromDate.HasValue)
        {
            where.Append($" AND {LastChange} >= @FromUtc");
            parameters.Add(DateTimeParam("@FromUtc", filter.FromDate.Value.ToDateTime(TimeOnly.MinValue)));
        }

        if (filter.ToDate.HasValue)
        {
            where.Append($" AND {LastChange} < @ToUtcExclusive");
            parameters.Add(DateTimeParam("@ToUtcExclusive", filter.ToDate.Value.AddDays(1).ToDateTime(TimeOnly.MinValue)));
        }

        var search = filter.Search?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            where.Append(" AND ([sales].[Prospect].[Name] LIKE @Search ESCAPE '\\' OR [outreach].[OutreachMessage].[RecipientAddress] LIKE @Search ESCAPE '\\')");
            parameters.Add(new SqlParameter("@Search", "%" + EscapeLike(search.Length > 100 ? search[..100] : search) + "%"));
        }
    }

    private static OutreachMessageStatus[] StatusesOf(EmailLogStatusGroup group) => group switch
    {
        EmailLogStatusGroup.Draft => new[] { OutreachMessageStatus.Draft },
        EmailLogStatusGroup.Waiting => new[] { OutreachMessageStatus.Approved, OutreachMessageStatus.Queued },
        EmailLogStatusGroup.Sending => new[] { OutreachMessageStatus.Sending },
        EmailLogStatusGroup.Accepted => new[] { OutreachMessageStatus.Accepted },
        EmailLogStatusGroup.Failed => new[] { OutreachMessageStatus.Failed },
        EmailLogStatusGroup.Unknown => new[] { OutreachMessageStatus.Unknown },
        EmailLogStatusGroup.Cancelled => new[] { OutreachMessageStatus.Cancelled },
        _ => Array.Empty<OutreachMessageStatus>()
    };

    /// <summary>Escapes the LIKE wildcards so a search is always literal.</summary>
    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");

    /// <summary>A SqlParameter can belong to one command only, so each query gets its own copies.</summary>
    private static List<SqlParameter> Clone(List<SqlParameter> parameters) =>
        parameters.Select(p => new SqlParameter(p.ParameterName, p.SqlDbType) { Value = p.Value }).ToList();
}
