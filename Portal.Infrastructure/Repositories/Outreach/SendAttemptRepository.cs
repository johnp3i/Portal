using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Append-only repository for [outreach].[SendAttempt] (R33.1): insert and select only. Response
/// text arrives already redacted; it is truncated here to the column limit.
/// </summary>
public class SendAttemptRepository : OutreachRepositoryBase<SendAttempt>
{
    public const string SelectColumnsQualified = @"
        [outreach].[SendAttempt].[Id], [outreach].[SendAttempt].[OutreachMessageId], [outreach].[SendAttempt].[AttemptNumber],
        [outreach].[SendAttempt].[AttemptedAtUtc], [outreach].[SendAttempt].[SendStepTypeId], [outreach].[SendAttempt].[SmtpReplyCode],
        [outreach].[SendAttempt].[EnhancedStatusCode], [outreach].[SendAttempt].[ResponseText],
        [outreach].[SendAttempt].[DeliveryFailureRuleId], [outreach].[SendAttempt].[IsUnclassified],
        [outreach].[SendAttempt].[SendDecisionTypeId], [outreach].[SendAttempt].[CreatedAtUtc]";

    public SendAttemptRepository(DbContext context) : base(context) { }

    public async Task<int> InsertAsync(SendAttempt entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[SendAttempt]
                    ([OutreachMessageId], [AttemptNumber], [AttemptedAtUtc], [SendStepTypeId], [SmtpReplyCode], [EnhancedStatusCode],
                     [ResponseText], [DeliveryFailureRuleId], [IsUnclassified], [SendDecisionTypeId])
                VALUES
                    (@MessageId, @AttemptNumber, @AttemptedAt, @Step, @ReplyCode, @EnhancedCode,
                     @ResponseText, @RuleId, @IsUnclassified, @Decision);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            var responseText = entity.ResponseText is { Length: > 500 } ? entity.ResponseText[..500] : entity.ResponseText;

            return await ScalarAsync<int>(query,
                new SqlParameter("@MessageId", entity.OutreachMessageId),
                new SqlParameter("@AttemptNumber", entity.AttemptNumber),
                DateTimeParam("@AttemptedAt", entity.AttemptedAtUtc),
                new SqlParameter("@Step", (byte)entity.Step),
                new SqlParameter("@ReplyCode", Db(entity.SmtpReplyCode)),
                new SqlParameter("@EnhancedCode", Db(entity.EnhancedStatusCode)),
                new SqlParameter("@ResponseText", Db(responseText)),
                new SqlParameter("@RuleId", Db(entity.DeliveryFailureRuleId)),
                new SqlParameter("@IsUnclassified", entity.IsUnclassified),
                new SqlParameter("@Decision", (byte)entity.Decision));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>All attempts of a message of the business, in attempt order.</summary>
    public async Task<List<SendAttempt>> GetForMessageAsync(int businessId, int outreachMessageId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumnsQualified}
                FROM [outreach].[SendAttempt]
                INNER JOIN [outreach].[OutreachMessage]
                    ON [outreach].[OutreachMessage].[Id] = [outreach].[SendAttempt].[OutreachMessageId]
                WHERE [outreach].[SendAttempt].[OutreachMessageId] = @MessageId
                  AND [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                ORDER BY [outreach].[SendAttempt].[AttemptNumber]";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@MessageId", outreachMessageId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
