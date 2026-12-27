using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[InboundMessage] (R34.9, R34.17): what the inbox reader looked at.
/// Identifiers, the sender address, the classification and a short evidence note. Never a body.
/// </summary>
public class InboundMessageRepository : OutreachRepositoryBase<InboundMessage>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ReplyMailboxId], [FolderName], [UidValidity], [Uid], [InboundMessageIdHeader], [ReceivedAtUtc],
        [FromAddress], [InboundClassificationTypeId], [InboundMatchKindTypeId], [OutreachMessageId], [OutcomeRecordId], [Evidence],
        [CreatedAtUtc]";

    /// <summary><see cref="SelectColumns"/> with the table name, for queries that join another table.</summary>
    private const string QualifiedColumns = @"
        [outreach].[InboundMessage].[Id], [outreach].[InboundMessage].[BusinessId], [outreach].[InboundMessage].[ReplyMailboxId],
        [outreach].[InboundMessage].[FolderName], [outreach].[InboundMessage].[UidValidity], [outreach].[InboundMessage].[Uid],
        [outreach].[InboundMessage].[InboundMessageIdHeader], [outreach].[InboundMessage].[ReceivedAtUtc], [outreach].[InboundMessage].[FromAddress],
        [outreach].[InboundMessage].[InboundClassificationTypeId], [outreach].[InboundMessage].[InboundMatchKindTypeId],
        [outreach].[InboundMessage].[OutreachMessageId], [outreach].[InboundMessage].[OutcomeRecordId], [outreach].[InboundMessage].[Evidence],
        [outreach].[InboundMessage].[CreatedAtUtc]";

    public InboundMessageRepository(DbContext context) : base(context) { }

    /// <summary>
    /// Records the message once, keyed by mailbox, folder, UID validity and UID and by the inbound Message-ID.
    /// Returns the new id, or null when the message was already recorded (nothing is applied twice).
    /// </summary>
    public async Task<int?> InsertIfNewAsync(InboundMessage entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[InboundMessage]
                    ([BusinessId], [ReplyMailboxId], [FolderName], [UidValidity], [Uid], [InboundMessageIdHeader], [ReceivedAtUtc],
                     [FromAddress], [InboundClassificationTypeId], [InboundMatchKindTypeId], [OutreachMessageId], [Evidence])
                SELECT @BusinessId, @ReplyMailboxId, @FolderName, @UidValidity, @Uid, @MessageIdHeader, @ReceivedAtUtc,
                       @FromAddress, @Classification, @MatchKind, @OutreachMessageId, @Evidence
                WHERE NOT EXISTS (
                        SELECT 1 FROM [outreach].[InboundMessage]
                        WHERE [outreach].[InboundMessage].[ReplyMailboxId] = @ReplyMailboxId
                          AND [outreach].[InboundMessage].[FolderName] = @FolderName
                          AND [outreach].[InboundMessage].[UidValidity] = @UidValidity
                          AND [outreach].[InboundMessage].[Uid] = @Uid)
                  AND (@MessageIdHeader IS NULL OR NOT EXISTS (
                        SELECT 1 FROM [outreach].[InboundMessage]
                        WHERE [outreach].[InboundMessage].[ReplyMailboxId] = @ReplyMailboxId
                          AND [outreach].[InboundMessage].[InboundMessageIdHeader] = @MessageIdHeader));
                SELECT CASE WHEN @@ROWCOUNT = 1 THEN CAST(SCOPE_IDENTITY() AS INT) ELSE NULL END;";

            return await ScalarAsync<int?>(query,
                new SqlParameter("@BusinessId", entity.BusinessId),
                new SqlParameter("@ReplyMailboxId", entity.ReplyMailboxId),
                new SqlParameter("@FolderName", entity.FolderName),
                new SqlParameter("@UidValidity", entity.UidValidity),
                new SqlParameter("@Uid", entity.Uid),
                new SqlParameter("@MessageIdHeader", Db(Truncate(entity.InboundMessageIdHeader, 500))),
                DateTimeParam("@ReceivedAtUtc", entity.ReceivedAtUtc),
                new SqlParameter("@FromAddress", Db(Truncate(entity.FromAddress, 320))),
                new SqlParameter("@Classification", (byte)entity.Classification),
                new SqlParameter("@MatchKind", (byte)entity.MatchKind),
                new SqlParameter("@OutreachMessageId", Db(entity.OutreachMessageId)),
                new SqlParameter("@Evidence", Db(Truncate(entity.Evidence, 200))));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task SetOutcomeAsync(int id, int businessId, int outcomeRecordId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[InboundMessage]
                SET [OutcomeRecordId] = @OutcomeRecordId
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@OutcomeRecordId", outcomeRecordId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<InboundMessage>> GetForMailboxAsync(int businessId, int replyMailboxId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[InboundMessage]
                WHERE [outreach].[InboundMessage].[BusinessId] = @BusinessId
                  AND [outreach].[InboundMessage].[ReplyMailboxId] = @ReplyMailboxId
                ORDER BY [outreach].[InboundMessage].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ReplyMailboxId", replyMailboxId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>What the reader stored about messages matched to the prospect's emails, oldest first (subject access export, R26).</summary>
    public async Task<List<InboundMessage>> GetForProspectAsync(int businessId, int prospectId)
    {
        try
        {
            var query = $@"
                SELECT {QualifiedColumns}
                FROM [outreach].[InboundMessage]
                INNER JOIN [outreach].[OutreachMessage] ON [outreach].[OutreachMessage].[Id] = [outreach].[InboundMessage].[OutreachMessageId]
                WHERE [outreach].[InboundMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectId] = @ProspectId
                ORDER BY [outreach].[InboundMessage].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static string? Truncate(string? value, int max) =>
        value == null ? null : value.Length <= max ? value : value[..max];
}
