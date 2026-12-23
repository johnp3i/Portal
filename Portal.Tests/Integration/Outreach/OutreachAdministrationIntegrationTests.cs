using Microsoft.Extensions.DependencyInjection;
using Moq;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services;
using Portal.Infrastructure.Services.Outreach;
using Portal.Web.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 14.1 / 14.6, against real SQL Server. Business_Grants are rows in
/// [outreach].[BusinessEnhancedModule] that the founder edits in the database, so these tests
/// change the rows with SQL and check what the Portal does: the gate, the dispatcher sweep that
/// cancels mail of a disabled grant and pauses senders on a withdrawn platform host (with rollback
/// per sender), and the passed-test rule for sender approval. Every test seeds its own business, so
/// business 1 used by the dispatcher tests is never touched.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class OutreachAdministrationIntegrationTests
{
    private const string PlatformHost = "mail.platform.example";
    private const string AdminUserId = "super-admin-1";
    private const byte Draft = 1, Approved = 2, Queued = 3, Sending = 4, Cancelled = 8;
    private const byte SenderActive = 2, SenderPaused = 3, SenderPending = 1;

    private readonly OutreachSqlFixture _fixture;

    public OutreachAdministrationIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Gate_NeedsAnEnabledRow_AndThePlan()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var withoutRow = await InsertBusinessAsync();
        var disabled = await SeedBusinessAsync(isEnabled: false);
        var enabled = await SeedBusinessAsync();
        // R1.9: the database itself refuses an enabled row without terms acceptance
        // (CK_BusinessEnhancedModule_TermsBeforeEnable), so a direct edit cannot bypass it.
        await Assert.ThrowsAnyAsync<Microsoft.Data.SqlClient.SqlException>(() => _fixture.ScalarAsync($@"
            UPDATE [outreach].[BusinessEnhancedModule] SET [TermsAcceptedAtUtc] = NULL, [TermsAcceptedByUserId] = NULL
            WHERE [BusinessId] = {enabled}; SELECT 1;"));

        using var provider = BuildProvider();
        using (var scope = provider.CreateScope())
        {
            var gate = scope.ServiceProvider.GetRequiredService<IOutreachGateService>();
            Assert.False(await gate.IsEntitledAsync(withoutRow));
            Assert.False(await gate.IsEntitledAsync(disabled));
            Assert.True(await gate.IsEntitledAsync(enabled));
        }

        using var noPlan = BuildProvider(isInPlan: _ => false);
        using (var scope = noPlan.CreateScope())
            Assert.False(await scope.ServiceProvider.GetRequiredService<IOutreachGateService>().IsEntitledAsync(enabled));
    }

    [SkippableFact]
    public async Task DisabledGrantRow_DispatcherCancelsUnsentMessages_AndLeavesSendingAlone()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var business = await SeedBusinessAsync();
        var sender = await InsertSenderAsync(business, "mail.own.example", approve: true);
        var campaign = await InsertCampaignAsync(business, sender);

        var draft = await InsertMessageAsync(business, campaign, sender, "draft@a.example", Draft);
        var approved = await InsertMessageAsync(business, campaign, sender, "approved@a.example", Approved);
        var queued = await InsertMessageAsync(business, campaign, sender, "queued@a.example", Queued);
        var sending = await InsertMessageAsync(business, campaign, sender, "sending@a.example", Sending);

        // The founder disables the row in the database.
        await _fixture.ScalarAsync($"UPDATE [outreach].[BusinessEnhancedModule] SET [IsEnabled] = 0 WHERE [BusinessId] = {business}; SELECT 1;");
        var accounts = await PrepareCycleAsync(provider);

        Assert.DoesNotContain(accounts, account => account.BusinessId == business);
        Assert.Equal(Cancelled, await StatusAsync(draft));
        Assert.Equal(Cancelled, await StatusAsync(approved));
        Assert.Equal(Cancelled, await StatusAsync(queued));
        Assert.Equal(Sending, await StatusAsync(sending));
    }

    [SkippableFact]
    public async Task PlatformPause_PrepareCycleReturnsNoAccounts_AndCancelsNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var business = await SeedBusinessAsync();
        var sender = await InsertSenderAsync(business, "mail.own.example", approve: true);
        var campaign = await InsertCampaignAsync(business, sender);
        var queued = await InsertMessageAsync(business, campaign, sender, "queued@pause.example", Queued);

        // R36.7: even a disabled grant, whose mail would normally be cancelled, is left alone while paused.
        await _fixture.ScalarAsync($"UPDATE [outreach].[BusinessEnhancedModule] SET [IsEnabled] = 0 WHERE [BusinessId] = {business}; SELECT 1;");
        using (var paused = BuildProvider(options: new OutreachOptions { IsSendingPaused = true }))
        {
            Assert.Empty(await PrepareCycleAsync(paused));
            Assert.Equal(Queued, await StatusAsync(queued));
        }

        // R36.8: from the next cycle after the resume, the normal rules apply again.
        using var resumed = BuildProvider();
        await PrepareCycleAsync(resumed);
        Assert.Equal(Cancelled, await StatusAsync(queued));
    }

    [SkippableFact]
    public async Task PlatformPause_AnActiveSenderIsNotReturned_UntilResumed()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var business = await SeedBusinessAsync();
        var sender = await InsertSenderAsync(business, "mail.own.example", approve: true);
        await using (var context = _fixture.CreateContext())
            Assert.True(await new BusinessEnhancedModuleRepository(context).SetAssistantEnabledAsync(business, PortalModules.ColdOutreach, true));

        using (var paused = BuildProvider(options: new OutreachOptions { IsSendingPaused = true }))
            Assert.DoesNotContain(await PrepareCycleAsync(paused), account => account.SenderAccountId == sender);

        using var resumed = BuildProvider();
        Assert.Contains(await PrepareCycleAsync(resumed), account => account.SenderAccountId == sender);
    }

    [SkippableFact]
    public async Task WithdrawnPlatformHost_DispatcherPausesOnlyItsSenders_AndCancelsOnlyTheirUnsentMessages()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var business = await SeedBusinessAsync(isPlatformSmtpAllowed: true);
        var platformSender = await InsertSenderAsync(business, PlatformHost.ToUpperInvariant(), approve: true);
        var ownSender = await InsertSenderAsync(business, "mail.own.example", approve: true);
        var platformCampaign = await InsertCampaignAsync(business, platformSender);
        var ownCampaign = await InsertCampaignAsync(business, ownSender);

        var platformQueued = await InsertMessageAsync(business, platformCampaign, platformSender, "one@c.example", Queued);
        var platformSending = await InsertMessageAsync(business, platformCampaign, platformSender, "two@c.example", Sending);
        var ownQueued = await InsertMessageAsync(business, ownCampaign, ownSender, "three@c.example", Queued);

        // While allowed, the sweep changes nothing.
        await PrepareCycleAsync(provider);
        Assert.Equal(SenderActive, await SenderStatusAsync(platformSender));

        // The founder withdraws the permission in the database.
        await _fixture.ScalarAsync($"UPDATE [outreach].[BusinessEnhancedModule] SET [IsPlatformSmtpAllowed] = 0 WHERE [BusinessId] = {business}; SELECT 1;");
        var accounts = await PrepareCycleAsync(provider);

        Assert.DoesNotContain(accounts, account => account.SenderAccountId == platformSender);
        Assert.Equal(SenderPaused, await SenderStatusAsync(platformSender));
        Assert.Equal(OutreachGateService.PlatformHostWithdrawnReason,
            await _fixture.ScalarAsync($"SELECT [PauseReason] FROM [outreach].[SenderAccount] WHERE [Id] = {platformSender}"));
        Assert.Equal(Cancelled, await StatusAsync(platformQueued));
        Assert.Equal(Sending, await StatusAsync(platformSending));
        Assert.Equal(SenderActive, await SenderStatusAsync(ownSender));
        Assert.Equal(Queued, await StatusAsync(ownQueued));

        // R1.17: no resume while withdrawn. R1.18: allowing again resumes nothing.
        using (var scope = provider.CreateScope())
            Assert.False((await scope.ServiceProvider.GetRequiredService<SenderAccountService>()
                .ResumeAsync(business, platformSender, "Fixed", AdminUserId)).Success);

        await _fixture.ScalarAsync($"UPDATE [outreach].[BusinessEnhancedModule] SET [IsPlatformSmtpAllowed] = 1 WHERE [BusinessId] = {business}; SELECT 1;");
        await PrepareCycleAsync(provider);
        Assert.Equal(SenderPaused, await SenderStatusAsync(platformSender));
        Assert.Equal(Cancelled, await StatusAsync(platformQueued));
    }

    [SkippableFact]
    public async Task WithdrawnPlatformHost_RollsBackThePause_WhenItsTransactionFails()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var business = await SeedBusinessAsync(isPlatformSmtpAllowed: true);
        var sender = await InsertSenderAsync(business, PlatformHost, approve: true);
        var campaign = await InsertCampaignAsync(business, sender);
        var queued = await InsertMessageAsync(business, campaign, sender, "rollback@d.example", Queued);
        await _fixture.ScalarAsync($"UPDATE [outreach].[BusinessEnhancedModule] SET [IsPlatformSmtpAllowed] = 0 WHERE [BusinessId] = {business}; SELECT 1;");

        // The audit entry is the last write of the pause transaction: failing it must undo the pause and the cancellation.
        var trigger = "TR_Test_FailPauseAudit_" + business;
        await _fixture.ScalarAsync($@"
            EXEC('CREATE TRIGGER [outreach].[{trigger}] ON [outreach].[AuditEntry] AFTER INSERT AS
                  IF EXISTS (SELECT 1 FROM inserted WHERE [BusinessId] = {business} AND [ActionType] = N''Paused'')
                      THROW 50000, ''Simulated failure'', 1;');
            SELECT 1;");
        try
        {
            // The failing business is logged and skipped; the cycle itself does not fail.
            await PrepareCycleAsync(provider);
        }
        finally
        {
            await _fixture.ScalarAsync($"DROP TRIGGER [outreach].[{trigger}]; SELECT 1;");
        }

        Assert.Equal(SenderActive, await SenderStatusAsync(sender));
        Assert.Equal(Queued, await StatusAsync(queued));
    }

    [SkippableFact]
    public async Task SenderApproval_NeedsAPassedTest_AndAConnectionChangeClearsIt()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var business = await SeedBusinessAsync();
        var sender = await InsertSenderAsync(business, "mail.own.example", approve: false);

        using (var scope = provider.CreateScope())
        {
            var senders = scope.ServiceProvider.GetRequiredService<SenderAccountService>();
            Assert.False((await senders.ApproveAsync(business, sender, AdminUserId, isSuperAdmin: true)).Success);

            await scope.ServiceProvider.GetRequiredService<SenderAccountRepository>()
                .RecordTestResultAsync(sender, business, "Passed: ok", isPassed: true);
            Assert.True((await senders.ApproveAsync(business, sender, AdminUserId, isSuperAdmin: true)).Success);
        }
        Assert.Equal(SenderActive, await SenderStatusAsync(sender));

        // A host change sends the account back to Pending approval and clears the test.
        using (var scope = provider.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<SenderAccountRepository>();
            var account = await repository.GetByIdAsync(sender, business);
            account!.Host = "mail.changed.example";
            var update = await repository.UpdateSettingsAsync(account, newPasswordCipher: null);
            Assert.True(update.IsApprovalReset);

            var reloaded = await repository.GetByIdAsync(sender, business);
            Assert.Equal(SenderAccountStatus.PendingApproval, reloaded!.Status);
            Assert.False(reloaded.IsLastTestPassed);
            Assert.Null(reloaded.LastTestAtUtc);

            var senders = scope.ServiceProvider.GetRequiredService<SenderAccountService>();
            Assert.False((await senders.ApproveAsync(business, sender, AdminUserId, isSuperAdmin: true)).Success);
        }
        Assert.Equal(SenderPending, await SenderStatusAsync(sender));
    }

    // ------------------------------------------------------------------ setup

    private async Task<int> InsertBusinessAsync() =>
        Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Admin test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    /// <summary>A new business with a grant row written by SQL, the way the founder maintains it.</summary>
    private async Task<int> SeedBusinessAsync(bool isEnabled = true, bool isPlatformSmtpAllowed = false)
    {
        var business = await InsertBusinessAsync();
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[BusinessEnhancedModule]
                ([BusinessId], [ModuleKey], [IsEnabled], [IsPlatformSmtpAllowed], [GrantedByUserId], [GrantedAtUtc],
                 [TermsAcceptedAtUtc], [TermsAcceptedByUserId])
            VALUES ({business}, N'{PortalModules.ColdOutreach}', {(isEnabled ? 1 : 0)}, {(isPlatformSmtpAllowed ? 1 : 0)},
                    N'{AdminUserId}', GETUTCDATE(), GETUTCDATE(), N'{AdminUserId}');
            SELECT 1;");
        return business;
    }

    private async Task<int> InsertSenderAsync(int business, string host, bool approve)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await using var context = _fixture.CreateContext();
        var senders = new SenderAccountRepository(context);
        var id = await senders.InsertAsync(new SenderAccount
        {
            BusinessId = business,
            Host = host,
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

        if (approve)
        {
            await senders.RecordTestResultAsync(id, business, "Passed: test", isPassed: true);
            Assert.True(await senders.ApproveAsync(id, business, AdminUserId));
        }
        return id;
    }

    private async Task<int> InsertCampaignAsync(int business, int sender) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Admin test campaign', 2, 2, {sender}, 'US', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    /// <summary>A message moved to <paramref name="status"/> through the normal repository transitions.</summary>
    private async Task<int> InsertMessageAsync(int business, int campaign, int sender, string email, byte status)
    {
        var prospect = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({business}, {campaign}, N'Prospect', N'{email}', N'{email}', N'https://source.example/about', 2);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var message = new OutreachMessage
        {
            BusinessId = business,
            ProspectCampaignId = campaign,
            ProspectId = prospect,
            MessageSequence = 1,
            SenderAccountId = sender,
            RecipientAddress = email,
            Subject = "Speaker coordination",
            Body = "Hello,\n\nWould a short look help?",
            OptOutToken = OptOutTokenGenerator.NewToken()
        };
        var id = await messages.InsertAsync(message);
        if (status == Draft)
            return id;

        Assert.True(await messages.ApproveAsync(id, business, OutreachTextRules.ComputeContentHash(message.Subject, message.Body),
            "user-1", ApprovalKind.Manual, null, null));
        if (status == Approved)
            return id;

        Assert.True(await messages.PromoteToQueuedAsync(id, business, DateTime.UtcNow.AddSeconds(-1)));
        if (status == Queued)
            return id;

        Assert.True(await messages.ClaimAsync(id, business, DateTime.UtcNow, null, false));
        return id;
    }

    private static async Task<List<DispatchAccount>> PrepareCycleAsync(ServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OutreachDispatchService>().PrepareCycleAsync(DateTime.UtcNow);
    }

    /// <summary>The real gate and dispatcher, with the plan check and the outside world faked.</summary>
    private ServiceProvider BuildProvider(Func<int, bool>? isInPlan = null, OutreachOptions? options = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(options ?? new OutreachOptions());
        services.AddScoped<PortalDbContext>(_ => _fixture.CreateContext());

        services.AddScoped(sp => new BusinessEnhancedModuleRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new CompliancePolicyRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new OutreachMarketRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new EvaluationGroupRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped<OutreachMarketService>();
        services.AddScoped(sp => new OutreachMarketRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new EvaluationGroupRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped<OutreachMarketService>();
        services.AddScoped(sp => new OutreachProfileRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new AuditEntryRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new SenderAccountRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ReadinessItemRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new CampaignLimitRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new CampaignTestMailboxRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ReplyMailboxRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new OutreachQuotaRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new OutreachMessageRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new SuppressionRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ProspectEligibilityRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new SendAttemptRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new DeliveryFailureRuleRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ProspectCampaignRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ProspectRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ProspectActivityRepository(sp.GetRequiredService<PortalDbContext>()));

        var inPlan = isInPlan ?? (_ => true);
        var plan = new Mock<IPlanCheckService>();
        plan.Setup(p => p.IsModuleInPlanAsync(It.IsAny<int>(), PortalModules.ColdOutreach))
            .ReturnsAsync((int businessId, string _) => inPlan(businessId));
        services.AddSingleton(plan.Object);
        services.AddSingleton(new PlatformMailIdentity { SmtpHost = PlatformHost });
        services.AddSingleton(Mock.Of<ISmtpConnectionTester>());
        services.AddSingleton(Mock.Of<ISenderPasswordProtector>());
        services.AddSingleton(Mock.Of<IOutreachAdminAlert>());
        services.AddSingleton(Mock.Of<IOutreachMailSender>());

        services.AddScoped<OutreachTransaction>();
        services.AddScoped<IOutreachGateService, OutreachGateService>();
        services.AddScoped<SenderAccountService>();
        services.AddScoped<OutreachProfileService>();
        services.AddScoped<CompliancePolicyService>();
        services.AddScoped<ReadinessService>();
        services.AddScoped<SuppressionService>();
        services.AddScoped<CampaignOutreachService>();
        services.AddScoped<EligibilityService>();
        services.AddScoped<DeliveryFailureActionService>();
        services.AddScoped<OutreachAfterAcceptanceService>();
        services.AddScoped<FollowUpScheduler>();
        services.AddScoped<OutreachDispatchService>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private async Task<byte> StatusAsync(int messageId) =>
        Convert.ToByte(await _fixture.ScalarAsync($"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {messageId}"));

    private async Task<byte> SenderStatusAsync(int senderId) =>
        Convert.ToByte(await _fixture.ScalarAsync($"SELECT [SenderAccountStatusTypeId] FROM [outreach].[SenderAccount] WHERE [Id] = {senderId}"));
}
