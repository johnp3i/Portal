using Moq;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 14.5 / 14.6 against real SQL Server: the live settings are stored in [dbo].[PlatformConfig]
/// under "Outreach." keys, a save is all or nothing with one audit entry per changed value (R36.3,
/// R36.4), and the Platform_Pause needs a reason and records who and when (R36.7, R36.8). The
/// "Outreach." keys are cleared at the start of each test because they are platform-wide.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class OutreachSettingsIntegrationTests
{
    private const string AdminUserId = "super-admin-settings";

    private readonly OutreachSqlFixture _fixture;

    public OutreachSettingsIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    private static OutreachOptions Config() => new()
    {
        MaxDailyCap = 10,
        MaxActiveAccountsPerBusiness = 3,
        MinSpacingSeconds = 120,
        MaxSpacingSeconds = 420
    };

    [SkippableFact]
    public async Task Save_StoresOnlyChangedValues_WithOneAuditEntryEach()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await ClearAsync();
        var auditBefore = await AuditCountAsync();
        var cache = new Mock<IOutreachSettingsCache>();
        cache.SetupGet(c => c.Configuration).Returns(Config());

        await using (var context = _fixture.CreateContext())
        {
            var result = await Service(context, cache.Object).SaveAsync(new Dictionary<string, string?>
            {
                ["Outreach.MaxDailyCap"] = "8",                 // changed
                ["Outreach.MinSpacingSeconds"] = "120",         // equal to the configuration: not stored
                ["Outreach.FreeMailDomains"] = "gmail.com\nwebmail.example"
            }, AdminUserId, isSuperAdmin: true);

            Assert.True(result.Success);
            Assert.Equal(2, result.ChangedCount);
        }

        Assert.Equal("8", await ValueAsync("Outreach.MaxDailyCap"));
        Assert.Null(await ValueAsync("Outreach.MinSpacingSeconds"));
        Assert.Equal("gmail.com\nwebmail.example", await ValueAsync("Outreach.FreeMailDomains"));
        Assert.Equal(auditBefore + 2, await AuditCountAsync());
        Assert.Equal("Daily cap ceiling (Outreach.MaxDailyCap): 10 -> 8", await _fixture.ScalarAsync($@"
            SELECT TOP (1) [Detail] FROM [outreach].[AuditEntry]
            WHERE [EntityType] = N'{OutreachSettingsService.AuditEntityType}' AND [Detail] LIKE N'Daily cap%' AND [BusinessId] IS NULL
            ORDER BY [Id] DESC"));
        cache.Verify(c => c.RefreshAsync(), Times.Once);

        // The same values again change nothing and write no audit.
        await using (var context = _fixture.CreateContext())
        {
            var again = await Service(context, cache.Object).SaveAsync(new Dictionary<string, string?>
            {
                ["Outreach.MaxDailyCap"] = "8",
                ["Outreach.FreeMailDomains"] = "GMAIL.com\nwebmail.example"
            }, AdminUserId, isSuperAdmin: true);
            Assert.True(again.Success);
            Assert.Equal(0, again.ChangedCount);
        }
        Assert.Equal(auditBefore + 2, await AuditCountAsync());
    }

    [SkippableFact]
    public async Task Save_WithOneInvalidField_StoresNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await ClearAsync();
        var auditBefore = await AuditCountAsync();
        var cache = new Mock<IOutreachSettingsCache>();
        cache.SetupGet(c => c.Configuration).Returns(Config());

        await using var context = _fixture.CreateContext();
        var result = await Service(context, cache.Object).SaveAsync(new Dictionary<string, string?>
        {
            ["Outreach.MaxDailyCap"] = "8",
            ["Outreach.MaxActiveAccountsPerBusiness"] = "4"   // above the configuration upper bound
        }, AdminUserId, isSuperAdmin: true);

        Assert.False(result.Success);
        Assert.Single(result.Errors);
        Assert.Null(await ValueAsync("Outreach.MaxDailyCap"));
        Assert.Equal(auditBefore, await AuditCountAsync());
        cache.Verify(c => c.RefreshAsync(), Times.Never);
    }

    [SkippableFact]
    public async Task Save_ByANonSuperAdmin_IsRefused()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await ClearAsync();
        var cache = new Mock<IOutreachSettingsCache>();
        cache.SetupGet(c => c.Configuration).Returns(Config());

        await using var context = _fixture.CreateContext();
        var service = Service(context, cache.Object);
        Assert.False((await service.SaveAsync(new Dictionary<string, string?> { ["Outreach.MaxDailyCap"] = "8" }, "someone", isSuperAdmin: false)).Success);
        Assert.False((await service.PauseAsync("Reason", "someone", isSuperAdmin: false)).Success);
        Assert.Null(await ValueAsync("Outreach.MaxDailyCap"));
        Assert.Null(await ValueAsync(OutreachLiveSettings.PausedKey));
    }

    [SkippableFact]
    public async Task PauseAndResume_NeedAReason_AndRecordWhoAndWhen()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await ClearAsync();
        var auditBefore = await AuditCountAsync();
        var cache = new Mock<IOutreachSettingsCache>();
        cache.SetupGet(c => c.Configuration).Returns(Config());

        await using var context = _fixture.CreateContext();
        var service = Service(context, cache.Object);

        Assert.False((await service.PauseAsync("   ", AdminUserId, true)).Success);
        Assert.False((await service.PauseAsync(new string('x', 501), AdminUserId, true)).Success);
        Assert.False((await service.ResumeAsync("Not paused yet", AdminUserId, true)).Success);

        Assert.True((await service.PauseAsync("  Provider block  ", AdminUserId, true)).Success);
        Assert.False((await service.PauseAsync("Again", AdminUserId, true)).Success);

        var paused = (await service.GetPageAsync()).Pause;
        Assert.True(paused.IsPaused);
        Assert.Equal("Provider block", paused.PausedReason);
        Assert.Equal(AdminUserId, paused.PausedByUserId);
        Assert.NotNull(paused.PausedAtUtc);
        Assert.True(OutreachLiveSettings.Merge(Config(), await StoredAsync(), new List<string>()).IsSendingPaused);

        Assert.True((await service.ResumeAsync("Block lifted", AdminUserId, true)).Success);
        var resumed = (await service.GetPageAsync()).Pause;
        Assert.False(resumed.IsPaused);
        Assert.Equal("Block lifted", resumed.ResumedReason);
        Assert.NotNull(resumed.ResumedAtUtc);
        Assert.Equal("Provider block", resumed.PausedReason);   // the last pause stays visible
        Assert.False(OutreachLiveSettings.Merge(Config(), await StoredAsync(), new List<string>()).IsSendingPaused);

        Assert.Equal(auditBefore + 2, await AuditCountAsync());
        cache.Verify(c => c.RefreshAsync(), Times.Exactly(2));
    }

    [SkippableFact]
    public async Task Page_ShowsAnInvalidStoredValue_AsAProblem_AndUsesTheConfiguration()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await ClearAsync();
        await _fixture.ScalarAsync("INSERT INTO [dbo].[PlatformConfig] ([Key], [Value]) VALUES (N'Outreach.MaxDailyCap', N'50'); SELECT 1;");
        var cache = new Mock<IOutreachSettingsCache>();
        cache.SetupGet(c => c.Configuration).Returns(Config());

        await using (var context = _fixture.CreateContext())
        {
            var page = await Service(context, cache.Object).GetPageAsync();
            Assert.Contains(page.Problems, problem => problem.Contains("Outreach.MaxDailyCap"));
            Assert.Equal("10", page.Rows.Single(row => row.Definition.Key == "Outreach.MaxDailyCap").Value);

            // Saving the configuration value replaces the invalid stored text.
            var result = await Service(context, cache.Object).SaveAsync(
                new Dictionary<string, string?> { ["Outreach.MaxDailyCap"] = "10" }, AdminUserId, isSuperAdmin: true);
            Assert.Equal(1, result.ChangedCount);
        }

        Assert.Equal("10", await ValueAsync("Outreach.MaxDailyCap"));
    }

    // ------------------------------------------------------------------ helpers

    private static OutreachSettingsService Service(PortalDbContext context, IOutreachSettingsCache cache) =>
        new(new PlatformConfigRepository(context), new AuditEntryRepository(context), new OutreachTransaction(context), cache);

    private Task ClearAsync() =>
        _fixture.ScalarAsync("DELETE FROM [dbo].[PlatformConfig] WHERE [Key] LIKE N'Outreach.%'; SELECT 1;");

    private async Task<string?> ValueAsync(string key) =>
        await _fixture.ScalarAsync($"SELECT [Value] FROM [dbo].[PlatformConfig] WHERE [Key] = N'{key}'") as string;

    private async Task<int> AuditCountAsync() =>
        Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [EntityType] = N'{OutreachSettingsService.AuditEntityType}'"));

    private async Task<Dictionary<string, string>> StoredAsync()
    {
        await using var context = _fixture.CreateContext();
        return (await new PlatformConfigRepository(context).GetByPrefixAsync(OutreachLiveSettings.KeyPrefix))
            .ToDictionary(record => record.Key, record => record.Value, StringComparer.OrdinalIgnoreCase);
    }
}
