using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 18.2 against real SQL Server: the suppression list (source and type filters, the prospect
/// and campaign taken from the email to the key, the cancelled count, colleagues at a domain) and
/// the campaign opt-out figure (real emails only). Every test seeds its own business.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class SuppressionListIntegrationTests
{
    private const string AdminUserId = "super-admin-list";
    private const byte Draft = 1, Approved = 2, Queued = 3, Accepted = 5;

    private readonly OutreachSqlFixture _fixture;

    public SuppressionListIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task List_FiltersBySource_AndFindsTheProspectAndCampaign()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync("Events Campaign");
        var (_, optOutToken, optOutProspect) = await InsertMessageAsync(business, campaign, sender, "info@optout.example", Queued);
        var (_, _, bounceProspect) = await InsertMessageAsync(business, campaign, sender, "old@bounce.example", Approved);

        await using (var context = _fixture.CreateContext())
        {
            Assert.True((await OptOut(context).ConfirmAsync(optOutToken, includeDomain: false, reason: "Not for us", DateTime.UtcNow)).IsAddressCreated);
            var suppression = Suppression(context);
            await suppression.SuppressAddressAsync(business, "old@bounce.example", SuppressionSource.HardBounce, "550 5.1.1 user unknown", AdminUserId);
            await suppression.SuppressAddressAsync(business, "press@manual.example", SuppressionSource.Manual, "Asked by phone", AdminUserId);
        }

        await using var read = _fixture.CreateContext();
        var service = new SuppressionListService(new SuppressionListRepository(read));

        var all = await service.GetPageAsync(business, new SuppressionListFilter(), 1, DateTime.UtcNow);
        Assert.Equal(3, all.TotalCount);
        Assert.Equal(new SuppressionSummary(1, 0, 1, 0, 3), all.Summary);

        var optOuts = await service.GetPageAsync(business, new SuppressionListFilter { Source = SuppressionSourceGroup.OptOuts }, 1, DateTime.UtcNow);
        var row = Assert.Single(optOuts.Rows);
        Assert.Equal("info@optout.example", row.KeyValue);
        Assert.Equal(SuppressionSource.OptOutPage, row.Source);
        Assert.Equal("Not for us", row.Reason);
        Assert.Equal(optOutProspect, row.ProspectId);
        Assert.Equal(campaign, row.CampaignId);
        Assert.Equal("Events Campaign", row.CampaignName);
        Assert.Equal(1, row.CancelledEmails);

        var bounce = Assert.Single((await service.GetPageAsync(business, new SuppressionListFilter { Source = SuppressionSourceGroup.HardBounce }, 1, DateTime.UtcNow)).Rows);
        Assert.Equal(bounceProspect, bounce.ProspectId);
        Assert.Equal(1, bounce.CancelledEmails);

        // An entry added by hand with no email has no prospect.
        var manual = Assert.Single((await service.GetPageAsync(business, new SuppressionListFilter { Source = SuppressionSourceGroup.Manual }, 1, DateTime.UtcNow)).Rows);
        Assert.Null(manual.ProspectId);
        Assert.Equal(AdminUserId, manual.CreatedByUserId);

        // Search and the type filter.
        Assert.Single((await service.GetPageAsync(business, new SuppressionListFilter { Search = "BOUNCE" }, 1, DateTime.UtcNow)).Rows);
        Assert.Equal(0, (await service.GetPageAsync(business, new SuppressionListFilter { KeyType = SuppressionKeyType.Domain }, 1, DateTime.UtcNow)).TotalCount);
    }

    [SkippableFact]
    public async Task List_DomainEntry_CountsTheColleagues_AndTheCampaignFilterNarrows()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync("First");
        var other = await InsertCampaignAsync(business, sender, "Second");
        var (_, token, _) = await InsertMessageAsync(business, campaign, sender, "info@company.example", Queued);
        await InsertMessageAsync(business, campaign, sender, "sales@company.example", Draft);
        await InsertMessageAsync(business, other, sender, "hello@elsewhere.example", Draft);

        await using (var context = _fixture.CreateContext())
        {
            await OptOut(context).ConfirmAsync(token, includeDomain: true, reason: null, DateTime.UtcNow);
            await Suppression(context).SuppressAddressAsync(business, "hello@elsewhere.example", SuppressionSource.Manual, "phone", AdminUserId);
        }

        await using var read = _fixture.CreateContext();
        var service = new SuppressionListService(new SuppressionListRepository(read));

        var domain = Assert.Single((await service.GetPageAsync(business, new SuppressionListFilter { KeyType = SuppressionKeyType.Domain }, 1, DateTime.UtcNow)).Rows);
        Assert.Equal("company.example", domain.KeyValue);
        Assert.Equal(1, domain.OtherProspects);
        Assert.Equal(2, domain.CancelledEmails);

        // The campaign filter keeps only entries whose key this campaign emailed.
        var first = await service.GetPageAsync(business, new SuppressionListFilter { CampaignId = campaign }, 1, DateTime.UtcNow);
        Assert.Equal(2, first.TotalCount);
        Assert.All(first.Rows, row => Assert.Equal(campaign, row.CampaignId));
        var second = Assert.Single((await service.GetPageAsync(business, new SuppressionListFilter { CampaignId = other }, 1, DateTime.UtcNow)).Rows);
        Assert.Equal("hello@elsewhere.example", second.KeyValue);
    }

    [SkippableFact]
    public async Task CampaignOptOutStats_CountRealContactedProspects_AndTheirOptOuts()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync("Stats");
        var (_, acceptedToken, _) = await InsertMessageAsync(business, campaign, sender, "one@stats.example", Accepted);
        await InsertMessageAsync(business, campaign, sender, "two@stats.example", Accepted);
        await InsertMessageAsync(business, campaign, sender, "three@stats.example", Approved);
        var (_, dryToken, _) = await InsertMessageAsync(business, campaign, sender, "dry@stats.example", Accepted, isDryRun: true);

        await using (var context = _fixture.CreateContext())
        {
            await OptOut(context).ConfirmAsync(acceptedToken, includeDomain: false, reason: null, DateTime.UtcNow);
            await OptOut(context).ConfirmAsync(dryToken, includeDomain: false, reason: null, DateTime.UtcNow);   // writes nothing
            await Suppression(context).SuppressAddressAsync(business, "two@stats.example", SuppressionSource.Reply, "Replied: remove us", AdminUserId);
        }

        await using var read = _fixture.CreateContext();
        var stats = await new SuppressionListService(new SuppressionListRepository(read)).GetCampaignOptOutStatsAsync(business, campaign);

        Assert.Equal(1, stats.OptOutsPage);
        Assert.Equal(1, stats.OptOutsReply);
        Assert.Equal(2, stats.Contacted);   // the dry run and the unsent email do not count
        Assert.Equal(100m, stats.Rate);
    }

    [SkippableFact]
    public async Task CampaignOptOutStats_BeforeAnyRealEmail_HasNoRate()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, _) = await SeedAsync("Empty");

        await using var read = _fixture.CreateContext();
        var stats = await new SuppressionListService(new SuppressionListRepository(read)).GetCampaignOptOutStatsAsync(business, campaign);

        Assert.Equal(0, stats.Contacted);
        Assert.Null(stats.Rate);
    }

    [SkippableFact]
    public async Task Remove_NeedsASuperAdminAndAReason_AndIsAudited()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, _, _) = await SeedAsync("Remove");

        await using var context = _fixture.CreateContext();
        var suppression = Suppression(context);
        var entry = await suppression.SuppressAddressAsync(business, "back@remove.example", SuppressionSource.Manual, "phone", AdminUserId);

        Assert.False((await suppression.RemoveAsync(business, entry.SuppressionId, "They asked again", "operator-1", isSuperAdmin: false)).Success);
        Assert.False((await suppression.RemoveAsync(business, entry.SuppressionId, "  ", AdminUserId, isSuperAdmin: true)).Success);
        Assert.True((await suppression.RemoveAsync(business, entry.SuppressionId, "They asked to hear from us again", AdminUserId, isSuperAdmin: true)).Success);

        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[Suppression] WHERE [BusinessId] = {business}")));
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [BusinessId] = {business} AND [EntityType] = N'Suppression' AND [ActionType] = N'Removed'")));
    }

    // ------------------------------------------------------------------ setup

    private static SuppressionService Suppression(PortalDbContext context) =>
        new(new SuppressionRepository(context), new OutreachMessageRepository(context), new AuditEntryRepository(context));

    private static OptOutService OptOut(PortalDbContext context) =>
        new(new OutreachMessageRepository(context), new OutreachProfileRepository(context), new ProspectActivityRepository(context),
            Suppression(context), new OutreachTransaction(context), new OutreachOptions());

    private async Task<(int Business, int Campaign, int Sender)> SeedAsync(string campaignName)
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'List test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        var suffix = Guid.NewGuid().ToString("N")[..8];
        await using var context = _fixture.CreateContext();
        var sender = await new SenderAccountRepository(context).InsertAsync(new SenderAccount
        {
            BusinessId = business,
            Host = "mail.own.example",
            Port = 587,
            SecurityMode = SmtpSecurityMode.SslOnConnect,
            Username = $"sender{suffix}@own.example",
            PasswordCipher = "cipher-not-a-secret",
            FromAddress = $"sender{suffix}@own.example",
            DisplayName = "Sender " + suffix,
            DailyCap = 5,
            SendDaysMask = 127,
            SendWindowStartLocal = new TimeOnly(0, 0),
            SendWindowEndLocal = new TimeOnly(23, 59, 59),
            TimeZoneId = "Europe/London",
            Signature = "Sender"
        });

        return (business, await InsertCampaignAsync(business, sender, campaignName), sender);
    }

    private async Task<int> InsertCampaignAsync(int business, int sender, string name) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'{name}', 2, 2, {sender}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    /// <summary>A prospect and its message moved to <paramref name="status"/> through the normal transitions.</summary>
    private async Task<(int Message, string Token, int Prospect)> InsertMessageAsync(int business, int campaign, int sender,
        string email, byte status, bool isDryRun = false)
    {
        var prospect = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({business}, {campaign}, N'Prospect {email}', N'{email}', N'{email}', N'https://source.example/about', 2);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var token = OptOutTokenGenerator.NewToken();
        var message = new OutreachMessage
        {
            BusinessId = business,
            ProspectCampaignId = campaign,
            ProspectId = prospect,
            MessageSequence = 1,
            SenderAccountId = sender,
            IsDryRun = isDryRun,
            RecipientAddress = email,
            Subject = "Speaker coordination",
            Body = "Hello,\n\nWould a short look help?",
            OptOutToken = token
        };
        var id = await messages.InsertAsync(message);
        if (status == Draft)
            return (id, token, prospect);

        Assert.True(await messages.ApproveAsync(id, business, OutreachTextRules.ComputeContentHash(message.Subject, message.Body),
            AdminUserId, ApprovalKind.Manual, null, null));
        if (status == Approved)
            return (id, token, prospect);

        Assert.True(await messages.PromoteToQueuedAsync(id, business, DateTime.UtcNow.AddSeconds(-1)));
        if (status == Queued)
            return (id, token, prospect);

        Assert.True(await messages.ClaimAsync(id, business, DateTime.UtcNow, null, false));
        Assert.True(await messages.MarkAcceptedAsync(id, business, DateTime.UtcNow, $"<{Guid.NewGuid():N}@own.example>", "250 OK"));
        return (id, token, prospect);
    }
}
