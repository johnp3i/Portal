using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Daily quota counters for [outreach].[SenderDailyQuota] and [outreach].[CampaignDailyQuota] (R14).
/// The account counter is the shared Daily_Cap, the campaign counter each campaign's own limit;
/// both are reserved together so the lowest wins. LocalDate is the day in the sender's IANA
/// timezone. Callers run reservation inside the claim transaction (design flow 3).
/// </summary>
public class OutreachQuotaRepository : OutreachRepositoryBase<SenderDailyQuota>
{
    public OutreachQuotaRepository(DbContext context) : base(context) { }

    /// <summary>
    /// Reserves one unit on the account counter and one on the campaign counter. Returns false,
    /// with neither counter changed, when either limit is already reached.
    /// <paramref name="accountLimit"/> = MIN(DailyCap, platform MaxDailyCap);
    /// <paramref name="campaignLimit"/> = MIN(EmailDailyLimit, platform MaxDailyCap).
    /// </summary>
    public async Task<bool> TryReserveAsync(int senderAccountId, int campaignId, DateOnly localDate, int accountLimit, int campaignLimit)
    {
        try
        {
            const string query = @"
                -- ensure rows (design flow 3, claim step 3)
                INSERT INTO [outreach].[SenderDailyQuota] ([SenderAccountId], [LocalDate], [UsedCount])
                SELECT @SenderAccountId, @LocalDate, 0
                WHERE NOT EXISTS (
                    SELECT 1 FROM [outreach].[SenderDailyQuota] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [outreach].[SenderDailyQuota].[SenderAccountId] = @SenderAccountId
                      AND [outreach].[SenderDailyQuota].[LocalDate] = @LocalDate);

                INSERT INTO [outreach].[CampaignDailyQuota] ([ProspectCampaignId], [LocalDate], [UsedCount])
                SELECT @CampaignId, @LocalDate, 0
                WHERE NOT EXISTS (
                    SELECT 1 FROM [outreach].[CampaignDailyQuota] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [outreach].[CampaignDailyQuota].[ProspectCampaignId] = @CampaignId
                      AND [outreach].[CampaignDailyQuota].[LocalDate] = @LocalDate);

                UPDATE [outreach].[SenderDailyQuota]
                SET [UsedCount] = [UsedCount] + 1, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [SenderAccountId] = @SenderAccountId AND [LocalDate] = @LocalDate
                  AND [UsedCount] < @AccountLimit;

                IF @@ROWCOUNT = 0
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END

                UPDATE [outreach].[CampaignDailyQuota]
                SET [UsedCount] = [UsedCount] + 1, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [ProspectCampaignId] = @CampaignId AND [LocalDate] = @LocalDate
                  AND [UsedCount] < @CampaignLimit;

                IF @@ROWCOUNT = 0
                BEGIN
                    -- campaign limit reached: give back the account unit taken above
                    UPDATE [outreach].[SenderDailyQuota]
                    SET [UsedCount] = [UsedCount] - 1, [UpdatedAtUtc] = GETUTCDATE()
                    WHERE [SenderAccountId] = @SenderAccountId AND [LocalDate] = @LocalDate AND [UsedCount] > 0;

                    SELECT CAST(0 AS BIT);
                    RETURN;
                END

                SELECT CAST(1 AS BIT);";

            return await InTransactionAsync(async () => await ScalarAsync<bool>(query,
                new SqlParameter("@SenderAccountId", senderAccountId),
                new SqlParameter("@CampaignId", campaignId),
                DateParam("@LocalDate", localDate),
                new SqlParameter("@AccountLimit", accountLimit),
                new SqlParameter("@CampaignLimit", campaignLimit)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Gives back one reserved unit on both counters (definite Failed, or a reservation that moves
    /// to a new local day). Never goes below zero.
    /// </summary>
    public async Task ReleaseAsync(int senderAccountId, int campaignId, DateOnly localDate)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[SenderDailyQuota]
                SET [UsedCount] = [UsedCount] - 1, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [SenderAccountId] = @SenderAccountId AND [LocalDate] = @LocalDate AND [UsedCount] > 0;

                UPDATE [outreach].[CampaignDailyQuota]
                SET [UsedCount] = [UsedCount] - 1, [UpdatedAtUtc] = GETUTCDATE()
                WHERE [ProspectCampaignId] = @CampaignId AND [LocalDate] = @LocalDate AND [UsedCount] > 0;";

            await InTransactionAsync(async () => await ExecuteAsync(query,
                new SqlParameter("@SenderAccountId", senderAccountId),
                new SqlParameter("@CampaignId", campaignId),
                DateParam("@LocalDate", localDate)));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<int> GetSenderUsedAsync(int senderAccountId, DateOnly localDate)
    {
        try
        {
            const string query = @"
                SELECT [outreach].[SenderDailyQuota].[UsedCount]
                FROM [outreach].[SenderDailyQuota]
                WHERE [outreach].[SenderDailyQuota].[SenderAccountId] = @SenderAccountId
                  AND [outreach].[SenderDailyQuota].[LocalDate] = @LocalDate";

            return await ScalarAsync<int>(query,
                new SqlParameter("@SenderAccountId", senderAccountId),
                DateParam("@LocalDate", localDate));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<int> GetCampaignUsedAsync(int campaignId, DateOnly localDate)
    {
        try
        {
            const string query = @"
                SELECT [outreach].[CampaignDailyQuota].[UsedCount]
                FROM [outreach].[CampaignDailyQuota]
                WHERE [outreach].[CampaignDailyQuota].[ProspectCampaignId] = @CampaignId
                  AND [outreach].[CampaignDailyQuota].[LocalDate] = @LocalDate";

            return await ScalarAsync<int>(query,
                new SqlParameter("@CampaignId", campaignId),
                DateParam("@LocalDate", localDate));
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
