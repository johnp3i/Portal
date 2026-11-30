using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raw-SQL repository for [outreach].[OutreachProfile] (R4). Validation and approval invalidation
/// on edit belong to OutreachProfileService.
/// </summary>
public class OutreachProfileRepository : OutreachRepositoryBase<OutreachProfile>
{
    public const string SelectColumns = @"
        [Id], [BusinessId], [ProfileName], [PlatformName], [LegalEntityName], [RegistrationJurisdiction],
        [RegisteredOfficeAddress], [PrivacyNoticeUrl], [ContactEmail], [ProductUrl], [OptOutWording],
        [OptOutBaseUrl], [UpdatedAtUtc], [CreatedAtUtc]";

    public OutreachProfileRepository(DbContext context) : base(context) { }

    public async Task<OutreachProfile?> GetByIdAsync(int id, int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutreachProfile]
                WHERE [outreach].[OutreachProfile].[Id] = @Id
                  AND [outreach].[OutreachProfile].[BusinessId] = @BusinessId";

            return await QuerySingleAsync(query,
                new SqlParameter("@Id", id),
                new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<OutreachProfile>> GetAllForBusinessAsync(int businessId)
    {
        try
        {
            var query = $@"
                SELECT {SelectColumns}
                FROM [outreach].[OutreachProfile]
                WHERE [outreach].[OutreachProfile].[BusinessId] = @BusinessId
                ORDER BY [outreach].[OutreachProfile].[ProfileName]";

            return await QueryListAsync(query, new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<int> InsertAsync(OutreachProfile entity)
    {
        try
        {
            const string query = @"
                INSERT INTO [outreach].[OutreachProfile]
                    ([BusinessId], [ProfileName], [PlatformName], [LegalEntityName], [RegistrationJurisdiction],
                     [RegisteredOfficeAddress], [PrivacyNoticeUrl], [ContactEmail], [ProductUrl], [OptOutWording], [OptOutBaseUrl])
                VALUES
                    (@BusinessId, @ProfileName, @PlatformName, @LegalEntityName, @RegistrationJurisdiction,
                     @RegisteredOfficeAddress, @PrivacyNoticeUrl, @ContactEmail, @ProductUrl, @OptOutWording, @OptOutBaseUrl);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            return await ScalarAsync<int>(query, BuildParameters(entity, includeId: false));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<bool> UpdateAsync(OutreachProfile entity)
    {
        try
        {
            const string query = @"
                UPDATE [outreach].[OutreachProfile]
                SET [ProfileName] = @ProfileName,
                    [PlatformName] = @PlatformName,
                    [LegalEntityName] = @LegalEntityName,
                    [RegistrationJurisdiction] = @RegistrationJurisdiction,
                    [RegisteredOfficeAddress] = @RegisteredOfficeAddress,
                    [PrivacyNoticeUrl] = @PrivacyNoticeUrl,
                    [ContactEmail] = @ContactEmail,
                    [ProductUrl] = @ProductUrl,
                    [OptOutWording] = @OptOutWording,
                    [OptOutBaseUrl] = @OptOutBaseUrl,
                    [UpdatedAtUtc] = GETUTCDATE()
                WHERE [Id] = @Id AND [BusinessId] = @BusinessId";

            var rows = await ExecuteAsync(query, BuildParameters(entity, includeId: true));
            return rows == 1;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// The registration number shown in the footer and on the opt-out page, read at render time
    /// from the business profile (R4.2). Null when there is no profile row.
    /// </summary>
    public async Task<string?> GetCompanyRegistrationNumberAsync(int businessId)
    {
        try
        {
            const string query = @"
                SELECT TOP (1) [portal].[BusinessProfile].[CompanyRegistrationNumber]
                FROM [portal].[BusinessProfile]
                WHERE [portal].[BusinessProfile].[BusinessId] = @BusinessId";

            return await ScalarAsync<string>(query, new SqlParameter("@BusinessId", businessId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sender accounts used by the business's campaigns that reference the profile (R24.9).</summary>
    public async Task<List<int>> GetSenderAccountIdsUsingProfileAsync(int businessId, int outreachProfileId)
    {
        try
        {
            const string query = @"
                SELECT DISTINCT [sales].[ProspectCampaign].[SenderAccountId]
                FROM [sales].[ProspectCampaign]
                WHERE [sales].[ProspectCampaign].[BusinessId] = @BusinessId
                  AND [sales].[ProspectCampaign].[OutreachProfileId] = @ProfileId
                  AND [sales].[ProspectCampaign].[SenderAccountId] IS NOT NULL";

            return await ReadAsync(query, reader => reader.GetInt32(0),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProfileId", outreachProfileId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Campaigns of the business that reference the profile.</summary>
    public async Task<List<int>> GetCampaignIdsUsingProfileAsync(int businessId, int outreachProfileId)
    {
        try
        {
            const string query = @"
                SELECT [sales].[ProspectCampaign].[Id]
                FROM [sales].[ProspectCampaign]
                WHERE [sales].[ProspectCampaign].[BusinessId] = @BusinessId
                  AND [sales].[ProspectCampaign].[OutreachProfileId] = @ProfileId";

            return await ReadAsync(query, reader => reader.GetInt32(0),
                new SqlParameter("@BusinessId", businessId),
                new SqlParameter("@ProfileId", outreachProfileId));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static SqlParameter[] BuildParameters(OutreachProfile entity, bool includeId)
    {
        var parameters = new List<SqlParameter>
        {
            new("@BusinessId", entity.BusinessId),
            new("@ProfileName", entity.ProfileName),
            new("@PlatformName", entity.PlatformName),
            new("@LegalEntityName", entity.LegalEntityName),
            new("@RegistrationJurisdiction", Db(entity.RegistrationJurisdiction)),
            new("@RegisteredOfficeAddress", Db(entity.RegisteredOfficeAddress)),
            new("@PrivacyNoticeUrl", Db(entity.PrivacyNoticeUrl)),
            new("@ContactEmail", Db(entity.ContactEmail)),
            new("@ProductUrl", Db(entity.ProductUrl)),
            new("@OptOutWording", entity.OptOutWording),
            new("@OptOutBaseUrl", Db(entity.OptOutBaseUrl))
        };
        if (includeId)
            parameters.Add(new SqlParameter("@Id", entity.Id));
        return parameters.ToArray();
    }
}
