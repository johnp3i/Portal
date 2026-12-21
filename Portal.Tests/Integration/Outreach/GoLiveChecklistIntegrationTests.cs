using Microsoft.Extensions.DependencyInjection;
using Moq;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 14.2 / 14.6: the go-live checklist rules (R24) against real SQL Server, through
/// ReadinessService as the campaign page uses it. Every test seeds its own business, sender and
/// campaign. Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class GoLiveChecklistIntegrationTests
{
    private const string AdminUserId = "super-admin-1";
    private const string FounderUserId = "founder-1";
    private const string Market = "FR";

    private readonly OutreachSqlFixture _fixture;

    public GoLiveChecklistIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task RecordAndClear_FollowThePermissionAndReasonRules()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, sender, campaign) = await SeedAsync();
        using var scope = provider.CreateScope();
        var readiness = scope.ServiceProvider.GetRequiredService<ReadinessService>();

        // R24.4: an operator who is neither Super_Admin nor the founder cannot record.
        Assert.False((await readiness.CompleteSenderItemAsync(business, sender, ReadinessItemKey.MailAuthentication, null, "operator-1", false)).Success);

        Assert.True((await readiness.CompleteSenderItemAsync(business, sender, ReadinessItemKey.MailAuthentication, "SPF, DKIM, DMARC pass", AdminUserId, true)).Success);
        // R24.5: completing it again is rejected and keeps the original record.
        Assert.False((await readiness.CompleteSenderItemAsync(business, sender, ReadinessItemKey.MailAuthentication, "again", AdminUserId, true)).Success);

        var item = Item(await readiness.GetChecklistAsync(business, campaign), 2);
        Assert.True(item.IsComplete);
        Assert.Equal(AdminUserId, item.CompletedByUserId);
        Assert.Equal("SPF, DKIM, DMARC pass", item.Note);

        // R24.8: clearing needs a reason; R24.7: with one it is not completed and the reason is kept.
        Assert.False((await readiness.ClearSenderItemAsync(business, sender, ReadinessItemKey.MailAuthentication, "  ", AdminUserId, true)).Success);
        Assert.True((await readiness.ClearSenderItemAsync(business, sender, ReadinessItemKey.MailAuthentication, "DNS changed", AdminUserId, true)).Success);

        item = Item(await readiness.GetChecklistAsync(business, campaign), 2);
        Assert.False(item.IsComplete);
        Assert.Equal("DNS changed", item.ClearReason);
    }

    [SkippableFact]
    public async Task FounderUser_CanRecord_WithoutBeingSuperAdmin()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider(founderUserId: FounderUserId);
        var (business, _, campaign) = await SeedAsync();
        using var scope = provider.CreateScope();
        var readiness = scope.ServiceProvider.GetRequiredService<ReadinessService>();

        Assert.True((await readiness.CompleteDryRunItemAsync(business, campaign, "Gmail and Outlook inbox", FounderUserId, false)).Success);
        Assert.True(Item(await readiness.GetChecklistAsync(business, campaign), 4).IsComplete);
    }

    [SkippableFact]
    public async Task Overall_IsCompleteOnlyWithAllFour_AndItemOneFollowsThePolicy()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, sender, campaign) = await SeedAsync();
        using var scope = provider.CreateScope();
        var readiness = scope.ServiceProvider.GetRequiredService<ReadinessService>();

        Assert.True((await readiness.CompleteSenderItemAsync(business, sender, ReadinessItemKey.MailAuthentication, null, AdminUserId, true)).Success);
        Assert.True((await readiness.CompleteSenderItemAsync(business, sender, ReadinessItemKey.OptOutTested, null, AdminUserId, true)).Success);
        Assert.True((await readiness.CompleteDryRunItemAsync(business, campaign, null, AdminUserId, true)).Success);

        // Item 1 is computed: without an Approved policy the checklist stays open, and the DKIM note never counts.
        var checklist = await readiness.GetChecklistAsync(business, campaign);
        Assert.False(Item(checklist, 1).IsComplete);
        Assert.False(checklist!.IsComplete);
        Assert.False(checklist.DkimNote.IsComplete);

        var policies = scope.ServiceProvider.GetRequiredService<CompliancePolicyRepository>();
        var policyId = await policies.InsertDraftAsync(business, Market, "LIA, opinion, notice", null);
        Assert.True((await policies.ApproveAsync(policyId, business, AdminUserId)).IsApproved);

        checklist = await readiness.GetChecklistAsync(business, campaign);
        Assert.True(Item(checklist, 1).IsComplete);
        Assert.True(checklist!.IsComplete);
    }

    [SkippableFact]
    public async Task PolicyRules_References_Confirmation_Supersede_AndSuspend()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, _, campaign) = await SeedAsync();
        using var scope = provider.CreateScope();
        var policies = scope.ServiceProvider.GetRequiredService<CompliancePolicyService>();
        var readiness = scope.ServiceProvider.GetRequiredService<ReadinessService>();

        // R32.3: only a Super_Admin.
        Assert.False((await policies.CreateDraftAsync(business, Market, "refs", null, "operator-1", false)).Success);

        // R32.4: no approval without references, or without the launch-gate confirmation.
        var empty = (await policies.CreateDraftAsync(business, Market, null, null, AdminUserId, true)).Id!.Value;
        Assert.False((await policies.ApproveAsync(business, empty, true, AdminUserId, true)).Success);
        Assert.True((await policies.UpdateDraftAsync(business, empty, "LIA-1, opinion O-1, notice v1", null, AdminUserId, true)).Success);
        Assert.False((await policies.ApproveAsync(business, empty, false, AdminUserId, true)).Success);
        Assert.True((await policies.ApproveAsync(business, empty, true, AdminUserId, true)).Success);
        Assert.True(Item(await readiness.GetChecklistAsync(business, campaign), 1).IsComplete);

        // R32.2: approving the next version supersedes the first; a non-Draft cannot be edited.
        var second = (await policies.CreateDraftAsync(business, Market, "LIA-2", null, AdminUserId, true)).Id!.Value;
        Assert.True((await policies.ApproveAsync(business, second, true, AdminUserId, true)).Success);
        var all = await policies.GetAllAsync(business);
        Assert.Equal(CompliancePolicyStatus.Superseded, all.Single(p => p.Id == empty).Status);
        Assert.Equal(2, all.Single(p => p.Id == second).VersionNumber);
        Assert.False((await policies.UpdateDraftAsync(business, second, "changed", null, AdminUserId, true)).Success);

        // R32.5: suspending removes go-live item 1 at once; approving it again restores it.
        Assert.True((await policies.SuspendAsync(business, second, AdminUserId, true)).Success);
        Assert.False(Item(await readiness.GetChecklistAsync(business, campaign), 1).IsComplete);
        Assert.True((await policies.ApproveAsync(business, second, true, AdminUserId, true)).Success);
        Assert.True(Item(await readiness.GetChecklistAsync(business, campaign), 1).IsComplete);
    }

    [SkippableFact]
    public async Task ChangingTheSenderHost_ClearsMailAuthentication()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, sender, campaign) = await SeedAsync();
        using var scope = provider.CreateScope();
        var readiness = scope.ServiceProvider.GetRequiredService<ReadinessService>();
        Assert.True((await readiness.CompleteSenderItemAsync(business, sender, ReadinessItemKey.MailAuthentication, null, AdminUserId, true)).Success);

        var senders = scope.ServiceProvider.GetRequiredService<SenderAccountService>();
        var account = await senders.GetAsync(business, sender);
        var result = await senders.UpdateAsync(business, sender, new SenderAccountInput
        {
            Host = "mail.other.example",
            Port = account!.Port,
            SecurityMode = account.SecurityMode,
            Username = account.Username,
            FromAddress = account.FromAddress,
            DisplayName = account.DisplayName,
            DailyCap = account.DailyCap,
            SendDaysMask = account.SendDaysMask,
            SendWindowStartLocal = account.SendWindowStartLocal,
            SendWindowEndLocal = account.SendWindowEndLocal,
            TimeZoneId = account.TimeZoneId,
            Signature = account.Signature
        }, AdminUserId);
        Assert.True(result.Success, result.Message);

        var item = Item(await readiness.GetChecklistAsync(business, campaign), 2);
        Assert.False(item.IsComplete);
        Assert.Equal("settings changed", item.ClearReason);
    }

    [SkippableFact]
    public async Task ChangingTheProfileOptOutDetails_ClearsOptOutTested_ButOtherFieldsDoNot()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, sender, campaign) = await SeedAsync();
        using var scope = provider.CreateScope();
        var readiness = scope.ServiceProvider.GetRequiredService<ReadinessService>();
        var profiles = scope.ServiceProvider.GetRequiredService<OutreachProfileService>();

        var input = new OutreachProfileInput
        {
            ProfileName = "Pilot",
            PlatformName = "Chaplin Pro",
            LegalEntityName = "Example Ltd",
            RegistrationJurisdiction = "Republic of Cyprus",
            RegisteredOfficeAddress = "1 Example Street, Nicosia",
            PrivacyNoticeUrl = "https://example.test/privacy",
            ContactEmail = "support@example.test",
            ProductUrl = "https://example.test",
            OptOutWording = "To stop receiving these emails, use this link."
        };
        var created = await profiles.CreateAsync(business, input, AdminUserId);
        Assert.True(created.Success, created.Message);
        var profile = created.Id!.Value;
        await _fixture.ScalarAsync($"UPDATE [sales].[ProspectCampaign] SET [OutreachProfileId] = {profile} WHERE [Id] = {campaign}; SELECT 1;");

        Assert.True((await readiness.CompleteSenderItemAsync(business, sender, ReadinessItemKey.OptOutTested, "Page works", AdminUserId, true)).Success);

        // A field that is not about the opt-out keeps item 3 (R24.9 names only the opt-out details).
        Assert.True((await profiles.UpdateAsync(business, profile, input with { RegisteredOfficeAddress = "2 Example Street, Nicosia" }, AdminUserId)).Success);
        Assert.True(Item(await readiness.GetChecklistAsync(business, campaign), 3).IsComplete);

        // The opt-out wording, the privacy notice or the opt-out base URL clears it.
        Assert.True((await profiles.UpdateAsync(business, profile, input with
        {
            RegisteredOfficeAddress = "2 Example Street, Nicosia",
            OptOutWording = "Reply STOP or use this link."
        }, AdminUserId)).Success);
        var item = Item(await readiness.GetChecklistAsync(business, campaign), 3);
        Assert.False(item.IsComplete);
        Assert.Equal("settings changed", item.ClearReason);
    }

    // ------------------------------------------------------------------ setup

    private static GoLiveItemStatus Item(GoLiveChecklist? checklist, int number) =>
        Assert.Single(checklist!.Items, item => item.Number == number);

    /// <summary>A new business with an enabled grant, an approved sender and an email campaign in market FR (no policy).</summary>
    private async Task<(int Business, int Sender, int Campaign)> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Go-live test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[BusinessEnhancedModule]
                ([BusinessId], [ModuleKey], [IsEnabled], [IsPlatformSmtpAllowed], [GrantedByUserId], [GrantedAtUtc], [TermsAcceptedAtUtc], [TermsAcceptedByUserId])
            VALUES ({business}, N'{PortalModules.ColdOutreach}', 1, 0, N'{AdminUserId}', GETUTCDATE(), GETUTCDATE(), N'{AdminUserId}');
            SELECT 1;");

        var suffix = Guid.NewGuid().ToString("N")[..8];
        await using var context = _fixture.CreateContext();
        var senders = new SenderAccountRepository(context);
        var sender = await senders.InsertAsync(new SenderAccount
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
            SendDaysMask = 31,
            SendWindowStartLocal = new TimeOnly(9, 0),
            SendWindowEndLocal = new TimeOnly(16, 0),
            TimeZoneId = "Europe/London",
            Signature = "Sender"
        });
        await senders.RecordTestResultAsync(sender, business, "Passed: test", isPassed: true);
        Assert.True(await senders.ApproveAsync(sender, business, AdminUserId));

        var campaign = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Go-live test campaign', 2, 2, {sender}, '{Market}', 1);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        return (business, sender, campaign);
    }

    private ServiceProvider BuildProvider(string founderUserId = "")
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new OutreachOptions { FounderUserId = founderUserId });
        services.AddScoped<PortalDbContext>(_ => _fixture.CreateContext());

        services.AddScoped(sp => new BusinessEnhancedModuleRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new CompliancePolicyRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new OutreachMarketRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new EvaluationGroupRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped<OutreachMarketService>();
        services.AddScoped(sp => new OutreachMarketRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new EvaluationGroupRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped<OutreachMarketService>();
        services.AddScoped(sp => new AuditEntryRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new SenderAccountRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ReadinessItemRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new OutreachMessageRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ProspectCampaignRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new OutreachProfileRepository(sp.GetRequiredService<PortalDbContext>()));

        services.AddSingleton(new PlatformMailIdentity { SmtpHost = "mail.platform.example" });
        services.AddSingleton(Mock.Of<ISmtpConnectionTester>());
        services.AddSingleton(Mock.Of<ISenderPasswordProtector>());
        services.AddSingleton(Mock.Of<IOutreachAdminAlert>());

        services.AddScoped<OutreachTransaction>();
        services.AddScoped<CompliancePolicyService>();
        services.AddScoped<ReadinessService>();
        services.AddScoped<SenderAccountService>();
        services.AddScoped<OutreachProfileService>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
