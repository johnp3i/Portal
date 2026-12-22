using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 25.0 against real SQL Server: the anonymisation record is one row per prospect; clearing
/// only the research data is upgraded by a full anonymisation and a full one is never downgraded,
/// and a row is never visible to another business.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class ProspectAnonymisationIntegrationTests
{
    private readonly OutreachSqlFixture _fixture;

    public ProspectAnonymisationIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task ResearchClearing_IsUpgradedByFullAnonymisation_AndNeverDowngraded()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, prospect) = await SeedProspectAsync();

        await using var context = _fixture.CreateContext();
        var repository = new ProspectAnonymisationRepository(context);

        await repository.UpsertAsync(business, prospect, AnonymisationReason.DisqualifiedResearchCleared, false, null);
        var first = await repository.GetAsync(business, prospect);
        Assert.NotNull(first);
        Assert.False(first!.IsIdentityRemoved);
        Assert.Equal(AnonymisationReason.DisqualifiedResearchCleared, first.Reason);
        Assert.Null(first.ActedByUserId);

        await repository.UpsertAsync(business, prospect, AnonymisationReason.ErasureRequest, true, "operator-1");
        var upgraded = await repository.GetAsync(business, prospect);
        Assert.True(upgraded!.IsIdentityRemoved);
        Assert.Equal(AnonymisationReason.ErasureRequest, upgraded.Reason);
        Assert.Equal("operator-1", upgraded.ActedByUserId);
        Assert.Equal(first.Id, upgraded.Id);

        // A later research-only clearing, or a second full one, changes nothing.
        await repository.UpsertAsync(business, prospect, AnonymisationReason.DisqualifiedResearchCleared, false, null);
        await repository.UpsertAsync(business, prospect, AnonymisationReason.RetentionContacted, true, "operator-2");
        var final = await repository.GetAsync(business, prospect);
        Assert.True(final!.IsIdentityRemoved);
        Assert.Equal(AnonymisationReason.ErasureRequest, final.Reason);
        Assert.Equal("operator-1", final.ActedByUserId);
    }

    [SkippableFact]
    public async Task AnonymisationRow_IsNotVisibleToAnotherBusiness()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, prospect) = await SeedProspectAsync();
        var (otherBusiness, _) = await SeedProspectAsync();

        await using var context = _fixture.CreateContext();
        var repository = new ProspectAnonymisationRepository(context);
        await repository.UpsertAsync(business, prospect, AnonymisationReason.RetentionUncontacted, true, null);

        Assert.NotNull(await repository.GetAsync(business, prospect));
        Assert.Null(await repository.GetAsync(otherBusiness, prospect));
    }

    private async Task<(int Business, int Prospect)> SeedProspectAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Anonymisation test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var campaign = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign] ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [IsDryRun])
            VALUES ({business}, N'Anonymisation campaign', 2, 1, 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var prospect = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [Status])
            VALUES ({business}, {campaign}, N'Test prospect', N'person@example.test', N'person@example.test', 1);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        return (business, prospect);
    }
}
