using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>A prospect the retention job would anonymise (R26.1).</summary>
public record RetentionCandidate(int ProspectId, int BusinessId, int CampaignId, string CampaignName, string Name, string? Email,
    DateTime CreatedAtUtc, DateTime? LastAcceptedAtUtc);

/// <summary>
/// Raw-SQL repository for [outreach].[ProspectAnonymisation] (R26.3, R26.15): which prospects were
/// anonymised, why and by whom. The anonymisation itself is done by the anonymiser in one transaction.
/// </summary>
public class ProspectAnonymisationRepository : OutreachRepositoryBase<ProspectAnonymisation>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ProspectId], [AnonymisationReasonTypeId], [IsIdentityRemoved], [ActedByUserId], [UpdatedAtUtc], [CreatedAtUtc]";

    public ProspectAnonymisationRepository(DbContext context) : base(context) { }

    public async Task<ProspectAnonymisation?> GetAsync(int businessId, int prospectId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[ProspectAnonymisation]
                WHERE [outreach].[ProspectAnonymisation].[BusinessId] = @BusinessId
                  AND [outreach].[ProspectAnonymisation].[ProspectId] = @ProspectId";

            return await QuerySingleAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Prospects whose retention period has run out and that nothing protects (R26.1, R26.4): not
    /// anonymised yet, no reply outcome, not converted, no retention hold. A prospect with no real
    /// accepted email is due when it is older than the cut-off for uncontacted ones; one with a real
    /// accepted email is due when its last accepted email is older than the other cut-off. Dry-run
    /// emails never count as contact. <paramref name="businessId"/> null scans every business (the job).
    /// </summary>
    public async Task<List<RetentionCandidate>> FindRetentionCandidatesAsync(int? businessId, DateTime uncontactedCutoffUtc,
        DateTime contactedCutoffUtc, int take)
    {
        try
        {
            const string query = @"
                SELECT TOP (@Take)
                       [sales].[Prospect].[Id], [sales].[Prospect].[BusinessId], [sales].[Prospect].[ProspectCampaignId],
                       [sales].[ProspectCampaign].[Name], [sales].[Prospect].[Name], [sales].[Prospect].[Email],
                       [sales].[Prospect].[CreatedAtUtc], LastAccepted.[LastAcceptedAtUtc]
                FROM [sales].[Prospect]
                INNER JOIN [sales].[ProspectCampaign] ON [sales].[ProspectCampaign].[Id] = [sales].[Prospect].[ProspectCampaignId]
                LEFT JOIN [outreach].[ProspectEligibility] ON [outreach].[ProspectEligibility].[ProspectId] = [sales].[Prospect].[Id]
                LEFT JOIN (
                    SELECT [outreach].[OutreachMessage].[ProspectId] AS [ProspectId], MAX([outreach].[OutreachMessage].[AcceptedAtUtc]) AS [LastAcceptedAtUtc]
                    FROM [outreach].[OutreachMessage]
                    WHERE [outreach].[OutreachMessage].[IsDryRun] = 0
                      AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Accepted
                      AND [outreach].[OutreachMessage].[AcceptedAtUtc] IS NOT NULL
                    GROUP BY [outreach].[OutreachMessage].[ProspectId]
                ) AS LastAccepted ON LastAccepted.[ProspectId] = [sales].[Prospect].[Id]
                WHERE (@BusinessId IS NULL OR [sales].[Prospect].[BusinessId] = @BusinessId)
                  AND [sales].[ProspectCampaign].[OutreachChannelTypeId] = @EmailChannel
                  AND [sales].[Prospect].[ConvertedLeadRequestId] IS NULL
                  AND [sales].[Prospect].[Status] <> @Converted
                  AND COALESCE([outreach].[ProspectEligibility].[IsRetentionHold], 0) = 0
                  AND NOT EXISTS (SELECT 1 FROM [outreach].[ProspectAnonymisation]
                                  WHERE [outreach].[ProspectAnonymisation].[ProspectId] = [sales].[Prospect].[Id]
                                    AND [outreach].[ProspectAnonymisation].[IsIdentityRemoved] = 1)
                  AND NOT EXISTS (SELECT 1 FROM [outreach].[OutcomeRecord]
                                  WHERE [outreach].[OutcomeRecord].[ProspectId] = [sales].[Prospect].[Id]
                                    AND [outreach].[OutcomeRecord].[OutcomeTypeId] BETWEEN @FirstReply AND @LastReply
                                    AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] <> @Rejected)
                  -- A reply the reader found counts as engagement even before an outcome is recorded (phase D).
                  AND NOT EXISTS (SELECT 1 FROM [outreach].[OutreachMessage]
                                  WHERE [outreach].[OutreachMessage].[ProspectId] = [sales].[Prospect].[Id]
                                    AND [outreach].[OutreachMessage].[IsReplyReceived] = 1
                                    AND [outreach].[OutreachMessage].[IsDryRun] = 0)
                  AND (   (LastAccepted.[LastAcceptedAtUtc] IS NULL AND [sales].[Prospect].[CreatedAtUtc] < @UncontactedCutoff)
                       OR (LastAccepted.[LastAcceptedAtUtc] IS NOT NULL AND LastAccepted.[LastAcceptedAtUtc] < @ContactedCutoff))
                ORDER BY [sales].[Prospect].[Id]";

            return await ReadAsync(query,
                reader => new RetentionCandidate(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3),
                    reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetDateTime(6),
                    reader.IsDBNull(7) ? null : reader.GetDateTime(7)),
                new SqlParameter("@Take", take),
                new SqlParameter("@BusinessId", Db(businessId)),
                new SqlParameter("@EmailChannel", (byte)OutreachChannel.Email),
                new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted),
                new SqlParameter("@Converted", (byte)5),
                new SqlParameter("@FirstReply", (byte)OutcomeType.PositiveReply),
                new SqlParameter("@LastReply", (byte)OutcomeType.NegativeReply),
                new SqlParameter("@Rejected", (byte)OutcomeReviewStatus.Rejected),
                DateTimeParam("@UncontactedCutoff", uncontactedCutoffUtc),
                DateTimeParam("@ContactedCutoff", contactedCutoffUtc));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Disqualified prospects whose research data has not been cleared yet (R26.15): no record at all, no
    /// retention hold. A prospect that was anonymised in full has a record and is left out.
    /// </summary>
    public async Task<List<(int BusinessId, int ProspectId)>> FindDisqualifiedForResearchClearingAsync(int take)
    {
        try
        {
            const string query = @"
                SELECT TOP (@Take) [sales].[Prospect].[BusinessId], [sales].[Prospect].[Id]
                FROM [sales].[Prospect]
                INNER JOIN [sales].[ProspectCampaign] ON [sales].[ProspectCampaign].[Id] = [sales].[Prospect].[ProspectCampaignId]
                LEFT JOIN [outreach].[ProspectEligibility] ON [outreach].[ProspectEligibility].[ProspectId] = [sales].[Prospect].[Id]
                WHERE [sales].[Prospect].[Status] = @Disqualified
                  AND [sales].[ProspectCampaign].[OutreachChannelTypeId] = @EmailChannel
                  AND COALESCE([outreach].[ProspectEligibility].[IsRetentionHold], 0) = 0
                  AND NOT EXISTS (SELECT 1 FROM [outreach].[ProspectAnonymisation]
                                  WHERE [outreach].[ProspectAnonymisation].[ProspectId] = [sales].[Prospect].[Id])
                ORDER BY [sales].[Prospect].[Id]";

            return await ReadAsync(query, reader => (reader.GetInt32(0), reader.GetInt32(1)),
                new SqlParameter("@Take", take), new SqlParameter("@Disqualified", (byte)6),
                new SqlParameter("@EmailChannel", (byte)OutreachChannel.Email));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>True when the prospect exists in the business.</summary>
    public async Task<bool> ProspectExistsAsync(int businessId, int prospectId)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*) FROM [sales].[Prospect]
                WHERE [sales].[Prospect].[Id] = @ProspectId AND [sales].[Prospect].[BusinessId] = @BusinessId";
            return await ScalarAsync<int>(query, new SqlParameter("@BusinessId", businessId), new SqlParameter("@ProspectId", prospectId)) > 0;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Messages of the prospect that the mail server is receiving right now.</summary>
    public async Task<int> CountSendingAsync(int businessId, int prospectId)
    {
        try
        {
            const string query = @"
                SELECT COUNT(*) FROM [outreach].[OutreachMessage] WITH (UPDLOCK)
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectId] = @ProspectId
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Sending";
            return await ScalarAsync<int>(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@Sending", (byte)OutreachMessageStatus.Sending));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Wipes everything that identifies the person and the content of the emails (R26.3), keeping the
    /// prospect, message, outcome and attribution rows as anonymous facts. Before the recipient address is
    /// blanked, an opt-out that the opt-out page or a reply recorded only on the suppression list gets an
    /// opt-out outcome, so the report still counts it. The caller runs this inside a transaction, after
    /// cancelling the unsent messages. The suppression entry is not touched.
    /// </summary>
    public async Task WipeIdentityAsync(int businessId, int prospectId)
    {
        try
        {
            const string script = @"
                INSERT INTO [outreach].[OutcomeRecord]
                    ([BusinessId], [ProspectId], [ProspectCampaignId], [OutcomeTypeId], [RecordedByUserId], [IsAutoRecorded], [OutcomeReviewStatusTypeId])
                SELECT DISTINCT [outreach].[OutreachMessage].[BusinessId], [outreach].[OutreachMessage].[ProspectId],
                       [outreach].[OutreachMessage].[ProspectCampaignId], @OptOutOutcome, NULL, 1, 0 /* OutcomeReviewStatus.NotRequired */
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectId] = @ProspectId
                  AND [outreach].[OutreachMessage].[IsDryRun] = 0
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Accepted
                  AND EXISTS (SELECT 1 FROM [outreach].[Suppression]
                              WHERE [outreach].[Suppression].[BusinessId] = @BusinessId
                                AND [outreach].[Suppression].[SuppressionKeyTypeId] = @AddressKey
                                AND [outreach].[Suppression].[KeyValue] = [outreach].[OutreachMessage].[RecipientAddress]
                                AND [outreach].[Suppression].[SuppressionSourceTypeId] IN (@OptOutPage, @Reply))
                  AND NOT EXISTS (SELECT 1 FROM [outreach].[OutcomeRecord]
                                  WHERE [outreach].[OutcomeRecord].[ProspectId] = @ProspectId
                                    AND [outreach].[OutcomeRecord].[ProspectCampaignId] = [outreach].[OutreachMessage].[ProspectCampaignId]
                                    AND [outreach].[OutcomeRecord].[OutcomeTypeId] = @OptOutOutcome);

                UPDATE [outreach].[SendAttempt]
                SET [ResponseText] = NULL
                FROM [outreach].[SendAttempt]
                INNER JOIN [outreach].[OutreachMessage] ON [outreach].[OutreachMessage].[Id] = [outreach].[SendAttempt].[OutreachMessageId]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId AND [outreach].[OutreachMessage].[ProspectId] = @ProspectId;

                UPDATE [outreach].[OutreachMessage]
                SET [RecipientAddress] = N'', [Subject] = N'', [Body] = N'', [MessageIdHeader] = NULL, [SmtpResponseText] = NULL,
                    [ApprovedContentHash] = NULL, [StatusReason] = NULL, [FailedConditions] = NULL,
                    [OptOutToken] = 'erased-' + REPLACE(CONVERT(VARCHAR(36), NEWID()), '-', ''),
                    [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId;

                -- Phase D: what the inbox reader kept of the person's messages. The UID key stays, so a message seen
                -- again is still recognised and never applied twice; the classification and status code stay for the figures.
                UPDATE [outreach].[InboundMessage]
                SET [FromAddress] = NULL, [InboundMessageIdHeader] = NULL
                FROM [outreach].[InboundMessage]
                INNER JOIN [outreach].[OutreachMessage] ON [outreach].[OutreachMessage].[Id] = [outreach].[InboundMessage].[OutreachMessageId]
                WHERE [outreach].[InboundMessage].[BusinessId] = @BusinessId AND [outreach].[OutreachMessage].[ProspectId] = @ProspectId;

                UPDATE [outreach].[OutcomeRecord]
                SET [Note] = NULL, [ReviewReason] = NULL
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId;

                UPDATE [outreach].[ProspectAttribution]
                SET [Note] = NULL
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId;

                UPDATE [outreach].[ProspectEligibility]
                SET [EligibilityEvidenceUrl] = NULL, [VerifiedPageUrl] = NULL, [DomainOverrideReason] = NULL, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId;

                UPDATE [sales].[ActivitySelfEvaluation]
                SET [Observations] = NULL, [Strengths] = NULL, [NextImprovement] = NULL, [PreCallObjective] = NULL, [PreCallFocus] = NULL
                WHERE [BusinessId] = @BusinessId
                  AND [ProspectActivityId] IN (SELECT [sales].[ProspectActivity].[Id] FROM [sales].[ProspectActivity]
                                               WHERE [sales].[ProspectActivity].[ProspectId] = @ProspectId);

                UPDATE [sales].[ProspectActivity]
                SET [Outcome] = NULL, [Notes] = NULL, [NextAction] = NULL, [NextActionContactName] = NULL,
                    [NextActionPhone] = NULL, [NextActionEmail] = NULL
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId;

                UPDATE [sales].[Prospect]
                SET [Name] = N'Erased prospect', [Location] = NULL, [PublicContactRole] = NULL, [Phone] = NULL, [Email] = NULL,
                    [NormalizedEmail] = NULL, [Website] = NULL, [PublicEvidence] = NULL, [WhyFit] = NULL, [ResearchSourceUrl] = NULL,
                    [RecommendedFirstContact] = NULL, [NextAction] = NULL, [NextActionDate] = NULL, [NextActionTime] = NULL,
                    [NextActionContactName] = NULL, [NextActionPhone] = NULL, [NextActionEmail] = NULL, [ImportRowId] = NULL
                WHERE [Id] = @ProspectId AND [BusinessId] = @BusinessId;";

            await ExecuteAsync(script,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@OptOutOutcome", (byte)OutcomeType.OptOut),
                new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted),
                new SqlParameter("@AddressKey", (byte)SuppressionKeyType.Address),
                new SqlParameter("@OptOutPage", (byte)SuppressionSource.OptOutPage),
                new SqlParameter("@Reply", (byte)SuppressionSource.Reply));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Clears only the research data of a disqualified prospect (R26.15). The name, address and the
    /// messages stay, so the address is still recognised and never contacted again.
    /// </summary>
    public async Task ClearResearchDataAsync(int businessId, int prospectId)
    {
        try
        {
            const string script = @"
                UPDATE [outreach].[ProspectEligibility]
                SET [EligibilityEvidenceUrl] = NULL, [VerifiedPageUrl] = NULL, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [BusinessId] = @BusinessId AND [ProspectId] = @ProspectId;

                UPDATE [sales].[Prospect]
                SET [PublicEvidence] = NULL, [WhyFit] = NULL, [ResearchSourceUrl] = NULL, [RecommendedFirstContact] = NULL,
                    [PublicContactRole] = NULL, [Location] = NULL
                WHERE [Id] = @ProspectId AND [BusinessId] = @BusinessId;";

            await ExecuteAsync(script, new SqlParameter("@BusinessId", businessId), new SqlParameter("@ProspectId", prospectId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Records the anonymisation of a prospect. A row for research-only clearing is upgraded when the
    /// prospect is later anonymised in full; a fully anonymised row is never downgraded.
    /// </summary>
    public async Task UpsertAsync(int businessId, int prospectId, AnonymisationReason reason, bool isIdentityRemoved, string? actedByUserId)
    {
        try
        {
            const string query = @"
                MERGE [outreach].[ProspectAnonymisation] WITH (HOLDLOCK) AS target
                USING (SELECT @ProspectId AS [ProspectId]) AS source
                ON target.[ProspectId] = source.[ProspectId] AND target.[BusinessId] = @BusinessId
                WHEN MATCHED AND target.[IsIdentityRemoved] = 0 AND @IsIdentityRemoved = 1 THEN
                    UPDATE SET [AnonymisationReasonTypeId] = @Reason, [IsIdentityRemoved] = 1,
                               [ActedByUserId] = @UserId, [UpdatedAtUtc] = GETUTCDATE()
                WHEN NOT MATCHED THEN
                    INSERT ([BusinessId], [ProspectId], [AnonymisationReasonTypeId], [IsIdentityRemoved], [ActedByUserId])
                    VALUES (@BusinessId, @ProspectId, @Reason, @IsIdentityRemoved, @UserId);";

            await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProspectId", prospectId),
                new SqlParameter("@Reason", (byte)reason),
                new SqlParameter("@IsIdentityRemoved", isIdentityRemoved),
                new SqlParameter("@UserId", Db(actedByUserId)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
