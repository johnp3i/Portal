using Microsoft.Extensions.DependencyInjection;
using Moq;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 16.2 against real SQL Server (the cascades are SQL, so the repositories are real): manual
/// outcomes and their cascades (R22.4 to R22.7, R21.9 to R21.11), the hard bounce reason and the
/// "2 hard bounces in the first 20 sends" stop trigger (R25.11, R33.16), and the rule that a
/// Permanent recipient rule never pauses a sender (R17.1, R33.18). Every test seeds its own business.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class OutcomeIntegrationTests
{
    private const string OperatorId = "operator-outcomes";
    private const byte Draft = 1, Approved = 2, Queued = 3, Accepted = 5, Cancelled = 8;
    private const byte SenderActive = 2;

    private readonly OutreachSqlFixture _fixture;

    public OutcomeIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task OptOutByReply_NeedsAReason_ThenSuppressesTheAddress_AndCancelsEveryUnsentEmail()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, campaign, sender) = await SeedAsync();
        var prospect = await InsertProspectAsync(business, campaign, "info@optout-reply.example");
        await InsertMessageAsync(business, campaign, sender, prospect, "info@optout-reply.example", 1, Accepted);
        var followUp = await InsertMessageAsync(business, campaign, sender, prospect, "info@optout-reply.example", 2, Draft);

        using var scope = provider.CreateScope();
        var outcomes = scope.ServiceProvider.GetRequiredService<OutcomeService>();

        // R21.10: no reason, no entry.
        Assert.False((await outcomes.RecordAsync(business, prospect, campaign, OutcomeType.OptOut, "  ", null, OperatorId, DateTime.UtcNow)).Success);
        Assert.Equal(0, await SuppressionCountAsync(business));

        var result = await outcomes.RecordAsync(business, prospect, campaign, OutcomeType.OptOut, "Replied: please remove us", null, OperatorId, DateTime.UtcNow);
        Assert.True(result.Success, result.Message);
        Assert.True(result.Data!.IsAddressSuppressed);

        Assert.Equal(Cancelled, await StatusAsync(followUp));
        Assert.Equal((byte)SuppressionSource.Reply, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [SuppressionSourceTypeId] FROM [outreach].[Suppression] WHERE [BusinessId] = {business} AND [KeyValue] = N'info@optout-reply.example'")));
        Assert.Equal(OperatorId, await _fixture.ScalarAsync(
            $"SELECT [CreatedByUserId] FROM [outreach].[Suppression] WHERE [BusinessId] = {business}"));
        Assert.Equal(1, await OutcomeCountAsync(prospect, OutcomeType.OptOut));
        Assert.Equal(1, await ActivityCountAsync(prospect));
    }

    [SkippableFact]
    public async Task NegativeReply_CancelsEveryUnsentEmail_AndBlocksTheAddressInEveryCampaign()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, campaign, sender) = await SeedAsync();
        var other = await InsertCampaignAsync(business, sender);
        var prospect = await InsertProspectAsync(business, campaign, "events@negative.example");
        await InsertMessageAsync(business, campaign, sender, prospect, "events@negative.example", 1, Accepted);
        var followUp = await InsertMessageAsync(business, campaign, sender, prospect, "events@negative.example", 2, Approved);

        // The same company address as a prospect of another campaign.
        var elsewhere = await InsertProspectAsync(business, other, "events@negative.example");
        var elsewhereEmail = await InsertMessageAsync(business, other, sender, elsewhere, "events@negative.example", 1, Queued);

        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<OutcomeService>()
            .RecordAsync(business, prospect, campaign, OutcomeType.NegativeReply, "Not interested", null, OperatorId, DateTime.UtcNow);

        Assert.True(result.Success, result.Message);
        Assert.Equal(Cancelled, await StatusAsync(followUp));
        Assert.Equal(Cancelled, await StatusAsync(elsewhereEmail));
        Assert.Equal((byte)SuppressionSource.Objection, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [SuppressionSourceTypeId] FROM [outreach].[Suppression] WHERE [BusinessId] = {business}")));
        // The negative sentiment marks the prospect as a stop point on the working list.
        Assert.Equal(OutcomeService.SentimentNegative, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT TOP (1) [Sentiment] FROM [sales].[ProspectActivity] WHERE [ProspectId] = {prospect} ORDER BY [Id] DESC")));
    }

    [SkippableFact]
    public async Task PositiveReply_CancelsOnlyTheUnsentFollowUp()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, campaign, sender) = await SeedAsync();
        var prospect = await InsertProspectAsync(business, campaign, "hello@positive.example");
        var initial = await InsertMessageAsync(business, campaign, sender, prospect, "hello@positive.example", 1, Accepted);
        var followUp = await InsertMessageAsync(business, campaign, sender, prospect, "hello@positive.example", 2, Approved);

        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<OutcomeService>()
            .RecordAsync(business, prospect, campaign, OutcomeType.PositiveReply, "Wants a demo next week", null, OperatorId, DateTime.UtcNow);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, result.Data!.CancelledMessages);
        Assert.Equal(Cancelled, await StatusAsync(followUp));
        Assert.Equal(Accepted, await StatusAsync(initial));
        Assert.Equal(0, await SuppressionCountAsync(business));
        Assert.Equal(initial, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT [OutreachMessageId] FROM [outreach].[OutcomeRecord] WHERE [ProspectId] = {prospect}")));
    }

    [SkippableFact]
    public async Task OutOfOffice_ChangesNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, campaign, sender) = await SeedAsync();
        var prospect = await InsertProspectAsync(business, campaign, "office@away.example");
        await InsertMessageAsync(business, campaign, sender, prospect, "office@away.example", 1, Accepted);
        var followUp = await InsertMessageAsync(business, campaign, sender, prospect, "office@away.example", 2, Draft);

        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<OutcomeService>()
            .RecordAsync(business, prospect, campaign, OutcomeType.OutOfOffice, "Back on Monday", null, OperatorId, DateTime.UtcNow);

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, result.Data!.CancelledMessages);
        Assert.Equal(Draft, await StatusAsync(followUp));
        Assert.Equal(0, await SuppressionCountAsync(business));
        Assert.Equal(1, await ActivityCountAsync(prospect));
    }

    [SkippableFact]
    public async Task HardBounce_NeedsARealSentEmailAndAPermanentRecipientReason()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, campaign, sender) = await SeedAsync();
        var prospect = await InsertProspectAsync(business, campaign, "nobody@bounce.example");
        await InsertMessageAsync(business, campaign, sender, prospect, "nobody@bounce.example", 1, Approved);

        using var scope = provider.CreateScope();
        var outcomes = scope.ServiceProvider.GetRequiredService<OutcomeService>();
        var reasons = await outcomes.GetHardBounceReasonsAsync();
        Assert.NotEmpty(reasons);
        Assert.All(reasons, rule => Assert.Equal(DeliveryFailureClass.PermanentRecipient, rule.FailureClass));

        // Nothing was accepted yet: a bounce is impossible.
        Assert.False((await outcomes.RecordAsync(business, prospect, campaign, OutcomeType.HardBounce, null, reasons[0].Id, OperatorId, DateTime.UtcNow)).Success);

        // A reason that is not a Permanent recipient rule is refused.
        var policyRule = Convert.ToInt32(await _fixture.ScalarAsync(
            "SELECT TOP (1) [Id] FROM [outreach].[DeliveryFailureRule] WHERE [DeliveryFailureClassTypeId] <> 1 AND [IsActive] = 1"));
        var accepted = await InsertProspectAsync(business, campaign, "gone@bounce.example");
        await InsertMessageAsync(business, campaign, sender, accepted, "gone@bounce.example", 1, Accepted);
        Assert.False((await outcomes.RecordAsync(business, accepted, campaign, OutcomeType.HardBounce, null, policyRule, OperatorId, DateTime.UtcNow)).Success);

        var result = await outcomes.RecordAsync(business, accepted, campaign, OutcomeType.HardBounce, "Bounce in the mailbox", reasons[0].Id, OperatorId, DateTime.UtcNow);
        Assert.True(result.Success, result.Message);
        Assert.True(result.Data!.IsAddressSuppressed);
        Assert.Equal((byte)SuppressionSource.HardBounce, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [SuppressionSourceTypeId] FROM [outreach].[Suppression] WHERE [BusinessId] = {business} AND [KeyValue] = N'gone@bounce.example'")));
        Assert.Equal(reasons[0].Id, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT [DeliveryFailureRuleId] FROM [outreach].[OutcomeRecord] WHERE [ProspectId] = {accepted}")));
    }

    [SkippableFact]
    public async Task SecondHardBounceInTheFirst20Sends_PausesTheCampaign_TheFirstDoesNot()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, campaign, sender) = await SeedAsync();
        var first = await InsertProspectAsync(business, campaign, "a@first.example");
        await InsertMessageAsync(business, campaign, sender, first, "a@first.example", 1, Accepted);
        var second = await InsertProspectAsync(business, campaign, "b@second.example");
        await InsertMessageAsync(business, campaign, sender, second, "b@second.example", 1, Accepted);
        var waiting = await InsertProspectAsync(business, campaign, "c@waiting.example");
        var waitingEmail = await InsertMessageAsync(business, campaign, sender, waiting, "c@waiting.example", 1, Approved);

        using var scope = provider.CreateScope();
        var outcomes = scope.ServiceProvider.GetRequiredService<OutcomeService>();
        var reason = (await outcomes.GetHardBounceReasonsAsync())[0].Id;

        var one = await outcomes.RecordAsync(business, first, campaign, OutcomeType.HardBounce, null, reason, OperatorId, DateTime.UtcNow);
        Assert.False(one.Data!.IsCampaignPaused);
        Assert.False(await IsCampaignPausedAsync(campaign));

        var two = await outcomes.RecordAsync(business, second, campaign, OutcomeType.HardBounce, null, reason, OperatorId, DateTime.UtcNow);
        Assert.True(two.Data!.IsCampaignPaused);
        Assert.True(await IsCampaignPausedAsync(campaign));
        Assert.Equal(Cancelled, await StatusAsync(waitingEmail));
    }

    [SkippableFact]
    public async Task AHardBounceAfterTheFirst20Sends_DoesNotPauseTheCampaign()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, campaign, sender) = await SeedAsync();
        var prospects = new List<int>();
        for (var i = 1; i <= 21; i++)
        {
            var prospect = await InsertProspectAsync(business, campaign, $"p{i}@many.example");
            await InsertMessageAsync(business, campaign, sender, prospect, $"p{i}@many.example", 1, Accepted);
            prospects.Add(prospect);
        }

        using var scope = provider.CreateScope();
        var outcomes = scope.ServiceProvider.GetRequiredService<OutcomeService>();
        var reason = (await outcomes.GetHardBounceReasonsAsync())[0].Id;

        // One bounce inside the first 20 and one at send 21: still only one counts.
        Assert.False((await outcomes.RecordAsync(business, prospects[0], campaign, OutcomeType.HardBounce, null, reason, OperatorId, DateTime.UtcNow)).Data!.IsCampaignPaused);
        Assert.False((await outcomes.RecordAsync(business, prospects[20], campaign, OutcomeType.HardBounce, null, reason, OperatorId, DateTime.UtcNow)).Data!.IsCampaignPaused);
        Assert.False(await IsCampaignPausedAsync(campaign));
    }

    [SkippableFact]
    public async Task APermanentRecipientRule_NeverPausesTheSender_EvenWithThePauseAction()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, campaign, sender) = await SeedAsync();
        var prospect = await InsertProspectAsync(business, campaign, "x@rule.example");
        var email = await InsertMessageAsync(business, campaign, sender, prospect, "x@rule.example", 1, Accepted);

        using var scope = provider.CreateScope();
        var message = await scope.ServiceProvider.GetRequiredService<OutreachMessageRepository>().GetByIdAsync(email, business);
        var misconfigured = new DeliveryFailureRule
        {
            ReasonName = "Misconfigured recipient rule",
            FailureClass = DeliveryFailureClass.PermanentRecipient,
            Action = DeliveryFailureAction.PauseSender,
            IsHardBounce = false
        };
        var applied = await scope.ServiceProvider.GetRequiredService<DeliveryFailureActionService>().ApplyAsync(business, message!, misconfigured);

        Assert.False(applied.IsSenderPaused);
        Assert.Equal(SenderActive, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [SenderAccountStatusTypeId] FROM [outreach].[SenderAccount] WHERE [Id] = {sender}")));
    }

    [SkippableFact]
    public async Task AnOverlongNote_IsRejected_AndNothingIsWritten()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var provider = BuildProvider();
        var (business, campaign, sender) = await SeedAsync();
        var prospect = await InsertProspectAsync(business, campaign, "long@note.example");
        await InsertMessageAsync(business, campaign, sender, prospect, "long@note.example", 1, Accepted);

        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<OutcomeService>()
            .RecordAsync(business, prospect, campaign, OutcomeType.Question, new string('n', 1001), null, OperatorId, DateTime.UtcNow);

        Assert.False(result.Success);
        Assert.Equal(0, await OutcomeCountAsync(prospect, OutcomeType.Question));
        Assert.Equal(0, await ActivityCountAsync(prospect));
    }

    // ------------------------------------------------------------------ setup

    private async Task<(int Business, int Campaign, int Sender)> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Outcome test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[BusinessEnhancedModule]
                ([BusinessId], [ModuleKey], [IsEnabled], [IsPlatformSmtpAllowed], [GrantedByUserId], [GrantedAtUtc], [TermsAcceptedAtUtc], [TermsAcceptedByUserId])
            VALUES ({business}, N'{PortalModules.ColdOutreach}', 1, 0, N'{OperatorId}', GETUTCDATE(), GETUTCDATE(), N'{OperatorId}');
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
            SendDaysMask = 127,
            SendWindowStartLocal = new TimeOnly(0, 0),
            SendWindowEndLocal = new TimeOnly(23, 59, 59),
            TimeZoneId = "Europe/London",
            Signature = "Sender"
        });
        await senders.RecordTestResultAsync(sender, business, "Passed: test", isPassed: true);
        Assert.True(await senders.ApproveAsync(sender, business, OperatorId));

        return (business, await InsertCampaignAsync(business, sender), sender);
    }

    private async Task<int> InsertCampaignAsync(int business, int sender) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Outcome test campaign', 2, 2, {sender}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    private async Task<int> InsertProspectAsync(int business, int campaign, string email) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({business}, {campaign}, N'Prospect {email}', N'{email}', N'{email}', N'https://source.example/about', 3);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    /// <summary>One message moved to <paramref name="status"/> through the normal transitions.</summary>
    private async Task<int> InsertMessageAsync(int business, int campaign, int sender, int prospect, string email, byte sequence, byte status)
    {
        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var message = new OutreachMessage
        {
            BusinessId = business,
            ProspectCampaignId = campaign,
            ProspectId = prospect,
            MessageSequence = sequence,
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
            OperatorId, ApprovalKind.Manual, null, null));
        if (status == Approved)
            return id;

        Assert.True(await messages.PromoteToQueuedAsync(id, business, DateTime.UtcNow.AddSeconds(-1)));
        if (status == Queued)
            return id;

        Assert.True(await messages.ClaimAsync(id, business, DateTime.UtcNow, null, false));
        Assert.True(await messages.MarkAcceptedAsync(id, business, DateTime.UtcNow, $"<{Guid.NewGuid():N}@own.example>", "250 OK"));
        return id;
    }

    private async Task<byte> StatusAsync(int message) =>
        Convert.ToByte(await _fixture.ScalarAsync($"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {message}"));

    private async Task<int> SuppressionCountAsync(int business) =>
        Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[Suppression] WHERE [BusinessId] = {business}"));

    private async Task<int> OutcomeCountAsync(int prospect, OutcomeType type) =>
        Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[OutcomeRecord] WHERE [ProspectId] = {prospect} AND [OutcomeTypeId] = {(byte)type}"));

    private async Task<int> ActivityCountAsync(int prospect) =>
        Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [sales].[ProspectActivity] WHERE [ProspectId] = {prospect}"));

    private async Task<bool> IsCampaignPausedAsync(int campaign) =>
        Convert.ToBoolean(await _fixture.ScalarAsync($"SELECT [IsOutreachPaused] FROM [sales].[ProspectCampaign] WHERE [Id] = {campaign}"));

    /// <summary>The real outcome, suppression and failure-action services; the outside world faked.</summary>
    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new OutreachOptions());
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
        services.AddScoped(sp => new OutcomeRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ProspectCampaignRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ProspectRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new ProspectActivityRepository(sp.GetRequiredService<PortalDbContext>()));

        var plan = new Mock<IPlanCheckService>();
        plan.Setup(p => p.IsModuleInPlanAsync(It.IsAny<int>(), PortalModules.ColdOutreach)).ReturnsAsync(true);
        services.AddSingleton(plan.Object);
        services.AddSingleton(new PlatformMailIdentity { SmtpHost = "mail.platform.example" });
        services.AddSingleton(Mock.Of<ISmtpConnectionTester>());
        services.AddSingleton(Mock.Of<ISenderPasswordProtector>());
        services.AddSingleton(Mock.Of<IOutreachAdminAlert>());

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
        services.AddScoped<OutcomeService>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
