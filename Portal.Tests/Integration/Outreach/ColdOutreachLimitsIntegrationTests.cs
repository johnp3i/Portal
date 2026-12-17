using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 17.1 against real SQL Server: the limits screen (shared sender cap, defaults, effective
/// limit), the all-or-nothing save with every invalid field named (R28.15, R28.16), one audit entry
/// per changed value (R28.17), the activity log filter, and the reason the assistant kill switch
/// needs (R25.2). Every test seeds its own business.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class ColdOutreachLimitsIntegrationTests
{
    private const string UserId = "limits-user";

    private readonly OutreachSqlFixture _fixture;

    public ColdOutreachLimitsIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task LimitRows_ShareTheSenderCap_AndUseTheDefaults()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, sender, alpha, beta) = await SeedAsync(dailyCap: 4);

        await using var context = _fixture.CreateContext();
        var rows = await Service(context).GetLimitRowsAsync(business);

        Assert.Equal(new[] { alpha, beta }, rows.Select(row => row.CampaignId).ToArray());
        Assert.True(rows[0].IsSenderCapEditable);
        Assert.False(rows[1].IsSenderCapEditable);
        Assert.All(rows, row =>
        {
            Assert.Equal(sender, row.SenderId);
            Assert.Equal(4, row.SenderDailyCap);
            Assert.False(row.IsLimitStored);
            Assert.Equal(CampaignOutreachService.DefaultEmailDailyLimit, row.EmailDailyLimit);
            Assert.Equal(CampaignOutreachService.DefaultFollowUpDelayBusinessDays, row.FollowUpDelayBusinessDays);
            Assert.Equal(4, row.EffectiveDailyLimit);
            Assert.Equal("account cap", row.LimitedBy);
        });
    }

    [SkippableFact]
    public async Task Save_WithOneInvalidValue_SavesNothing_AndNamesEveryInvalidField()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, sender, alpha, beta) = await SeedAsync(dailyCap: 5);

        await using var context = _fixture.CreateContext();
        var result = await Service(context).SaveLimitsAsync(business,
            new[] { new CampaignLimitInput(alpha, 3, 5), new CampaignLimitInput(beta, 99, null) },
            new[] { new SenderCapInput(sender, 0) },
            UserId);

        Assert.False(result.Success);
        Assert.Contains("Beta: campaign daily limit must be a whole number from 1 to 10.", result.Message);
        Assert.Contains("Beta: follow-up delay", result.Message);
        Assert.Contains("account daily cap must be a whole number from 1 to 10.", result.Message);
        Assert.DoesNotContain("Alpha", result.Message);

        // Alpha's valid change was not written either.
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[CampaignLimit] WHERE [BusinessId] = {business}")));
        Assert.Equal(5, Convert.ToInt32(await _fixture.ScalarAsync($"SELECT [DailyCap] FROM [outreach].[SenderAccount] WHERE [Id] = {sender}")));
        Assert.Equal(0, await AuditCountAsync(business));
    }

    [SkippableFact]
    public async Task Save_WritesOnlyChangedValues_WithOneAuditEntryEach()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, sender, alpha, beta) = await SeedAsync(dailyCap: 5);

        await using (var context = _fixture.CreateContext())
        {
            var first = await Service(context).SaveLimitsAsync(business,
                new[] { new CampaignLimitInput(alpha, 3, 7), new CampaignLimitInput(beta, 5, 10) },
                new[] { new SenderCapInput(sender, 8) },
                UserId);

            // Alpha: limit changed. Beta: delay changed. Sender: cap changed. Unchanged values write nothing.
            Assert.True(first.Success, first.Message);
            Assert.Equal(3, first.Data);
        }

        Assert.Equal(8, Convert.ToInt32(await _fixture.ScalarAsync($"SELECT [DailyCap] FROM [outreach].[SenderAccount] WHERE [Id] = {sender}")));
        Assert.Equal(3, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT [EmailDailyLimit] FROM [outreach].[CampaignLimit] WHERE [ProspectCampaignId] = {alpha}")));
        Assert.Equal(10, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT [FollowUpDelayBusinessDays] FROM [outreach].[CampaignLimit] WHERE [ProspectCampaignId] = {beta}")));
        Assert.Equal(3, await AuditCountAsync(business));

        await using (var context = _fixture.CreateContext())
        {
            var service = Service(context);
            var again = await service.SaveLimitsAsync(business,
                new[] { new CampaignLimitInput(alpha, 3, 7), new CampaignLimitInput(beta, 5, 10) },
                new[] { new SenderCapInput(sender, 8) },
                UserId);
            Assert.True(again.Success);
            Assert.Equal(0, again.Data);

            var settings = await service.GetActivityAsync(business, AssistantActivityArea.Settings, 1);
            Assert.Equal(3, settings.TotalCount);
            Assert.Contains(settings.Rows, row => row.Detail == "Alpha: campaign daily limit 5 -> 3." && row.Action == "Limit changed");
            Assert.Contains(settings.Rows, row => row.Area == "Sender account" && row.Detail!.EndsWith("account daily cap 5 -> 8."));
            Assert.Equal(0, (await service.GetActivityAsync(business, AssistantActivityArea.Emails, 1)).TotalCount);

            var rows = await service.GetLimitRowsAsync(business);
            Assert.Equal(3, rows.Single(row => row.CampaignId == alpha).EffectiveDailyLimit);
            Assert.Null(rows.Single(row => row.CampaignId == alpha).LimitedBy);
        }
    }

    [SkippableFact]
    public async Task DisableAssistant_NeedsAReason()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, _, _, _) = await SeedAsync(dailyCap: 5);

        await using var context = _fixture.CreateContext();
        var assistant = new ColdOutreachAssistantService(new BusinessEnhancedModuleRepository(context), new SenderAccountRepository(context),
            new OutreachMessageRepository(context), new AuditEntryRepository(context), new OutreachTransaction(context));

        var result = await assistant.DisableAsync(business, "   ", UserId);

        Assert.False(result.Success);
        Assert.Contains("reason", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await AuditCountAsync(business));
    }

    // ------------------------------------------------------------------ setup

    private static ColdOutreachLimitsService Service(PortalDbContext context) =>
        new(new BusinessEnhancedModuleRepository(context), new SenderAccountRepository(context), new ProspectCampaignRepository(context),
            new CampaignLimitRepository(context), new OutreachQuotaRepository(context), new OutreachMessageRepository(context),
            new AuditEntryRepository(context), new OutreachTransaction(context), new OutreachOptions());

    private async Task<int> AuditCountAsync(int business) =>
        Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [BusinessId] = {business}"));

    /// <summary>A business with one sender used by two open email campaigns (Alpha, Beta) and one closed one.</summary>
    private async Task<(int Business, int Sender, int Alpha, int Beta)> SeedAsync(int dailyCap)
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Limits test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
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
            DailyCap = dailyCap,
            SendDaysMask = 31,
            SendWindowStartLocal = new TimeOnly(9, 0),
            SendWindowEndLocal = new TimeOnly(16, 0),
            TimeZoneId = "Europe/London",
            Signature = "Sender"
        });

        async Task<int> Campaign(string name, byte status) => Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'{name}', {status}, 2, {sender}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        var alpha = await Campaign("Alpha", 2);
        var beta = await Campaign("Beta", 2);
        await Campaign("Closed one", 3);
        return (business, sender, alpha, beta);
    }
}
