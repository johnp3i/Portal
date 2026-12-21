using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>Subject and intensity of one campaign, for the group comparison (R27.25).</summary>
public record CampaignComparisonRow(int CampaignId, int DistinctSubjects, string? Subject, int? EmailDailyLimit, int? SenderDailyCap);

/// <summary>
/// Read-only queries of the email results and the group report (task 23.3, R27). Every query reads
/// real messages only (IsDryRun = 0, R27.9) and is scoped by the explicit businessId and a list of
/// campaign ids passed as parameters. The figures themselves are worked out by
/// <see cref="OutreachReportCalculator"/>, so the counting rules live in one tested place.
/// </summary>
public class OutreachReportRepository : OutreachRepositoryBase<OutreachMessage>
{
    public OutreachReportRepository(DbContext context) : base(context) { }

    public async Task<ReportData> GetDataAsync(int businessId, IReadOnlyCollection<int> campaignIds)
    {
        try
        {
            if (campaignIds.Count == 0)
                return new ReportData();

            ReportContactRow MapContact(System.Data.Common.DbDataReader reader) =>
                new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetDateTime(3));
            ReportProspectFlagRow MapFlag(System.Data.Common.DbDataReader reader) => new(reader.GetInt32(0), reader.GetInt32(1));

            var (inList, campaignParameters) = CampaignList(campaignIds);

            var contacts = await ReadAsync($@"
                SELECT [outreach].[OutreachMessage].[ProspectCampaignId], [outreach].[OutreachMessage].[ProspectId],
                       COUNT(*), MIN([outreach].[OutreachMessage].[AcceptedAtUtc])
                FROM [outreach].[OutreachMessage]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectCampaignId] IN ({inList})
                  AND [outreach].[OutreachMessage].[IsDryRun] = 0
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Accepted
                  AND [outreach].[OutreachMessage].[AcceptedAtUtc] IS NOT NULL
                GROUP BY [outreach].[OutreachMessage].[ProspectCampaignId], [outreach].[OutreachMessage].[ProspectId]",
                MapContact, With(businessId, campaignParameters, new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted)));

            var outcomes = await ReadAsync($@"
                SELECT [outreach].[OutcomeRecord].[ProspectCampaignId], [outreach].[OutcomeRecord].[ProspectId],
                       [outreach].[OutcomeRecord].[OutcomeTypeId]
                FROM [outreach].[OutcomeRecord]
                WHERE [outreach].[OutcomeRecord].[BusinessId] = @BusinessId
                  AND [outreach].[OutcomeRecord].[ProspectCampaignId] IN ({inList})
                  AND [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] <> @Rejected",
                reader => new ReportOutcomeRow(reader.GetInt32(0), reader.GetInt32(1), (OutcomeType)reader.GetByte(2)),
                With(businessId, campaignParameters, new SqlParameter("@Rejected", (byte)OutcomeReviewStatus.Rejected)));

            var failedHardBounces = await ReadAsync($@"
                SELECT DISTINCT [outreach].[OutreachMessage].[ProspectCampaignId], [outreach].[OutreachMessage].[ProspectId]
                FROM [outreach].[OutreachMessage]
                INNER JOIN [outreach].[DeliveryFailureRule]
                        ON [outreach].[DeliveryFailureRule].[Id] = [outreach].[OutreachMessage].[LastDeliveryFailureRuleId]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectCampaignId] IN ({inList})
                  AND [outreach].[OutreachMessage].[IsDryRun] = 0
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Failed
                  AND [outreach].[DeliveryFailureRule].[IsHardBounce] = 1",
                MapFlag, With(businessId, campaignParameters, new SqlParameter("@Failed", (byte)OutreachMessageStatus.Failed)));

            // Opt-outs from the page write no outcome, so they come from the suppression list: an
            // address entry from the page or by reply for a prospect the campaign really emailed.
            var optOutSuppressions = await ReadAsync($@"
                SELECT DISTINCT [outreach].[OutreachMessage].[ProspectCampaignId], [outreach].[OutreachMessage].[ProspectId]
                FROM [outreach].[OutreachMessage]
                INNER JOIN [outreach].[Suppression]
                        ON [outreach].[Suppression].[BusinessId] = [outreach].[OutreachMessage].[BusinessId]
                       AND [outreach].[Suppression].[SuppressionKeyTypeId] = @AddressKey
                       AND [outreach].[Suppression].[KeyValue] = [outreach].[OutreachMessage].[RecipientAddress]
                WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                  AND [outreach].[OutreachMessage].[ProspectCampaignId] IN ({inList})
                  AND [outreach].[OutreachMessage].[IsDryRun] = 0
                  AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Accepted
                  AND [outreach].[Suppression].[SuppressionSourceTypeId] IN (@OptOutPage, @Reply)",
                MapFlag, With(businessId, campaignParameters,
                    new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted),
                    new SqlParameter("@AddressKey", (byte)SuppressionKeyType.Address),
                    new SqlParameter("@OptOutPage", (byte)SuppressionSource.OptOutPage),
                    new SqlParameter("@Reply", (byte)SuppressionSource.Reply)));

            var attributions = await ReadAsync($@"
                SELECT [outreach].[ProspectAttribution].[ProspectId], [outreach].[ProspectAttribution].[TrialRegistrations],
                       [outreach].[ProspectAttribution].[ActivatedTrials], [outreach].[ProspectAttribution].[PaidSubscriptions]
                FROM [outreach].[ProspectAttribution]
                WHERE [outreach].[ProspectAttribution].[BusinessId] = @BusinessId
                  AND [outreach].[ProspectAttribution].[ProspectId] IN (
                      SELECT [outreach].[OutreachMessage].[ProspectId]
                      FROM [outreach].[OutreachMessage]
                      WHERE [outreach].[OutreachMessage].[BusinessId] = @BusinessId
                        AND [outreach].[OutreachMessage].[ProspectCampaignId] IN ({inList})
                        AND [outreach].[OutreachMessage].[IsDryRun] = 0
                        AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] = @Accepted)",
                reader => new ReportAttributionRow(reader.GetInt32(0),
                    reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetInt32(3)),
                With(businessId, campaignParameters, new SqlParameter("@Accepted", (byte)OutreachMessageStatus.Accepted)));

            return new ReportData
            {
                Contacts = contacts,
                Outcomes = outcomes,
                FailedHardBounces = failedHardBounces,
                OptOutSuppressions = optOutSuppressions,
                Attributions = attributions
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// The initial subject (or how many distinct ones, real first emails only), the campaign daily
    /// limit (null = default) and the sender's daily cap of each campaign, for the comparison.
    /// </summary>
    public async Task<List<CampaignComparisonRow>> GetComparisonAsync(int businessId, IReadOnlyCollection<int> campaignIds)
    {
        try
        {
            if (campaignIds.Count == 0)
                return new List<CampaignComparisonRow>();

            var (inList, campaignParameters) = CampaignList(campaignIds);
            return await ReadAsync($@"
                SELECT [sales].[ProspectCampaign].[Id], Subjects.[DistinctSubjects], Subjects.[AnySubject],
                       [outreach].[CampaignLimit].[EmailDailyLimit], [outreach].[SenderAccount].[DailyCap]
                FROM [sales].[ProspectCampaign]
                OUTER APPLY (
                    SELECT COUNT(DISTINCT [outreach].[OutreachMessage].[Subject]) AS [DistinctSubjects],
                           MIN([outreach].[OutreachMessage].[Subject]) AS [AnySubject]
                    FROM [outreach].[OutreachMessage]
                    WHERE [outreach].[OutreachMessage].[BusinessId] = [sales].[ProspectCampaign].[BusinessId]
                      AND [outreach].[OutreachMessage].[ProspectCampaignId] = [sales].[ProspectCampaign].[Id]
                      AND [outreach].[OutreachMessage].[MessageSequence] = 1
                      AND [outreach].[OutreachMessage].[IsDryRun] = 0
                      AND [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] <> @Cancelled
                ) AS Subjects
                LEFT JOIN [outreach].[CampaignLimit]
                       ON [outreach].[CampaignLimit].[ProspectCampaignId] = [sales].[ProspectCampaign].[Id]
                      AND [outreach].[CampaignLimit].[BusinessId] = [sales].[ProspectCampaign].[BusinessId]
                LEFT JOIN [outreach].[SenderAccount] ON [outreach].[SenderAccount].[Id] = [sales].[ProspectCampaign].[SenderAccountId]
                WHERE [sales].[ProspectCampaign].[BusinessId] = @BusinessId
                  AND [sales].[ProspectCampaign].[Id] IN ({inList})",
                reader => new CampaignComparisonRow(reader.GetInt32(0),
                    reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    reader.IsDBNull(4) ? null : reader.GetInt32(4)),
                With(businessId, campaignParameters, new SqlParameter("@Cancelled", (byte)OutreachMessageStatus.Cancelled)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>"@C0, @C1, ..." and the matching parameter values; ids are never inlined into the SQL.</summary>
    private static (string InList, List<(string Name, int Value)> Parameters) CampaignList(IReadOnlyCollection<int> campaignIds)
    {
        var parameters = campaignIds.Distinct().Select((id, index) => ("@C" + index, id)).ToList();
        return (string.Join(", ", parameters.Select(parameter => parameter.Item1)), parameters);
    }

    // A SqlParameter belongs to one command, so every query gets fresh instances.
    private static SqlParameter[] With(int businessId, List<(string Name, int Value)> campaignParameters, params SqlParameter[] extra) =>
        campaignParameters.Select(parameter => new SqlParameter(parameter.Name, parameter.Value))
            .Append(new SqlParameter("@BusinessId", businessId))
            .Concat(extra)
            .ToArray();
}
