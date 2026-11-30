using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[CampaignTestMailbox], the Dry_Run recipients (R23).
/// The 1 to 5 per campaign rule and address validation belong to CampaignOutreachService;
/// addresses arrive here already normalised.
/// </summary>
public class CampaignTestMailboxRepository : OutreachRepositoryBase<CampaignTestMailbox>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ProspectCampaignId], [EmailAddress], [CreatedByUserId], [CreatedAtUtc]";

    public CampaignTestMailboxRepository(DbContext context) : base(context) { }

    public async Task<List<CampaignTestMailbox>> GetForCampaignAsync(int businessId, int campaignId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[CampaignTestMailbox]
                WHERE [outreach].[CampaignTestMailbox].[BusinessId] = @BusinessId
                  AND [outreach].[CampaignTestMailbox].[ProspectCampaignId] = @CampaignId
                ORDER BY [outreach].[CampaignTestMailbox].[Id]";

            return await QueryListAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Adds an address; returns false when it is already configured for the campaign.</summary>
    public async Task<bool> InsertAsync(int businessId, int campaignId, string normalizedAddress, string createdByUserId)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[CampaignTestMailbox] ([BusinessId], [ProspectCampaignId], [EmailAddress], [CreatedByUserId])
                SELECT @BusinessId, @CampaignId, @EmailAddress, @UserId
                WHERE NOT EXISTS (
                    SELECT 1 FROM [outreach].[CampaignTestMailbox] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [outreach].[CampaignTestMailbox].[ProspectCampaignId] = @CampaignId
                      AND [outreach].[CampaignTestMailbox].[EmailAddress] = @EmailAddress)";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId),
                new SqlParameter("@EmailAddress", normalizedAddress),
                new SqlParameter("@UserId", createdByUserId));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Replaces the campaign's whole list in one transaction. Addresses arrive validated and normalised.</summary>
    public async Task ReplaceForCampaignAsync(int businessId, int campaignId, IReadOnlyCollection<string> normalizedAddresses, string userId)
    {
        try
        {
            await InTransactionAsync(async () =>
            {
                await ExecuteAsync(@"
                    DELETE FROM [outreach].[CampaignTestMailbox]
                    WHERE [BusinessId] = @BusinessId AND [ProspectCampaignId] = @CampaignId",
                    new SqlParameter("@BusinessId", businessId),
                    new SqlParameter("@CampaignId", campaignId));

                foreach (var address in normalizedAddresses)
                {
                    await ExecuteAsync(@"
                        INSERT INTO [outreach].[CampaignTestMailbox] ([BusinessId], [ProspectCampaignId], [EmailAddress], [CreatedByUserId])
                        VALUES (@BusinessId, @CampaignId, @EmailAddress, @UserId)",
                        new SqlParameter("@BusinessId", businessId),
                        new SqlParameter("@CampaignId", campaignId),
                        new SqlParameter("@EmailAddress", address),
                        new SqlParameter("@UserId", userId));
                }

                return true;
            });
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<bool> DeleteAsync(int id, int businessId, int campaignId)
    {
        try
        {
            const string query = @"
                DELETE FROM [outreach].[CampaignTestMailbox]
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId AND [ProspectCampaignId] = @CampaignId";

            var rows = await ExecuteAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@CampaignId", campaignId));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}
