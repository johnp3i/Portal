using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>A follow-up waiting for its due date: when its first email was accepted, where, and the delay.</summary>
public record FollowUpScheduleRow(int FollowUpId, DateTime InitialAcceptedAtUtc, string? TimeZoneId, int DelayBusinessDays);

/// <summary>A Not due follow-up with its due date and the sender's time zone.</summary>
public record FollowUpDueRow(int FollowUpId, int ProspectId, DateOnly DueDate, string? TimeZoneId);

/// <summary>What waits for review in one open email campaign.</summary>
public record ReviewCampaignCount(int CampaignId, string CampaignName, bool IsDryRun, int FirstEmails, int FollowUpsDue)
{
    public int Total => FirstEmails + FollowUpsDue;
}

/// <summary>A message moved by the restart recovery (Sending -> Unknown).</summary>
public record InterruptedOutreachMessage(int Id, int BusinessId, int ProspectCampaignId, int ProspectId);

/// <summary>
/// Raw-SQL repository for [outreach].[OutreachMessage] (R10 to R19, R25, R30, R33).
///
/// Every status change goes through <see cref="TransitionAsync"/>: the transition is asserted
/// against <see cref="MessageStateGuard"/> and the allowed source statuses are part of the WHERE
/// clause, so terminal states never move back through normal flows (R12.11) and a concurrent
/// change simply affects zero rows. Moving a message that holds a quota reservation to Draft,
/// Failed or Cancelled gives the unit back in the same batch.
/// </summary>
public class OutreachMessageRepository : OutreachRepositoryBase<OutreachMessage>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ProspectCampaignId], [ProspectId], [MessageSequence], [SenderAccountId], [OutreachProfileId],
        [IsDryRun], [RecipientAddress], [Subject], [Body], [IsManuallyEdited], [ApprovedContentHash], [ApprovedByUserId],
        [ApprovedAtUtc], [ApprovalKindTypeId], [ApprovedPolicyVersion], [FailedConditions], [OutreachMessageStatusTypeId], [StatusReason],
        [QueuedAtUtc], [NextAttemptAtUtc], [AttemptCount], [SendingStartedAtUtc], [AcceptedAtUtc], [MessageIdHeader],
        [SmtpResponseText], [LastDeliveryFailureRuleId], [LocalSendDate], [HasQuotaReserved], [OptOutToken],
        [ProspectActivityId], [FollowUpReviewStateTypeId], [FollowUpDueDate], [FollowUpReviewedByUserId],
        [FollowUpReviewedAtUtc], [FollowUpApprovalExpiresAtUtc], [UnknownResolutionTypeId], [ResolvedByUserId],
        [ResolvedAtUtc], [IsReplyReceived], [ReplyReceivedAtUtc], [HasDeliveryEvidence], [UpdatedAtUtc], [CreatedAtUtc], [RowVersion]";

    private const string DispatchKeyIndexName = "UX_OutreachMessage_DispatchKey";

    /// <summary>Clears every approval field; used whenever a message returns to Draft.</summary>
    private const string ClearApprovalSet = @"
        [ApprovedContentHash] = NULL, [ApprovedByUserId] = NULL, [ApprovedAtUtc] = NULL,
        [ApprovalKindTypeId] = NULL, [ApprovedPolicyVersion] = NULL, [QueuedAtUtc] = NULL, [NextAttemptAtUtc] = NULL";

    private static readonly OutreachMessageStatus[] Unsent = MessageStateGuard.UnsentStatuses;

    private static readonly OutreachMessageStatus[] ApprovedOrQueued =
    {
        OutreachMessageStatus.Approved, OutreachMessageStatus.Queued
    };

    public OutreachMessageRepository(DbContext context) : base(context) { }

    // ------------------------------------------------------------------ reads

    public async Task<OutreachMessage?> GetByIdAsync(int id, int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[Id] = @Id
                  AND [outreach].[OutreachMessage].[BusinessId] = @BusinessId";

            return await QuerySingleAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Resolves an Opt_Out_Token for the public opt-out page. This is the only lookup without a
    /// businessId: the token is the unguessable key and the business is read from the row.
    /// </summary>
    public async Task<OutreachMessage?> GetByOptOutTokenAsync(string optOutToken)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[OptOutToken] = @OptOutToken";

            return await QuerySingleAsync(query, new SqlParameter("@OptOutToken", optOutToken));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<OutreachMessage>> GetForProspectAsync(int businessId, int prospectId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectId] = @ProspectId
                ORDER BY [outreach].[OutreachMessage].[MessageSequence], [outreach].[OutreachMessage].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Messages of a campaign in the given statuses, in stable order (Review_Queue uses Draft, sequence 1).</summary>
    public async Task<List<OutreachMessage>> GetForCampaignAsync(int businessId, int campaignId,
        IReadOnlyCollection<OutreachMessageStatus> statuses, byte? messageSequence = null, bool? isDryRun = null)
    {
        try
        {
            if (statuses.Count == 0)
                return new List<OutreachMessage>();

            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN ({StatusList(statuses)})
                  AND (@Sequence IS NULL OR [outreach].[OutreachMessage].[MessageSequence] = @Sequence)
                  AND (@IsDryRun IS NULL OR [outreach].[OutreachMessage].[IsDryRun] = @IsDryRun)
                ORDER BY [outreach].[OutreachMessage].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId),
                new SqlParameter("@Sequence", Db(messageSequence)),
                new SqlParameter("@IsDryRun", Db(isDryRun)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Approved messages of a sender account waiting for promotion to Queued.</summary>
    public async Task<List<OutreachMessage>> GetApprovedForSenderAsync(int businessId, int senderAccountId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[SenderAccountId] = @SenderAccountId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Approved
                ORDER BY [outreach].[OutreachMessage].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@SenderAccountId", senderAccountId),
                new SqlParameter("@Approved", (byte)OutreachMessageStatus.Approved));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Picks the next due Queued message of a sender account and locks it. Must run inside the
    /// claim transaction; READPAST skips rows another worker holds (R13.7).
    /// </summary>
    public async Task<OutreachMessage?> PickNextDueAsync(int businessId, int senderAccountId, DateTime nowUtc)
    {
        try
        {
            var query = $@"
                SELECT TOP (1) {SelectColumns}
                FROM [outreach].[OutreachMessage] WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[SenderAccountId] = @SenderAccountId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Queued
                  AND ([outreach].[OutreachMessage].[NextAttemptAtUtc] IS NULL
                       OR [outreach].[OutreachMessage].[NextAttemptAtUtc] <= @Now)
                ORDER BY [outreach].[OutreachMessage].[NextAttemptAtUtc], [outreach].[OutreachMessage].[Id]";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@SenderAccountId", senderAccountId),
                new SqlParameter("@Queued", (byte)OutreachMessageStatus.Queued),
                DateTimeParam("@Now", nowUtc));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>True while the prospect has a message in Unknown_Status; follow-ups are blocked (R16.8).</summary>
    public async Task<bool> HasUnknownForProspectAsync(int businessId, int prospectId)
    {
        try
        {
            const string query = @"
                SELECT CASE WHEN EXISTS (
                    SELECT 1 FROM [outreach].[OutreachMessage]
                    WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                      AND [outreach].[OutreachMessage].[ProspectId] = @ProspectId
                      AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Unknown) THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END";

            return await ScalarAsync<bool>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@Unknown", (byte)OutreachMessageStatus.Unknown));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Accepted real messages whose ProspectActivity has not been written yet (retry of R12.3).</summary>
    public async Task<List<OutreachMessage>> GetAcceptedWithoutActivityAsync(int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Accepted
                  AND [outreach].[OutreachMessage].[IsDryRun] = 0
                  AND [outreach].[OutreachMessage].[ProspectActivityId] IS NULL
                ORDER BY [outreach].[OutreachMessage].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ insert

    /// <summary>
    /// Inserts a Draft message and returns its id. A second real message for the same Dispatch_Key
    /// raises <see cref="DuplicateDispatchKeyException"/> (R13.6).
    /// </summary>
    public async Task<int> InsertAsync(OutreachMessage entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[OutreachMessage]
                    ([BusinessId], [ProspectCampaignId], [ProspectId], [MessageSequence], [SenderAccountId], [OutreachProfileId],
                     [IsDryRun], [RecipientAddress], [Subject], [Body], [IsManuallyEdited], [OutreachMessageStatusTypeId], [OptOutToken],
                     [FollowUpReviewStateTypeId], [FollowUpDueDate])
                VALUES
                    (@BusinessId, @CampaignId, @ProspectId, @Sequence, @SenderAccountId, @OutreachProfileId,
                     @IsDryRun, @RecipientAddress, @Subject, @Body, @IsManuallyEdited, @Draft, @OptOutToken,
                     @FollowUpReviewState, @FollowUpDueDate);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            try
            {
                return await ScalarAsync<int>(query,
                    new SqlParameter("@BusinessId", entity.BusinessId),
                    new SqlParameter("@CampaignId", entity.ProspectCampaignId),
                    new SqlParameter("@ProspectId", entity.ProspectId),
                    new SqlParameter("@Sequence", entity.MessageSequence),
                    new SqlParameter("@SenderAccountId", Db(entity.SenderAccountId)),
                    new SqlParameter("@OutreachProfileId", Db(entity.OutreachProfileId)),
                    new SqlParameter("@IsDryRun", entity.IsDryRun),
                    new SqlParameter("@RecipientAddress", entity.RecipientAddress),
                    new SqlParameter("@Subject", entity.Subject),
                    new SqlParameter("@Body", entity.Body),
                    new SqlParameter("@IsManuallyEdited", entity.IsManuallyEdited),
                    new SqlParameter("@Draft", (byte)OutreachMessageStatus.Draft),
                    new SqlParameter("@OptOutToken", entity.OptOutToken),
                    new SqlParameter("@FollowUpReviewState", entity.FollowUpReviewState.HasValue ? (byte)entity.FollowUpReviewState.Value : DBNull.Value),
                    DateParam("@FollowUpDueDate", entity.FollowUpDueDate));
            }
            catch (SqlException sqlEx) when ((sqlEx.Number == 2601 || sqlEx.Number == 2627)
                                             && sqlEx.Message.Contains(DispatchKeyIndexName, StringComparison.OrdinalIgnoreCase))
            {
                throw new DuplicateDispatchKeyException(entity.BusinessId, entity.ProspectCampaignId, entity.ProspectId,
                    entity.MessageSequence, sqlEx);
            }
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ content and approval

    /// <summary>
    /// Saves edited text (R10.3). Draft, Approved or Queued messages go to Draft with the approval
    /// cleared and IsManuallyEdited set. Returns false when the row changed since it was loaded
    /// (RowVersion, R30.3) or is no longer editable.
    /// </summary>
    public async Task<bool> UpdateContentAsync(int id, int businessId, string subject, string body, byte[] rowVersion)
    {
        try
        {
            var rows = await TransitionAsync(
                "[Id] = @Id AND [RowVersion] = @RowVersion",
                new[] { new SqlParameter("@Id", id), RowVersionParam("@RowVersion", rowVersion),
                        new SqlParameter("@Subject", subject), new SqlParameter("@Body", body) },
                businessId,
                new[] { OutreachMessageStatus.Draft, OutreachMessageStatus.Approved, OutreachMessageStatus.Queued },
                OutreachMessageStatus.Draft,
                MessageTransitionKind.Normal,
                $"[Subject] = @Subject, [Body] = @Body, [IsManuallyEdited] = 1, [StatusReason] = NULL, {ClearApprovalSet}");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Draft -> Approved with the Content_Hash of the approved text (R11). A non-null
    /// <paramref name="rowVersion"/> (manual approval) also requires the row to be unchanged.
    /// </summary>
    public async Task<bool> ApproveAsync(int id, int businessId, string contentHash, string? approvedByUserId,
        ApprovalKind kind, int? policyVersion, byte[]? rowVersion)
    {
        try
        {
            var parameters = new List<SqlParameter>
            {
                new("@Id", id),
                new("@Hash", contentHash),
                new("@UserId", Db(approvedByUserId)),
                new("@Kind", (byte)kind),
                new("@PolicyVersion", Db(policyVersion))
            };
            var where = "[Id] = @Id";
            if (rowVersion != null)
            {
                where += " AND [RowVersion] = @RowVersion";
                parameters.Add(RowVersionParam("@RowVersion", rowVersion));
            }

            var rows = await TransitionAsync(where, parameters.ToArray(), businessId,
                new[] { OutreachMessageStatus.Draft }, OutreachMessageStatus.Approved, MessageTransitionKind.Normal,
                @"[ApprovedContentHash] = @Hash, [ApprovedByUserId] = @UserId, [ApprovedAtUtc] = GETUTCDATE(),
                  [ApprovalKindTypeId] = @Kind, [ApprovedPolicyVersion] = @PolicyVersion, [FailedConditions] = NULL, [StatusReason] = NULL");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Records why a Draft was not auto-approved (no status change).</summary>
    public async Task RecordFailedConditionsAsync(int id, int businessId, string failedConditions)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [FailedConditions] = @FailedConditions, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [OutreachMessageStatusTypeId] = @Draft";

            await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@FailedConditions", Truncate(failedConditions, 1000)),
                new SqlParameter("@Draft", (byte)OutreachMessageStatus.Draft));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Approved or Queued -> Draft with the approval cleared (revoke, hash mismatch, R11, R15.9).</summary>
    public async Task<bool> RevokeApprovalAsync(int id, int businessId, string reason)
    {
        try
        {
            var rows = await RevokeByScopeAsync(businessId, "[Id] = @Id", reason, new SqlParameter("@Id", id));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Revokes the approvals of unsent messages of a sender account (Signature edit, R2.18).</summary>
    public Task<int> RevokeApprovalsForSenderAsync(int businessId, int senderAccountId, string reason)
        => RevokeByScopeAsync(businessId, "[SenderAccountId] = @SenderAccountId", reason,
            new SqlParameter("@SenderAccountId", senderAccountId));

    /// <summary>Revokes the approvals of unsent messages using an Outreach_Profile (profile edit, R4.10).</summary>
    public Task<int> RevokeApprovalsForProfileAsync(int businessId, int outreachProfileId, string reason)
        => RevokeByScopeAsync(businessId, "[OutreachProfileId] = @OutreachProfileId", reason,
            new SqlParameter("@OutreachProfileId", outreachProfileId));

    /// <summary>Revokes the approvals of unsent messages of a campaign (for example a dry-run switch).</summary>
    public Task<int> RevokeApprovalsForCampaignAsync(int businessId, int campaignId, string reason)
        => RevokeByScopeAsync(businessId, "[ProspectCampaignId] = @CampaignId", reason,
            new SqlParameter("@CampaignId", campaignId));

    /// <summary>Revokes the automatic approvals of unsent messages of a campaign (Auto_Approve switched off, R5.22).</summary>
    public Task<int> RevokeAutoApprovedForCampaignAsync(int businessId, int campaignId, string reason)
        => RevokeByScopeAsync(businessId, "[ProspectCampaignId] = @CampaignId AND [ApprovalKindTypeId] = @Auto", reason,
            new SqlParameter("@CampaignId", campaignId),
            new SqlParameter("@Auto", (byte)ApprovalKind.Auto));

    /// <summary>
    /// Draft first emails an automatic approval may consider (R11.14): real, never edited by an Operator, and never
    /// revoked before, whoever revoked them, so a message cannot be approved and revoked in a loop.
    /// </summary>
    public async Task<List<OutreachMessage>> GetAutoApproveCandidatesAsync(int businessId, int campaignId, int take)
    {
        try
        {
            var query = $@"
                SELECT TOP (@Take) {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId
                  AND [outreach].[OutreachMessage].[MessageSequence] = 1
                  AND [outreach].[OutreachMessage].[IsDryRun] = 0
                  AND [outreach].[OutreachMessage].[IsManuallyEdited] = 0
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Draft
                  AND NOT EXISTS (
                        SELECT 1 FROM [outreach].[AuditEntry]
                        WHERE [outreach].[AuditEntry].[BusinessId] = [outreach].[OutreachMessage].[BusinessId]
                          AND [outreach].[AuditEntry].[EntityType] = N'OutreachMessage'
                          AND [outreach].[AuditEntry].[EntityId] = [outreach].[OutreachMessage].[Id]
                          AND [outreach].[AuditEntry].[ActionType] = N'ApprovalRevoked')
                ORDER BY [outreach].[OutreachMessage].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@Take", take),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId),
                new SqlParameter("@Draft", (byte)OutreachMessageStatus.Draft));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private async Task<int> RevokeByScopeAsync(int businessId, string scopeWhere, string reason, params SqlParameter[] scopeParameters)
    {
        try
        {
            var parameters = scopeParameters.Append(new SqlParameter("@Reason", Truncate(reason, 1000))).ToArray();
            return await TransitionAsync(scopeWhere, parameters, businessId, ApprovedOrQueued,
                OutreachMessageStatus.Draft, MessageTransitionKind.Normal,
                $"[StatusReason] = @Reason, {ClearApprovalSet}");
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Points the campaign's Draft messages at a new sender and profile (no status change). Call
    /// <see cref="RevokeApprovalsForCampaignAsync"/> first so Approved and Queued messages are Drafts.
    /// </summary>
    public async Task<int> ReassignDraftsForCampaignAsync(int businessId, int campaignId, int? senderAccountId, int? outreachProfileId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [SenderAccountId] = @SenderAccountId, [OutreachProfileId] = @OutreachProfileId, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ProspectCampaignId] = @CampaignId AND [OutreachMessageStatusTypeId] = @Draft
                  AND (ISNULL([SenderAccountId], 0) <> ISNULL(@SenderAccountId, 0)
                       OR ISNULL([OutreachProfileId], 0) <> ISNULL(@OutreachProfileId, 0))";

            return await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId),
                new SqlParameter("@SenderAccountId", Db(senderAccountId)),
                new SqlParameter("@OutreachProfileId", Db(outreachProfileId)),
                new SqlParameter("@Draft", (byte)OutreachMessageStatus.Draft));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Points the prospect's Draft messages at a corrected, normalised address (R33.15).</summary>
    public async Task<int> UpdateDraftRecipientsForProspectAsync(int businessId, int prospectId, string normalizedAddress)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [RecipientAddress] = @Address, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId AND [OutreachMessageStatusTypeId] = @Draft
                  AND [RecipientAddress] <> @Address";

            return await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@Address", normalizedAddress),
                new SqlParameter("@Draft", (byte)OutreachMessageStatus.Draft));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Per sender account of the business: the number of Queued messages and the earliest time one
    /// of them may be attempted (NextAttemptAtUtc, or QueuedAtUtc when no retry is scheduled). For
    /// the "next scheduled send" figure of the assistant (R28.10).
    /// </summary>
    public async Task<Dictionary<int, (int Count, DateTime? EarliestUtc)>> GetQueuedBySenderAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT [outreach].[OutreachMessage].[SenderAccountId], COUNT(*),
                       MIN(COALESCE([outreach].[OutreachMessage].[NextAttemptAtUtc], [outreach].[OutreachMessage].[QueuedAtUtc]))
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Queued
                  AND [outreach].[OutreachMessage].[SenderAccountId] IS NOT NULL
                GROUP BY [outreach].[OutreachMessage].[SenderAccountId]";

            var rows = await ReadAsync(query,
                reader => (Sender: reader.GetInt32(0), Count: reader.GetInt32(1), Earliest: reader.IsDBNull(2) ? (DateTime?)null : reader.GetDateTime(2)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Queued", (byte)OutreachMessageStatus.Queued));
            return rows.ToDictionary(row => row.Sender, row => (row.Count, row.Earliest));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Every email campaign of the business that is not closed, with its Draft first emails and its
    /// follow-ups Due for review. As in the review queue, a campaign counts only the messages of its
    /// current mode (dry-run messages in dry run, real ones otherwise). For the menu, the strip and
    /// the "Review emails" chooser. Bypasses no tenant filter: plain SQL on the explicit businessId.
    /// </summary>
    public async Task<List<ReviewCampaignCount>> GetReviewCountsAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT [sales].[ProspectCampaign].[Id], [sales].[ProspectCampaign].[Name], [sales].[ProspectCampaign].[IsDryRun],
                       COUNT(CASE WHEN [outreach].[OutreachMessage].[MessageSequence] = 1 THEN 1 END),
                       COUNT(CASE WHEN [outreach].[OutreachMessage].[MessageSequence] = 2
                                   AND [outreach].[OutreachMessage].[FollowUpReviewStateTypeId] = @DueForReview THEN 1 END)
                FROM [sales].[ProspectCampaign]
                LEFT JOIN [outreach].[OutreachMessage]
                       ON [outreach].[OutreachMessage].[ProspectCampaignId] = [sales].[ProspectCampaign].[Id]
                      AND [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                      AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Draft
                      AND [outreach].[OutreachMessage].[IsDryRun] = [sales].[ProspectCampaign].[IsDryRun]
                WHERE [sales].[ProspectCampaign].[BusinessId] = @BusinessId
                  AND [sales].[ProspectCampaign].[OutreachChannelTypeId] = @Email
                  AND [sales].[ProspectCampaign].[Status] <> @Closed
                GROUP BY [sales].[ProspectCampaign].[Id], [sales].[ProspectCampaign].[Name], [sales].[ProspectCampaign].[IsDryRun]
                ORDER BY [sales].[ProspectCampaign].[Name]";

            return await ReadAsync(query, reader => new ReviewCampaignCount(reader.GetInt32(0), reader.GetString(1), reader.GetBoolean(2),
                    reader.GetInt32(3), reader.GetInt32(4)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Draft", (byte)OutreachMessageStatus.Draft),
                new SqlParameter("@DueForReview", (byte)FollowUpReviewState.DueForReview),
                new SqlParameter("@Email", (byte)OutreachChannel.Email),
                new SqlParameter("@Closed", (byte)3));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ follow-ups (Phase B, R22.9 to R22.15)

    /// <summary>
    /// Draft follow-ups that are Not due and have no due date yet, whose first email of the same
    /// Dispatch_Key and mode was accepted: the input for setting the due date (R14.16, R22.9). Also
    /// covers first emails accepted before follow-ups were built. The delay is the campaign's current
    /// follow-up delay, or the default when no Campaign_Limits are saved.
    /// </summary>
    public async Task<List<FollowUpScheduleRow>> GetFollowUpsWithoutDueDateAsync(int businessId, int defaultDelayBusinessDays)
    {
        try
        {
            const string query = @"
                SELECT [outreach].[OutreachMessage].[Id], AcceptedInitial.[AcceptedAtUtc], [outreach].[SenderAccount].[TimeZoneId],
                       COALESCE([outreach].[CampaignLimit].[FollowUpDelayBusinessDays], @DefaultDelay)
                FROM [outreach].[OutreachMessage]
                CROSS APPLY (
                    SELECT TOP (1) InitialEmail.[AcceptedAtUtc]
                    FROM [outreach].[OutreachMessage] AS InitialEmail
                    WHERE InitialEmail.[BusinessId] = [outreach].[OutreachMessage].[BusinessId]
                      AND InitialEmail.[ProspectCampaignId] = [outreach].[OutreachMessage].[ProspectCampaignId]
                      AND InitialEmail.[ProspectId] = [outreach].[OutreachMessage].[ProspectId]
                      AND InitialEmail.[MessageSequence] = 1
                      AND InitialEmail.[IsDryRun] = [outreach].[OutreachMessage].[IsDryRun]
                      AND InitialEmail.[OutreachMessageStatusTypeId] = @Accepted
                      AND InitialEmail.[AcceptedAtUtc] IS NOT NULL
                    ORDER BY InitialEmail.[AcceptedAtUtc] DESC
                ) AS AcceptedInitial
                LEFT JOIN [outreach].[SenderAccount] ON [outreach].[SenderAccount].[Id] = [outreach].[OutreachMessage].[SenderAccountId]
                LEFT JOIN [outreach].[CampaignLimit] ON [outreach].[CampaignLimit].[ProspectCampaignId] = [outreach].[OutreachMessage].[ProspectCampaignId]
                                                    AND [outreach].[CampaignLimit].[BusinessId] = [outreach].[OutreachMessage].[BusinessId]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[MessageSequence] = 2
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Draft
                  AND [outreach].[OutreachMessage].[FollowUpReviewStateTypeId] = @NotDue
                  AND [outreach].[OutreachMessage].[FollowUpDueDate] IS NULL";

            return await ReadAsync(query, reader => new FollowUpScheduleRow(reader.GetInt32(0), reader.GetDateTime(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt32(3)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@DefaultDelay", defaultDelayBusinessDays),
                new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted),
                new SqlParameter("@Draft", (byte)OutreachMessageStatus.Draft),
                new SqlParameter("@NotDue", (byte)FollowUpReviewState.NotDue));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Draft follow-ups that are Not due with a due date, with their prospect and sender time zone.</summary>
    public async Task<List<FollowUpDueRow>> GetFollowUpsNotDueAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT [outreach].[OutreachMessage].[Id], [outreach].[OutreachMessage].[ProspectId],
                       [outreach].[OutreachMessage].[FollowUpDueDate], [outreach].[SenderAccount].[TimeZoneId]
                FROM [outreach].[OutreachMessage]
                LEFT JOIN [outreach].[SenderAccount] ON [outreach].[SenderAccount].[Id] = [outreach].[OutreachMessage].[SenderAccountId]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[MessageSequence] = 2
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Draft
                  AND [outreach].[OutreachMessage].[FollowUpReviewStateTypeId] = @NotDue
                  AND [outreach].[OutreachMessage].[FollowUpDueDate] IS NOT NULL";

            return await ReadAsync(query, reader => new FollowUpDueRow(reader.GetInt32(0), reader.GetInt32(1),
                    DateOnly.FromDateTime(reader.GetDateTime(2)), reader.IsDBNull(3) ? null : reader.GetString(3)),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Draft", (byte)OutreachMessageStatus.Draft),
                new SqlParameter("@NotDue", (byte)FollowUpReviewState.NotDue));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Stores the due date of a Not due Draft follow-up (no status change).</summary>
    public async Task<bool> SetFollowUpDueDateAsync(int id, int businessId, DateOnly dueDate)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [FollowUpDueDate] = @DueDate, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [MessageSequence] = 2
                  AND [OutreachMessageStatusTypeId] = @Draft AND [FollowUpReviewStateTypeId] = @NotDue";

            return await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                DateParam("@DueDate", dueDate),
                new SqlParameter("@Draft", (byte)OutreachMessageStatus.Draft),
                new SqlParameter("@NotDue", (byte)FollowUpReviewState.NotDue)) == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Not due -> Due for review for a Draft follow-up (R22.9; no status change).</summary>
    public async Task<bool> MarkFollowUpDueAsync(int id, int businessId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [FollowUpReviewStateTypeId] = @DueForReview, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [MessageSequence] = 2
                  AND [OutreachMessageStatusTypeId] = @Draft AND [FollowUpReviewStateTypeId] = @NotDue";

            return await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Draft", (byte)OutreachMessageStatus.Draft),
                new SqlParameter("@NotDue", (byte)FollowUpReviewState.NotDue),
                new SqlParameter("@DueForReview", (byte)FollowUpReviewState.DueForReview)) == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Follow_Up_Review approval (R22.11, R22.12): a Due for review Draft follow-up becomes Approved
    /// with the content hash, the reviewer, the review time and the expiry. The row must be unchanged
    /// since the reviewer loaded it (RowVersion).
    /// </summary>
    public async Task<bool> ApproveFollowUpAsync(int id, int businessId, string contentHash, string reviewerUserId,
        int? policyVersion, DateTime reviewedAtUtc, DateTime expiresAtUtc, byte[] rowVersion)
    {
        try
        {
            var rows = await TransitionAsync(
                "[Id] = @Id AND [RowVersion] = @RowVersion AND [MessageSequence] = 2 AND [FollowUpReviewStateTypeId] = @DueForReview",
                new[]
                {
                    new SqlParameter("@Id", id),
                    RowVersionParam("@RowVersion", rowVersion),
                    new SqlParameter("@Hash", contentHash),
                    new SqlParameter("@UserId", reviewerUserId),
                    new SqlParameter("@Kind", (byte)ApprovalKind.Manual),
                    new SqlParameter("@PolicyVersion", Db(policyVersion)),
                    DateTimeParam("@ReviewedAt", reviewedAtUtc),
                    DateTimeParam("@ExpiresAt", expiresAtUtc),
                    new SqlParameter("@DueForReview", (byte)FollowUpReviewState.DueForReview),
                    new SqlParameter("@ReviewApproved", (byte)FollowUpReviewState.ReviewApproved)
                },
                businessId, new[] { OutreachMessageStatus.Draft }, OutreachMessageStatus.Approved, MessageTransitionKind.Normal,
                @"[ApprovedContentHash] = @Hash, [ApprovedByUserId] = @UserId, [ApprovedAtUtc] = @ReviewedAt,
                  [ApprovalKindTypeId] = @Kind, [ApprovedPolicyVersion] = @PolicyVersion, [FailedConditions] = NULL, [StatusReason] = NULL,
                  [FollowUpReviewStateTypeId] = @ReviewApproved, [FollowUpReviewedByUserId] = @UserId,
                  [FollowUpReviewedAtUtc] = @ReviewedAt, [FollowUpApprovalExpiresAtUtc] = @ExpiresAt");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private const string ReturnForReviewSet = @"
        [FollowUpReviewStateTypeId] = @DueForReview, [FollowUpReviewedByUserId] = NULL, [FollowUpReviewedAtUtc] = NULL,
        [FollowUpApprovalExpiresAtUtc] = NULL, [StatusReason] = @Reason, " + ClearApprovalSet;

    /// <summary>
    /// Expired follow-up review approvals back to Due for review (R22.13): Approved or Queued
    /// follow-ups whose expiry has passed return to Draft with the approval cleared, and need a new
    /// review. A follow-up already in Sending is never touched. Returns the number moved.
    /// </summary>
    public async Task<int> ExpireFollowUpApprovalsAsync(int businessId, DateTime nowUtc)
    {
        try
        {
            return await TransitionAsync(
                "[MessageSequence] = 2 AND [FollowUpReviewStateTypeId] = @ReviewApproved AND [FollowUpApprovalExpiresAtUtc] <= @Now",
                new[]
                {
                    DateTimeParam("@Now", nowUtc),
                    new SqlParameter("@ReviewApproved", (byte)FollowUpReviewState.ReviewApproved),
                    new SqlParameter("@DueForReview", (byte)FollowUpReviewState.DueForReview),
                    new SqlParameter("@Reason", "The review approval expired before the follow-up was sent; review it again.")
                },
                businessId, new[] { OutreachMessageStatus.Approved, OutreachMessageStatus.Queued }, OutreachMessageStatus.Draft,
                MessageTransitionKind.Normal, ReturnForReviewSet);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>One Approved or Queued follow-up back to Due for review (the dispatcher found its approval expired).</summary>
    public async Task<bool> ReturnFollowUpForReviewAsync(int id, int businessId, string reason)
    {
        try
        {
            var rows = await TransitionAsync("[Id] = @Id AND [MessageSequence] = 2",
                new[]
                {
                    new SqlParameter("@Id", id),
                    new SqlParameter("@DueForReview", (byte)FollowUpReviewState.DueForReview),
                    new SqlParameter("@Reason", Truncate(reason, 1000))
                },
                businessId, new[] { OutreachMessageStatus.Approved, OutreachMessageStatus.Queued }, OutreachMessageStatus.Draft,
                MessageTransitionKind.Normal, ReturnForReviewSet);
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Messages of the business in one status (for example Unknown on the assistant card).</summary>
    public async Task<int> CountByStatusAsync(int businessId, OutreachMessageStatus status)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*)
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Status";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Status", (byte)status));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Messages of the business approved manually (sequence 1, not dry-run): the Auto_Approve unlock count (R5.21).</summary>
    public async Task<int> CountManualApprovalsAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*)
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[MessageSequence] = 1
                  AND [outreach].[OutreachMessage].[IsDryRun] = 0
                  AND [outreach].[OutreachMessage].[ApprovalKindTypeId] = @Manual
                  AND [outreach].[OutreachMessage].[ApprovedAtUtc] IS NOT NULL";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Manual", (byte)ApprovalKind.Manual));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Hard bounces among the first <paramref name="firstSends"/> real messages of a campaign that
    /// were submitted (Accepted or Failed, in submission order) for the R25.11 stop trigger. A
    /// message counts when it failed on a rule marked as a hard bounce, or when a hard bounce
    /// outcome was recorded for it (and not rejected on review).
    /// </summary>
    public async Task<int> CountHardBouncesInFirstSendsAsync(int businessId, int campaignId, int firstSends)
    {
        try
        {
            const string query = @"
                WITH FirstSends AS (
                    SELECT TOP (@FirstSends) [outreach].[OutreachMessage].[Id], [outreach].[OutreachMessage].[OutreachMessageStatusTypeId],
                           [outreach].[OutreachMessage].[LastDeliveryFailureRuleId]
                    FROM [outreach].[OutreachMessage]
                    WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                      AND [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId
                      AND [outreach].[OutreachMessage].[IsDryRun] = 0
                      AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN (@Accepted, @Failed)
                      AND [outreach].[OutreachMessage].[SendingStartedAtUtc] IS NOT NULL
                    ORDER BY [outreach].[OutreachMessage].[SendingStartedAtUtc], [outreach].[OutreachMessage].[Id]
                )
                SELECT COUNT(*)
                FROM FirstSends
                LEFT JOIN [outreach].[DeliveryFailureRule]
                    ON [outreach].[DeliveryFailureRule].[Id] = FirstSends.[LastDeliveryFailureRuleId]
                WHERE (FirstSends.[OutreachMessageStatusTypeId] = @Failed AND [outreach].[DeliveryFailureRule].[IsHardBounce] = 1)
                   OR EXISTS (
                        SELECT 1 FROM [outreach].[OutcomeRecord]
                        WHERE [outreach].[OutcomeRecord].[OutreachMessageId] = FirstSends.[Id]
                          AND [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                          AND [outreach].[OutcomeRecord].[OutcomeTypeId] = @HardBounce
                          AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] <> @Rejected)";

            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId),
                new SqlParameter("@FirstSends", firstSends),
                new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted),
                new SqlParameter("@Failed", (byte)OutreachMessageStatus.Failed),
                new SqlParameter("@HardBounce", (byte)OutcomeType.HardBounce),
                new SqlParameter("@Rejected", (byte)OutcomeReviewStatus.Rejected));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// The latest message for a Dispatch_Key in the given mode (real or dry-run), for the import
    /// re-import rules (R7.11 to R7.13). Dry-run rows are not unique, so the newest one is returned.
    /// </summary>
    public async Task<OutreachMessage?> GetLatestByDispatchKeyAsync(int businessId, int campaignId, int prospectId, byte sequence, bool isDryRun)
    {
        try
        {
            var query = $@"
                SELECT TOP (1) {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId
                  AND [outreach].[OutreachMessage].[ProspectId] = @ProspectId
                  AND [outreach].[OutreachMessage].[MessageSequence] = @Sequence
                  AND [outreach].[OutreachMessage].[IsDryRun] = @IsDryRun
                ORDER BY [outreach].[OutreachMessage].[Id] DESC";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@Sequence", sequence),
                new SqlParameter("@IsDryRun", isDryRun));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Replaces the text of a Draft from a re-import (R7.12). Unlike an Operator edit it does not
    /// set IsManuallyEdited; the approval fields are cleared. Returns false when it is no longer Draft.
    /// </summary>
    public async Task<bool> ReplaceDraftContentFromImportAsync(int id, int businessId, string subject, string body)
    {
        try
        {
            var rows = await TransitionAsync("[Id] = @Id",
                new[] { new SqlParameter("@Id", id), new SqlParameter("@Subject", subject), new SqlParameter("@Body", body) },
                businessId, new[] { OutreachMessageStatus.Draft }, OutreachMessageStatus.Draft, MessageTransitionKind.Normal,
                $"[Subject] = @Subject, [Body] = @Body, [StatusReason] = NULL, [FailedConditions] = NULL, {ClearApprovalSet}");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The real (non-dry-run) message for a Dispatch_Key, if any.</summary>
    public async Task<OutreachMessage?> GetRealByDispatchKeyAsync(int businessId, int campaignId, int prospectId, byte sequence)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectCampaignId] = @CampaignId
                  AND [outreach].[OutreachMessage].[ProspectId] = @ProspectId
                  AND [outreach].[OutreachMessage].[MessageSequence] = @Sequence
                  AND [outreach].[OutreachMessage].[IsDryRun] = 0";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@Sequence", sequence));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ dispatch

    /// <summary>Approved -> Queued, done only by the dispatcher cycle after the R6 conditions hold.</summary>
    public async Task<bool> PromoteToQueuedAsync(int id, int businessId, DateTime nowUtc)
    {
        try
        {
            var rows = await TransitionAsync("[Id] = @Id AND [ApprovedContentHash] IS NOT NULL",
                new[] { new SqlParameter("@Id", id), DateTimeParam("@Now", nowUtc) },
                businessId, new[] { OutreachMessageStatus.Approved }, OutreachMessageStatus.Queued,
                MessageTransitionKind.Normal,
                "[QueuedAtUtc] = @Now, [NextAttemptAtUtc] = @Now, [StatusReason] = NULL");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Records the failed check names of a temporary hold on an Approved or Queued message, whose
    /// status does not change (R6.6, R15.3).
    /// <paramref name="notBeforeUtc"/>, when set, also delays the next pick (for example the next
    /// local day after the daily limit was reached, R14.5).
    /// </summary>
    public async Task RecordHoldReasonAsync(int id, int businessId, string reason, DateTime? notBeforeUtc = null)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [StatusReason] = @Reason,
                    [NextAttemptAtUtc] = COALESCE(@NotBefore, [NextAttemptAtUtc]),
                    [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [OutreachMessageStatusTypeId] IN (@Approved, @Queued)";

            await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Reason", Truncate(reason, 1000)),
                DateTimeParam("@NotBefore", notBeforeUtc),
                new SqlParameter("@Approved", (byte)OutreachMessageStatus.Approved),
                new SqlParameter("@Queued", (byte)OutreachMessageStatus.Queued));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Atomic claim Queued -> Sending (claim step 4). Returns false when another worker or a kill
    /// switch changed the message first; the caller rolls back and skips without error.
    /// <paramref name="hasQuotaReserved"/> is false for dry-run messages, which use no quota.
    /// </summary>
    public async Task<bool> ClaimAsync(int id, int businessId, DateTime nowUtc, DateOnly? localSendDate, bool hasQuotaReserved)
    {
        try
        {
            var rows = await TransitionAsync("[Id] = @Id",
                new[] { new SqlParameter("@Id", id), DateTimeParam("@Now", nowUtc),
                        DateParam("@LocalSendDate", localSendDate), new SqlParameter("@HasQuota", hasQuotaReserved) },
                businessId, new[] { OutreachMessageStatus.Queued }, OutreachMessageStatus.Sending,
                MessageTransitionKind.Normal,
                @"[SendingStartedAtUtc] = @Now, [HasQuotaReserved] = @HasQuota, [LocalSendDate] = @LocalSendDate,
                  [AttemptCount] = [AttemptCount] + 1, [StatusReason] = NULL");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sending -> Accepted, storing the Message-ID and the redacted server response (R16.1).</summary>
    public async Task<bool> MarkAcceptedAsync(int id, int businessId, DateTime acceptedAtUtc, string messageIdHeader, string? smtpResponseText)
    {
        try
        {
            var rows = await TransitionAsync("[Id] = @Id",
                new[] { new SqlParameter("@Id", id), DateTimeParam("@AcceptedAt", acceptedAtUtc),
                        new SqlParameter("@MessageIdHeader", messageIdHeader),
                        new SqlParameter("@Response", Db(TruncateOrNull(smtpResponseText, 500))) },
                businessId, new[] { OutreachMessageStatus.Sending }, OutreachMessageStatus.Accepted,
                MessageTransitionKind.Normal,
                @"[AcceptedAtUtc] = @AcceptedAt, [MessageIdHeader] = @MessageIdHeader, [SmtpResponseText] = @Response,
                  [NextAttemptAtUtc] = NULL, [StatusReason] = NULL");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Sending -> Queued for a demonstrably unaccepted attempt: a scheduled retry (R33.9), a
    /// decryption failure (R3.10) or a transient pre-send problem. The quota reservation is kept.
    /// </summary>
    public async Task<bool> ReturnToQueuedAsync(int id, int businessId, DateTime nextAttemptAtUtc, string reason,
        string? smtpResponseText = null, int? deliveryFailureRuleId = null)
    {
        try
        {
            var rows = await TransitionAsync("[Id] = @Id",
                new[] { new SqlParameter("@Id", id), DateTimeParam("@NextAttemptAt", nextAttemptAtUtc),
                        new SqlParameter("@Reason", Truncate(reason, 1000)),
                        new SqlParameter("@Response", Db(TruncateOrNull(smtpResponseText, 500))),
                        new SqlParameter("@RuleId", Db(deliveryFailureRuleId)) },
                businessId, new[] { OutreachMessageStatus.Sending }, OutreachMessageStatus.Queued,
                MessageTransitionKind.Normal,
                @"[NextAttemptAtUtc] = @NextAttemptAt, [StatusReason] = @Reason,
                  [SmtpResponseText] = COALESCE(@Response, [SmtpResponseText]),
                  [LastDeliveryFailureRuleId] = COALESCE(@RuleId, [LastDeliveryFailureRuleId])");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sending -> Failed (definite rejection, retries exhausted, render error). Releases the quota unit (R14.4).</summary>
    public async Task<bool> MarkFailedAsync(int id, int businessId, string reason, string? smtpResponseText, int? deliveryFailureRuleId)
    {
        try
        {
            var rows = await TransitionAsync("[Id] = @Id",
                new[] { new SqlParameter("@Id", id), new SqlParameter("@Reason", Truncate(reason, 1000)),
                        new SqlParameter("@Response", Db(TruncateOrNull(smtpResponseText, 500))),
                        new SqlParameter("@RuleId", Db(deliveryFailureRuleId)) },
                businessId, new[] { OutreachMessageStatus.Sending }, OutreachMessageStatus.Failed,
                MessageTransitionKind.Normal,
                @"[StatusReason] = @Reason, [SmtpResponseText] = COALESCE(@Response, [SmtpResponseText]),
                  [LastDeliveryFailureRuleId] = @RuleId, [NextAttemptAtUtc] = NULL");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sending -> Unknown for an ambiguous result; never retried, quota consumed (R16.7, R14.3).</summary>
    public async Task<bool> MarkUnknownAsync(int id, int businessId, string reason, string? smtpResponseText = null)
    {
        try
        {
            var rows = await TransitionAsync("[Id] = @Id",
                new[] { new SqlParameter("@Id", id), new SqlParameter("@Reason", Truncate(reason, 1000)),
                        new SqlParameter("@Response", Db(TruncateOrNull(smtpResponseText, 500))) },
                businessId, new[] { OutreachMessageStatus.Sending }, OutreachMessageStatus.Unknown,
                MessageTransitionKind.Normal,
                "[StatusReason] = @Reason, [SmtpResponseText] = COALESCE(@Response, [SmtpResponseText]), [NextAttemptAtUtc] = NULL");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Restart recovery (R13.10): every message still in Sending that was claimed before this
    /// process started becomes Unknown with reason "restart". Runs across all businesses before the
    /// first dispatcher cycle.
    /// </summary>
    public async Task<List<InterruptedOutreachMessage>> RecoverInterruptedSendingAsync(DateTime processStartedUtc)
    {
        try
        {
            MessageStateGuard.EnsureAllowed(new[] { OutreachMessageStatus.Sending }, OutreachMessageStatus.Unknown);

            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [OutreachMessageStatusTypeId] = @Unknown, [StatusReason] = N'restart', [NextAttemptAtUtc] = NULL, [UpdatedAtUtc] = GETUTCDATE()
                OUTPUT inserted.[Id], inserted.[BusinessId], inserted.[ProspectCampaignId], inserted.[ProspectId]
                WHERE [OutreachMessageStatusTypeId] = @Sending AND [SendingStartedAtUtc] < @ProcessStarted";

            return await ReadAsync(query,
                reader => new InterruptedOutreachMessage(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)),
                new SqlParameter("@Unknown", (byte)OutreachMessageStatus.Unknown),
                new SqlParameter("@Sending", (byte)OutreachMessageStatus.Sending),
                DateTimeParam("@ProcessStarted", processStartedUtc));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Links the ProspectActivity written after Accepted, only once (R12.2, R12.6).</summary>
    public async Task<bool> TrySetProspectActivityIdAsync(int id, int businessId, int prospectActivityId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [ProspectActivityId] = @ActivityId, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [ProspectActivityId] IS NULL";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ActivityId", prospectActivityId));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ cancellation (kill switches, cascades)

    /// <summary>Cancels one unsent message.</summary>
    public async Task<bool> CancelAsync(int id, int businessId, string reason)
        => await CancelUnsentByScopeAsync(businessId, "[Id] = @Id", reason, new SqlParameter("@Id", id)) == 1;

    /// <summary>Assistant disabled, grant disabled or plan gate lost (R1.13, R28.7).</summary>
    public Task<int> CancelUnsentForBusinessAsync(int businessId, string reason)
        => CancelUnsentByScopeAsync(businessId, "1 = 1", reason);

    /// <summary>Campaign ended, paused for good or deleted (R6.4, R25).</summary>
    public Task<int> CancelUnsentForCampaignAsync(int businessId, int campaignId, string reason)
        => CancelUnsentByScopeAsync(businessId, "[ProspectCampaignId] = @CampaignId", reason,
            new SqlParameter("@CampaignId", campaignId));

    /// <summary>Sender account paused, disabled or auto-paused (R2.15, R17, R33.8).</summary>
    public Task<int> CancelUnsentForSenderAsync(int businessId, int senderAccountId, string reason)
        => CancelUnsentByScopeAsync(businessId, "[SenderAccountId] = @SenderAccountId", reason,
            new SqlParameter("@SenderAccountId", senderAccountId));

    /// <summary>Address suppression (opt-out, hard bounce, objection, R21, R33.7). <paramref name="normalizedAddress"/> is already normalised.</summary>
    public Task<int> CancelUnsentForAddressAsync(int businessId, string normalizedAddress, string reason)
        => CancelUnsentByScopeAsync(businessId, "[RecipientAddress] = @Address", reason,
            new SqlParameter("@Address", normalizedAddress));

    /// <summary>Domain suppression: exactly that domain, not its subdomains (R21.3).</summary>
    public Task<int> CancelUnsentForDomainAsync(int businessId, string normalizedDomain, string reason)
        => CancelUnsentByScopeAsync(businessId,
            "SUBSTRING([RecipientAddress], CHARINDEX(N'@', [RecipientAddress]) + 1, 320) = @Domain", reason,
            new SqlParameter("@Domain", normalizedDomain));

    /// <summary>Prospect converted, disqualified or erased (R12.10).</summary>
    public Task<int> CancelUnsentForProspectAsync(int businessId, int prospectId, string reason)
        => CancelUnsentByScopeAsync(businessId, "[ProspectId] = @ProspectId", reason,
            new SqlParameter("@ProspectId", prospectId));

    /// <summary>The prospect's unsent follow-ups only (a reply was recorded, R22.4).</summary>
    public Task<int> CancelUnsentFollowUpsForProspectAsync(int businessId, int prospectId, string reason)
        => CancelUnsentByScopeAsync(businessId, "[ProspectId] = @ProspectId AND [MessageSequence] = 2", reason,
            new SqlParameter("@ProspectId", prospectId));

    /// <summary>Unsent messages of the business's campaigns whose end date is before <paramref name="today"/> (R6.4).</summary>
    public Task<int> CancelUnsentForEndedCampaignsAsync(int businessId, DateOnly today, string reason)
        => CancelUnsentByScopeAsync(businessId,
            @"[ProspectCampaignId] IN (
                SELECT [sales].[ProspectCampaign].[Id] FROM [sales].[ProspectCampaign]
                WHERE [sales].[ProspectCampaign].[BusinessId] = @BusinessId
                  AND [sales].[ProspectCampaign].[EndDate] IS NOT NULL
                  AND [sales].[ProspectCampaign].[EndDate] < @Today)", reason,
            DateParam("@Today", today));

    /// <summary>
    /// Prospects with Draft, Approved or Queued messages to an address, or (when
    /// <paramref name="normalizedDomain"/> is set) to any address at exactly that domain. Read before
    /// an opt-out cancels them, so each affected prospect gets a timeline note (R20.9).
    /// </summary>
    public async Task<List<int>> GetProspectIdsWithUnsentAsync(int businessId, string normalizedAddress, string? normalizedDomain)
    {
        try
        {
            var query = $@"
                SELECT DISTINCT [outreach].[OutreachMessage].[ProspectId]
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN ({StatusList(Unsent)})
                  AND ([outreach].[OutreachMessage].[RecipientAddress] = @Address
                       OR (@Domain IS NOT NULL
                           AND SUBSTRING([outreach].[OutreachMessage].[RecipientAddress],
                                         CHARINDEX(N'@', [outreach].[OutreachMessage].[RecipientAddress]) + 1, 320) = @Domain))";

            return await ReadAsync(query, reader => reader.GetInt32(0),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Address", normalizedAddress),
                new SqlParameter("@Domain", System.Data.SqlDbType.NVarChar, 320) { Value = normalizedDomain ?? (object)DBNull.Value });
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Business ids that still have Draft, Approved or Queued messages, across all businesses (dispatcher, no tenant).</summary>
    public async Task<List<int>> GetBusinessIdsWithUnsentAsync()
    {
        try
        {
            var query = $@"
                SELECT DISTINCT [outreach].[OutreachMessage].[BusinessId]
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] IN ({StatusList(Unsent)})";

            return await ReadAsync(query, reader => reader.GetInt32(0));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Stores the Message-ID on a message in Sending before submission (R19.2). Only a message
    /// without one, or with the same value, is changed, so a stored Message-ID is never replaced.
    /// </summary>
    public async Task<bool> SetMessageIdHeaderAsync(int id, int businessId, string messageIdHeader)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [MessageIdHeader] = @MessageIdHeader, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [OutreachMessageStatusTypeId] = @Sending
                  AND ([MessageIdHeader] IS NULL OR [MessageIdHeader] = @MessageIdHeader)";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@MessageIdHeader", messageIdHeader),
                new SqlParameter("@Sending", (byte)OutreachMessageStatus.Sending));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ inbox reader (phase D, R34)

    /// <summary>The message of the business that carries this Message-ID (without angle brackets), or null (R34.10).</summary>
    public async Task<OutreachMessage?> FindByMessageIdHeaderAsync(int businessId, string messageIdHeader)
    {
        try
        {
            var query = $@"
                SELECT TOP (1) {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[MessageIdHeader] = @MessageIdHeader
                ORDER BY [outreach].[OutreachMessage].[Id] DESC";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@MessageIdHeader", messageIdHeader));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// The newest real email the mail server accepted for exactly this address or, failing that, any address at
    /// this domain: the basis of an uncertain match (R34.11). Null when the prospect was never contacted.
    /// </summary>
    public async Task<OutreachMessage?> FindContactedByAddressOrDomainAsync(int businessId, string address, string? domain)
    {
        try
        {
            var query = $@"
                SELECT TOP (1) {SelectColumns}
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[IsDryRun] = 0
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Accepted
                  AND ([outreach].[OutreachMessage].[RecipientAddress] = @Address
                       OR RIGHT([outreach].[OutreachMessage].[RecipientAddress], LEN(@DomainSuffix)) = @DomainSuffix)
                ORDER BY CASE WHEN [outreach].[OutreachMessage].[RecipientAddress] = @Address THEN 0 ELSE 1 END,
                         [outreach].[OutreachMessage].[AcceptedAtUtc] DESC, [outreach].[OutreachMessage].[Id] DESC";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted),
                new SqlParameter("@Address", address),
                new SqlParameter("@DomainSuffix", Db(string.IsNullOrEmpty(domain) ? null : "@" + domain)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Marks the message as replied to, keeping the first reply time (R34.15).</summary>
    public async Task<bool> MarkReplyReceivedAsync(int id, int businessId, DateTime receivedAtUtc)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [IsReplyReceived] = 1,
                    [ReplyReceivedAtUtc] = COALESCE([ReplyReceivedAtUtc], @ReceivedAtUtc)
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [IsReplyReceived] = 0";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                DateTimeParam("@ReceivedAtUtc", receivedAtUtc));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Flags a message in Unknown status as having evidence of delivery for the Operator to resolve (R34.25).
    /// It never resolves the message.
    /// </summary>
    public async Task<bool> MarkDeliveryEvidenceAsync(int id, int businessId)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachMessage]
                SET [HasDeliveryEvidence] = 1
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [HasDeliveryEvidence] = 0
                  AND [OutreachMessageStatusTypeId] = @Unknown";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@Unknown", (byte)OutreachMessageStatus.Unknown));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private async Task<int> CancelUnsentByScopeAsync(int businessId, string scopeWhere, string reason, params SqlParameter[] scopeParameters)
    {
        try
        {
            var parameters = scopeParameters.Append(new SqlParameter("@Reason", Truncate(reason, 1000))).ToArray();
            return await TransitionAsync(scopeWhere, parameters, businessId, Unsent,
                OutreachMessageStatus.Cancelled, MessageTransitionKind.Normal,
                "[StatusReason] = @Reason, [NextAttemptAtUtc] = NULL");
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ explicit Operator actions

    /// <summary>
    /// Reconciles an Unknown message (R16.9): confirmed sent -> Accepted, confirmed not sent -> Failed.
    /// </summary>
    public async Task<bool> ResolveUnknownAsync(int id, int businessId, UnknownResolution resolution, string resolvedByUserId, DateTime nowUtc)
    {
        try
        {
            var target = resolution == UnknownResolution.ConfirmedSent
                ? OutreachMessageStatus.Accepted
                : OutreachMessageStatus.Failed;
            var acceptedSet = resolution == UnknownResolution.ConfirmedSent
                ? "[AcceptedAtUtc] = COALESCE([AcceptedAtUtc], @Now),"
                : string.Empty;

            var rows = await TransitionAsync("[Id] = @Id",
                new[] { new SqlParameter("@Id", id), new SqlParameter("@Resolution", (byte)resolution),
                        new SqlParameter("@UserId", resolvedByUserId), DateTimeParam("@Now", nowUtc) },
                businessId, new[] { OutreachMessageStatus.Unknown }, target, MessageTransitionKind.Reconcile,
                $@"{acceptedSet} [UnknownResolutionTypeId] = @Resolution, [ResolvedByUserId] = @UserId, [ResolvedAtUtc] = @Now");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Retry (R33.13): Failed -> Queued with the same Dispatch_Key, approval kept and the attempt
    /// count continuing. The service checks the rule class, approval validity, eligibility,
    /// suppression and the policy before calling this.
    /// </summary>
    public async Task<bool> RetryAsync(int id, int businessId, DateTime nowUtc)
    {
        try
        {
            var rows = await TransitionAsync("[Id] = @Id AND [ApprovedContentHash] IS NOT NULL",
                new[] { new SqlParameter("@Id", id), DateTimeParam("@Now", nowUtc) },
                businessId, new[] { OutreachMessageStatus.Failed }, OutreachMessageStatus.Queued, MessageTransitionKind.Retry,
                "[QueuedAtUtc] = @Now, [NextAttemptAtUtc] = @Now, [StatusReason] = NULL, [HasQuotaReserved] = 0, [LocalSendDate] = NULL");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Re-send: Failed -> Draft on the same row, keeping the Dispatch_Key and AttemptCount and
    /// clearing the approval, so a fresh approval is needed (design, state diagram notes).
    /// </summary>
    public async Task<bool> ResendAsync(int id, int businessId)
    {
        try
        {
            var rows = await TransitionAsync("[Id] = @Id",
                new[] { new SqlParameter("@Id", id) },
                businessId, new[] { OutreachMessageStatus.Failed }, OutreachMessageStatus.Draft, MessageTransitionKind.Resend,
                $"[StatusReason] = NULL, [HasQuotaReserved] = 0, [LocalSendDate] = NULL, {ClearApprovalSet}");
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ core transition

    /// <summary>
    /// Moves every message of the business matching <paramref name="scopeWhere"/> whose status is
    /// in <paramref name="from"/> to <paramref name="to"/>, applying <paramref name="setClause"/>.
    /// For targets Draft, Failed and Cancelled the reserved quota unit of each moved message is
    /// given back in the same transaction. Returns the number of messages moved.
    /// </summary>
    private async Task<int> TransitionAsync(string scopeWhere, SqlParameter[] parameters, int businessId,
        OutreachMessageStatus[] from, OutreachMessageStatus to, MessageTransitionKind kind, string setClause)
    {
        // Same-status edits (Draft content save) are not transitions; only guard real moves.
        MessageStateGuard.EnsureAllowed(from.Where(status => status != to), to, kind);

        var releasesQuota = to is OutreachMessageStatus.Draft or OutreachMessageStatus.Failed or OutreachMessageStatus.Cancelled;
        var quotaSet = releasesQuota ? ", [HasQuotaReserved] = 0" : string.Empty;

        var query = $@"
            DECLARE @Moved TABLE ([SenderAccountId] INT NULL, [ProspectCampaignId] INT NOT NULL,
                                  [LocalSendDate] DATE NULL, [HadQuota] BIT NOT NULL);

            UPDATE [outreach].[OutreachMessage]
            SET [OutreachMessageStatusTypeId] = @ToStatus, {setClause}{quotaSet}, [UpdatedAtUtc] = GETUTCDATE()
            OUTPUT deleted.[SenderAccountId], deleted.[ProspectCampaignId], deleted.[LocalSendDate], deleted.[HasQuotaReserved]
            INTO @Moved
            WHERE [BusinessId] = @BusinessId
              AND [OutreachMessageStatusTypeId] IN ({StatusList(from)})
              AND ({scopeWhere});
            {(releasesQuota ? QuotaReleaseSql : string.Empty)}
            SELECT COUNT(*) FROM @Moved;";

        var allParameters = parameters
            .Append(new SqlParameter("@BusinessId", businessId))
            .Append(new SqlParameter("@ToStatus", (byte)to))
            .ToArray();

        return await InTransactionAsync(async () => await ScalarAsync<int>(query, allParameters));
    }

    /// <summary>Gives back one unit per moved message that held a reservation, on both counters.</summary>
    private const string QuotaReleaseSql = @"
            UPDATE [outreach].[SenderDailyQuota]
            SET [UsedCount] = CASE WHEN [outreach].[SenderDailyQuota].[UsedCount] > ReservedPerSender.[Units]
                                   THEN [outreach].[SenderDailyQuota].[UsedCount] - ReservedPerSender.[Units] ELSE 0 END,
                [UpdatedAtUtc] = GETUTCDATE()
            FROM [outreach].[SenderDailyQuota]
            INNER JOIN (SELECT [SenderAccountId], [LocalSendDate], COUNT(*) AS [Units]
                        FROM @Moved
                        WHERE [HadQuota] = 1 AND [SenderAccountId] IS NOT NULL AND [LocalSendDate] IS NOT NULL
                        GROUP BY [SenderAccountId], [LocalSendDate]) AS ReservedPerSender
                ON [outreach].[SenderDailyQuota].[SenderAccountId] = ReservedPerSender.[SenderAccountId]
               AND [outreach].[SenderDailyQuota].[LocalDate] = ReservedPerSender.[LocalSendDate];

            UPDATE [outreach].[CampaignDailyQuota]
            SET [UsedCount] = CASE WHEN [outreach].[CampaignDailyQuota].[UsedCount] > ReservedPerCampaign.[Units]
                                   THEN [outreach].[CampaignDailyQuota].[UsedCount] - ReservedPerCampaign.[Units] ELSE 0 END,
                [UpdatedAtUtc] = GETUTCDATE()
            FROM [outreach].[CampaignDailyQuota]
            INNER JOIN (SELECT [ProspectCampaignId], [LocalSendDate], COUNT(*) AS [Units]
                        FROM @Moved
                        WHERE [HadQuota] = 1 AND [LocalSendDate] IS NOT NULL
                        GROUP BY [ProspectCampaignId], [LocalSendDate]) AS ReservedPerCampaign
                ON [outreach].[CampaignDailyQuota].[ProspectCampaignId] = ReservedPerCampaign.[ProspectCampaignId]
               AND [outreach].[CampaignDailyQuota].[LocalDate] = ReservedPerCampaign.[LocalSendDate];";

    private static string StatusList(IEnumerable<OutreachMessageStatus> statuses) =>
        string.Join(", ", statuses.Select(status => ((byte)status).ToString()));

    private static string Truncate(string value, int maxLength) =>
        value.Length > maxLength ? value[..maxLength] : value;

    private static string? TruncateOrNull(string? value, int maxLength) =>
        value == null ? null : Truncate(value, maxLength);
}
