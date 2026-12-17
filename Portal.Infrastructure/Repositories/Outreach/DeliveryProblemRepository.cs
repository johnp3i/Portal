using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>Filters of the Delivery problems list; every value is passed as a parameter.</summary>
public record DeliveryProblemFilter
{
    public int? CampaignId { get; init; }

    /// <summary>Failed, Unknown, or null for both.</summary>
    public OutreachMessageStatus? Status { get; init; }

    /// <summary>A rule reason name, <see cref="DeliveryProblemRepository.UnclassifiedReason"/>, or null for all.</summary>
    public string? Reason { get; init; }
}

/// <summary>One Failed or Unknown email with its reason and its last send attempt (R33.12).</summary>
public record DeliveryProblemRow
{
    public int MessageId { get; init; }
    public int ProspectId { get; init; }
    public string ProspectName { get; init; } = string.Empty;
    public string RecipientAddress { get; init; } = string.Empty;
    public bool IsDryRun { get; init; }
    public byte MessageSequence { get; init; }
    public int CampaignId { get; init; }
    public string CampaignName { get; init; } = string.Empty;
    public OutreachMessageStatus Status { get; init; }
    public string? StatusReason { get; init; }
    public UnknownResolution? UnknownResolution { get; init; }
    public int? RuleId { get; init; }
    public string? RuleName { get; init; }
    public DeliveryFailureClass? RuleClass { get; init; }
    public DeliveryFailureAction? RuleAction { get; init; }
    public int? ReplyCode { get; init; }
    public string? EnhancedCode { get; init; }
    public string? ResponseText { get; init; }
    public bool IsUnclassified { get; init; }
    public int AttemptCount { get; init; }
    public DateTime? LastAttemptAtUtc { get; init; }
    public SenderAccountStatus? SenderStatus { get; init; }
}

/// <summary>
/// Read-only queries of the Delivery problems page (task 18.1, R33.12): Failed and Unknown emails
/// of one business with the matched rule and the last send attempt. Actions (retry, correct address,
/// reconcile) stay in OutreachMessageService, the same code the prospect page uses.
/// </summary>
public class DeliveryProblemRepository : OutreachRepositoryBase<OutreachMessage>
{
    public const string UnclassifiedReason = "unclassified";
    public const int DefaultPageSize = 15;

    private const string FromAndWhere = @"
        FROM [outreach].[OutreachMessage]
        INNER JOIN [sales].[ProspectCampaign] ON [sales].[ProspectCampaign].[Id] = [outreach].[OutreachMessage].[ProspectCampaignId]
        INNER JOIN [sales].[Prospect] ON [sales].[Prospect].[Id] = [outreach].[OutreachMessage].[ProspectId]
        LEFT JOIN [outreach].[DeliveryFailureRule] ON [outreach].[DeliveryFailureRule].[Id] = [outreach].[OutreachMessage].[LastDeliveryFailureRuleId]
        LEFT JOIN [outreach].[SenderAccount] ON [outreach].[SenderAccount].[Id] = [outreach].[OutreachMessage].[SenderAccountId]
        OUTER APPLY (
            SELECT TOP (1) [outreach].[SendAttempt].[SmtpReplyCode], [outreach].[SendAttempt].[EnhancedStatusCode],
                   [outreach].[SendAttempt].[ResponseText], [outreach].[SendAttempt].[IsUnclassified], [outreach].[SendAttempt].[AttemptedAtUtc]
            FROM [outreach].[SendAttempt]
            WHERE [outreach].[SendAttempt].[OutreachMessageId] = [outreach].[OutreachMessage].[Id]
            ORDER BY [outreach].[SendAttempt].[AttemptNumber] DESC
        ) AS LastAttempt
        WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
          AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN (@Failed, @Unknown)
          AND (@Status IS NULL OR [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Status)
          AND (@CampaignId IS NULL OR [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId)
          AND (@Reason IS NULL
               OR (@Reason = N'unclassified' AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Failed
                   AND [outreach].[OutreachMessage].[LastDeliveryFailureRuleId] IS NULL)
               OR [outreach].[DeliveryFailureRule].[ReasonName] = @Reason)";

    public DeliveryProblemRepository(DbContext context) : base(context) { }

    public async Task<(List<DeliveryProblemRow> Rows, int TotalCount)> GetPageAsync(int businessId, DeliveryProblemFilter filter,
        int page, int pageSize = DefaultPageSize)
    {
        try
        {
            var total = await ScalarAsync<int>("SELECT COUNT(*) " + FromAndWhere, Parameters(businessId, filter));
            if (total == 0)
                return (new List<DeliveryProblemRow>(), 0);

            var totalPages = (int)Math.Ceiling((double)total / pageSize);
            page = Math.Clamp(page, 1, totalPages);

            var query = $@"
                SELECT [outreach].[OutreachMessage].[Id], [outreach].[OutreachMessage].[ProspectId], [sales].[Prospect].[Name],
                       [outreach].[OutreachMessage].[RecipientAddress], [outreach].[OutreachMessage].[IsDryRun],
                       [outreach].[OutreachMessage].[MessageSequence], [outreach].[OutreachMessage].[ProspectCampaignId],
                       [sales].[ProspectCampaign].[Name], [outreach].[OutreachMessage].[OutreachMessageStatusTypeId],
                       [outreach].[OutreachMessage].[StatusReason], [outreach].[OutreachMessage].[UnknownResolutionTypeId],
                       [outreach].[DeliveryFailureRule].[Id], [outreach].[DeliveryFailureRule].[ReasonName],
                       [outreach].[DeliveryFailureRule].[DeliveryFailureClassTypeId], [outreach].[DeliveryFailureRule].[DeliveryFailureActionTypeId],
                       LastAttempt.[SmtpReplyCode], LastAttempt.[EnhancedStatusCode], LastAttempt.[ResponseText], LastAttempt.[IsUnclassified],
                       [outreach].[OutreachMessage].[AttemptCount],
                       COALESCE(LastAttempt.[AttemptedAtUtc], [outreach].[OutreachMessage].[SendingStartedAtUtc]),
                       [outreach].[SenderAccount].[SenderAccountStatusTypeId]
                {FromAndWhere}
                ORDER BY COALESCE(LastAttempt.[AttemptedAtUtc], [outreach].[OutreachMessage].[UpdatedAtUtc], [outreach].[OutreachMessage].[CreatedAtUtc]) DESC,
                         [outreach].[OutreachMessage].[Id] DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

            var parameters = Parameters(businessId, filter).ToList();
            parameters.Add(new SqlParameter("@Offset", (page - 1) * pageSize));
            parameters.Add(new SqlParameter("@PageSize", pageSize));

            var rows = await ReadAsync(query, reader => new DeliveryProblemRow
            {
                MessageId = reader.GetInt32(0),
                ProspectId = reader.GetInt32(1),
                ProspectName = reader.GetString(2),
                RecipientAddress = reader.GetString(3),
                IsDryRun = reader.GetBoolean(4),
                MessageSequence = reader.GetByte(5),
                CampaignId = reader.GetInt32(6),
                CampaignName = reader.GetString(7),
                Status = (OutreachMessageStatus)reader.GetByte(8),
                StatusReason = reader.IsDBNull(9) ? null : reader.GetString(9),
                UnknownResolution = reader.IsDBNull(10) ? null : (UnknownResolution)reader.GetByte(10),
                RuleId = reader.IsDBNull(11) ? null : reader.GetInt32(11),
                RuleName = reader.IsDBNull(12) ? null : reader.GetString(12),
                RuleClass = reader.IsDBNull(13) ? null : (DeliveryFailureClass)reader.GetByte(13),
                RuleAction = reader.IsDBNull(14) ? null : (DeliveryFailureAction)reader.GetByte(14),
                ReplyCode = reader.IsDBNull(15) ? null : reader.GetInt32(15),
                EnhancedCode = reader.IsDBNull(16) ? null : reader.GetString(16),
                ResponseText = reader.IsDBNull(17) ? null : reader.GetString(17),
                IsUnclassified = !reader.IsDBNull(18) && reader.GetBoolean(18),
                AttemptCount = reader.GetInt32(19),
                LastAttemptAtUtc = reader.IsDBNull(20) ? null : reader.GetDateTime(20),
                SenderStatus = reader.IsDBNull(21) ? null : (SenderAccountStatus)reader.GetByte(21)
            }, parameters.ToArray());

            return (rows, total);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Failed and Unknown counts of the whole business, for the summary.</summary>
    public async Task<(int Failed, int Unknown)> GetCountsAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT
                    SUM(CASE WHEN [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Failed THEN 1 ELSE 0 END),
                    SUM(CASE WHEN [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Unknown THEN 1 ELSE 0 END)
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN (@Failed, @Unknown)";

            var rows = await ReadAsync(query, reader => (reader.IsDBNull(0) ? 0 : reader.GetInt32(0), reader.IsDBNull(1) ? 0 : reader.GetInt32(1)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Failed", (byte)OutreachMessageStatus.Failed),
                new SqlParameter("@Unknown", (byte)OutreachMessageStatus.Unknown));
            return rows[0];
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

    private static SqlParameter[] Parameters(int businessId, DeliveryProblemFilter filter) => new[]
    {
        new SqlParameter("@BusinessId", businessId),
        new SqlParameter("@Failed", (byte)OutreachMessageStatus.Failed),
        new SqlParameter("@Unknown", (byte)OutreachMessageStatus.Unknown),
        new SqlParameter("@Status", SqlDbType.TinyInt) { Value = filter.Status.HasValue ? (byte)filter.Status.Value : DBNull.Value },
        new SqlParameter("@CampaignId", SqlDbType.Int) { Value = filter.CampaignId ?? (object)DBNull.Value },
        new SqlParameter("@Reason", SqlDbType.NVarChar, 100) { Value = string.IsNullOrWhiteSpace(filter.Reason) ? DBNull.Value : filter.Reason.Trim() }
    };
}
