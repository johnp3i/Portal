using Microsoft.Extensions.DependencyInjection;
using Moq;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Portal.Web.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 10.5: the dispatcher guarantees against real SQL Server (migrations 235 to 238 on a
/// throwaway database), with the SMTP sender replaced by a fake. Every test gets its own sender
/// account and campaign, so counters, leases and spacing never leak between tests.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class DispatcherClaimIntegrationTests
{
    private const int BusinessId = OutreachSqlFixture.BusinessId;
    private const string Market = "US";

    private readonly OutreachSqlFixture _fixture;

    public DispatcherClaimIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task TwoWorkersClaimingTheSameQueuedMessage_ExactlyOneGetsIt()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        var messageId = await QueueMessageAsync(setup, "info@claimrace.example", promote: true);
        var now = DateTime.UtcNow;

        async Task<bool> WorkerAsync()
        {
            await using var context = _fixture.CreateContext();
            var messages = new OutreachMessageRepository(context);
            await using var transaction = await context.Database.BeginTransactionAsync();
            var picked = await messages.PickNextDueAsync(BusinessId, setup.SenderId, now);
            var claimed = picked != null && await messages.ClaimAsync(picked.Id, BusinessId, now, null, false);
            await Task.Delay(200); // hold the lock while the other worker tries
            await transaction.CommitAsync();
            return claimed;
        }

        var results = await Task.WhenAll(WorkerAsync(), WorkerAsync(), WorkerAsync());

        Assert.Single(results, claimed => claimed);
        Assert.Equal((byte)OutreachMessageStatus.Sending, Convert.ToByte(await StatusAsync(messageId)));
    }

    [SkippableFact]
    public async Task TwoDispatcherInstancesOnTheSameAccount_SendExactlyOnce()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        await QueueMessageAsync(setup, "info@leaserace.example");
        var sender = new FakeMailSender(Accepted, delay: TimeSpan.FromMilliseconds(500));
        using var provider = BuildProvider(sender);

        var results = await Task.WhenAll(
            ProcessAsync(provider, setup, "instance-a"),
            ProcessAsync(provider, setup, "instance-b"));

        Assert.Equal(1, sender.SendCount);
        Assert.Contains(DispatchStepResult.Accepted, results);
    }

    [SkippableFact]
    public async Task ConcurrentReservations_NeverExceedTheLimits_AndTheLowestWins()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        var day = new DateOnly(2031, 3, 3);

        async Task<bool> ReserveAsync(int accountLimit, int campaignLimit)
        {
            await using var context = _fixture.CreateContext();
            return await new OutreachQuotaRepository(context).TryReserveAsync(setup.SenderId, setup.CampaignId, day, accountLimit, campaignLimit);
        }

        // Account limit 3 is the lowest.
        var first = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => ReserveAsync(3, 5)));
        Assert.Equal(3, first.Count(reserved => reserved));

        // Campaign limit 4 is now the lowest; the account counter must not move past the refusals.
        var second = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => ReserveAsync(10, 4)));
        Assert.Equal(1, second.Count(reserved => reserved));

        await using var check = _fixture.CreateContext();
        var quota = new OutreachQuotaRepository(check);
        Assert.Equal(4, await quota.GetSenderUsedAsync(setup.SenderId, day));
        Assert.Equal(4, await quota.GetCampaignUsedAsync(setup.CampaignId, day));
    }

    [SkippableFact]
    public async Task DispatchKey_SecondRealInsertIsRejected_ButADryRunRowDoesNotBlockTheRealOne()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        var prospectId = await InsertProspectAsync(setup, "info@dispatchkey.example");
        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);

        var dryRun = NewMessage(setup, prospectId, "test@internal.example");
        dryRun.IsDryRun = true;
        await messages.InsertAsync(dryRun);

        Assert.True(await messages.InsertAsync(NewMessage(setup, prospectId, "info@dispatchkey.example")) > 0);
        await Assert.ThrowsAsync<DuplicateDispatchKeyException>(
            () => messages.InsertAsync(NewMessage(setup, prospectId, "info@dispatchkey.example")));
    }

    [SkippableFact]
    public async Task MessageLeftInSending_BecomesUnknownAfterRestart_AndIsNeverClaimedAgain()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        var messageId = await QueueMessageAsync(setup, "info@restartsweep.example", promote: true);
        await using (var context = _fixture.CreateContext())
        {
            Assert.True(await new OutreachMessageRepository(context).ClaimAsync(messageId, BusinessId, DateTime.UtcNow.AddMinutes(-10), null, false));
        }

        var sender = new FakeMailSender(Accepted);
        using var provider = BuildProvider(sender);
        using (var scope = provider.CreateScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<OutreachDispatchService>().RecoverAfterRestartAsync(DateTime.UtcNow) >= 1);
        }

        Assert.Equal((byte)OutreachMessageStatus.Unknown, Convert.ToByte(await StatusAsync(messageId)));
        Assert.Equal("restart", await _fixture.ScalarAsync($"SELECT [StatusReason] FROM [outreach].[OutreachMessage] WHERE [Id] = {messageId}"));
        Assert.Equal(DispatchStepResult.NothingDue, await ProcessAsync(provider, setup, "instance-a"));
        Assert.Equal(0, sender.SendCount);
    }

    [SkippableFact]
    public async Task AfterAccepted_TheActivityExistsExactlyOnce_EvenWhenTheWriteRunsTwice()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        var messageId = await QueueMessageAsync(setup, "info@activityonce.example");
        var sender = new FakeMailSender(Accepted);
        using var provider = BuildProvider(sender);

        Assert.Equal(DispatchStepResult.Accepted, await ProcessAsync(provider, setup, "instance-a"));

        using (var scope = provider.CreateScope())
        {
            var afterAcceptance = scope.ServiceProvider.GetRequiredService<OutreachAfterAcceptanceService>();
            Assert.False(await afterAcceptance.WriteAsync(BusinessId, messageId));
            Assert.True(await afterAcceptance.WriteWithRetriesAsync(BusinessId, messageId));
        }

        var prospectId = Convert.ToInt32(await _fixture.ScalarAsync($"SELECT [ProspectId] FROM [outreach].[OutreachMessage] WHERE [Id] = {messageId}"));
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [sales].[ProspectActivity] WHERE [ProspectId] = {prospectId} AND [ActivityTypeId] = 3")));
        Assert.NotNull(await _fixture.ScalarAsync($"SELECT [ProspectActivityId] FROM [outreach].[OutreachMessage] WHERE [Id] = {messageId}"));
        Assert.Equal((byte)3, Convert.ToByte(await _fixture.ScalarAsync($"SELECT [Status] FROM [sales].[Prospect] WHERE [Id] = {prospectId}")));

        // R19.2: the stored Message-ID is the one the sender received, on the sender's domain.
        var stored = (string?)await _fixture.ScalarAsync($"SELECT [MessageIdHeader] FROM [outreach].[OutreachMessage] WHERE [Id] = {messageId}");
        Assert.Equal(sender.Sent.Single().MessageId, stored);
        Assert.EndsWith("@pro.example", stored);
        Assert.Equal(1, await SenderUsedTodayAsync(setup));
    }

    [SkippableFact]
    public async Task AddressSuppressedAfterQueueing_IsCancelled_AndNeverHandedToTheSender()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        var messageId = await QueueMessageAsync(setup, "info@suppressedlater.example", promote: true);
        await using (var context = _fixture.CreateContext())
        {
            await new SuppressionRepository(context).InsertIfMissingAsync(new Suppression
            {
                BusinessId = BusinessId, KeyType = SuppressionKeyType.Address, KeyValue = "info@suppressedlater.example",
                Source = SuppressionSource.Manual, Reason = "test"
            });
        }

        var sender = new FakeMailSender(Accepted);
        using var provider = BuildProvider(sender);

        Assert.Equal(DispatchStepResult.Cancelled, await ProcessAsync(provider, setup, "instance-a"));
        Assert.Equal(0, sender.SendCount);
        Assert.Equal((byte)OutreachMessageStatus.Cancelled, Convert.ToByte(await StatusAsync(messageId)));
        var reason = (string?)await _fixture.ScalarAsync($"SELECT [StatusReason] FROM [outreach].[OutreachMessage] WHERE [Id] = {messageId}");
        Assert.Contains(DispatchCheckNames.NotSuppressed, reason);
        Assert.Equal(0, await SenderUsedTodayAsync(setup));
    }

    [SkippableFact]
    public async Task AmbiguousOutcome_LeavesUnknown_QuotaConsumed_AndNoRetry()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        var messageId = await QueueMessageAsync(setup, "info@ambiguous.example");
        var sender = new FakeMailSender(_ => Result(new SmtpAttemptResult(SendStep.Data, false, null, "The connection was lost during submission.")));
        using var provider = BuildProvider(sender);

        Assert.Equal(DispatchStepResult.Unknown, await ProcessAsync(provider, setup, "instance-a"));

        Assert.Equal((byte)OutreachMessageStatus.Unknown, Convert.ToByte(await StatusAsync(messageId)));
        Assert.Null(await _fixture.ScalarAsync($"SELECT [NextAttemptAtUtc] FROM [outreach].[OutreachMessage] WHERE [Id] = {messageId}"));
        Assert.Equal(1, await SenderUsedTodayAsync(setup));
        Assert.Equal((byte)SendDecision.Unknown, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [SendDecisionTypeId] FROM [outreach].[SendAttempt] WHERE [OutreachMessageId] = {messageId}")));

        // Nothing is retried on a later cycle.
        await ResetSpacingAsync(setup);
        Assert.Equal(DispatchStepResult.NothingDue, await ProcessAsync(provider, setup, "instance-a"));
        Assert.Equal(1, sender.SendCount);
    }

    [SkippableFact]
    public async Task HardBounceAtSubmission_FailsWithoutRetry_SuppressesTheAddress_AndKeepsTheSenderHealthy()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        var messageId = await QueueMessageAsync(setup, "nobody@bounce.example");
        var sender = new FakeMailSender(_ => Result(new SmtpAttemptResult(SendStep.Recipient, false, 550, "550 5.1.1 User unknown")));
        using var provider = BuildProvider(sender);

        Assert.Equal(DispatchStepResult.Failed, await ProcessAsync(provider, setup, "instance-a"));

        Assert.Equal((byte)OutreachMessageStatus.Failed, Convert.ToByte(await StatusAsync(messageId)));
        Assert.Equal(0, await SenderUsedTodayAsync(setup)); // R14.4: released
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            "SELECT COUNT(*) FROM [outreach].[Suppression] WHERE [KeyValue] = N'nobody@bounce.example'")));
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT [ConsecutiveFailureCount] FROM [outreach].[SenderAccount] WHERE [Id] = {setup.SenderId}")));
        Assert.NotNull(await _fixture.ScalarAsync(
            $"SELECT [DeliveryFailureRuleId] FROM [outreach].[SendAttempt] WHERE [OutreachMessageId] = {messageId}"));
    }

    [SkippableFact]
    public async Task ConnectionFailureBeforeData_IsRetriedLater_WithTheQuotaKept()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        var messageId = await QueueMessageAsync(setup, "info@retrylater.example");
        var sender = new FakeMailSender(_ => Result(new SmtpAttemptResult(SendStep.Connect, false, null, "The mail server could not be reached while connecting.")));
        using var provider = BuildProvider(sender);

        Assert.Equal(DispatchStepResult.RetryScheduled, await ProcessAsync(provider, setup, "instance-a"));

        Assert.Equal((byte)OutreachMessageStatus.Queued, Convert.ToByte(await StatusAsync(messageId)));
        Assert.Equal(1, await SenderUsedTodayAsync(setup));
        var nextAttempt = (DateTime?)await _fixture.ScalarAsync($"SELECT [NextAttemptAtUtc] FROM [outreach].[OutreachMessage] WHERE [Id] = {messageId}");
        Assert.True(nextAttempt > DateTime.UtcNow);
    }

    [SkippableFact]
    public async Task OutsideTheMarketPolicy_TheMessageIsHeld_NotSent_AndNotCancelled()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync(marketCode: "UK"); // the seeded UK policy stays Draft
        var messageId = await QueueMessageAsync(setup, "info@heldpolicy.example");
        var sender = new FakeMailSender(Accepted);
        using var provider = BuildProvider(sender);

        await ProcessAsync(provider, setup, "instance-a");

        Assert.Equal(0, sender.SendCount);
        Assert.Equal((byte)OutreachMessageStatus.Approved, Convert.ToByte(await StatusAsync(messageId)));
        var reason = (string?)await _fixture.ScalarAsync($"SELECT [StatusReason] FROM [outreach].[OutreachMessage] WHERE [Id] = {messageId}");
        Assert.Contains(DispatchCheckNames.PolicyApproved, reason);
    }

    [SkippableFact]
    public async Task DisablingTheAssistant_CancelsUnsentEmails_AndNothingIsSent()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedCampaignAsync();
        var queuedId = await QueueMessageAsync(setup, "info@assistantoff.example", promote: true);
        var sender = new FakeMailSender(Accepted);
        using var provider = BuildProvider(sender);

        try
        {
            using (var scope = provider.CreateScope())
            {
                var assistant = scope.ServiceProvider.GetRequiredService<ColdOutreachAssistantService>();
                var disabled = await assistant.DisableAsync(BusinessId, "Test: stop everything", "user-1");
                Assert.True(disabled.Success);
                Assert.True(disabled.Data >= 1);
                Assert.False((await assistant.GetStatusAsync(BusinessId)).IsEnabled);
            }

            Assert.Equal((byte)OutreachMessageStatus.Cancelled, Convert.ToByte(await StatusAsync(queuedId)));
            Assert.Equal(DispatchStepResult.NothingDue, await ProcessAsync(provider, setup, "instance-a"));
            Assert.Equal(0, sender.SendCount);
        }
        finally
        {
            using var scope = provider.CreateScope();
            Assert.True((await scope.ServiceProvider.GetRequiredService<ColdOutreachAssistantService>().EnableAsync(BusinessId, "user-1")).Success);
        }
    }

    [SkippableFact]
    public async Task AHeldMessage_DoesNotBlockTheSendersOtherCampaigns()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var paused = await SeedCampaignAsync();
        var heldId = await QueueMessageAsync(paused, "info@heldfirst.example", promote: true);
        await _fixture.ScalarAsync($"UPDATE [sales].[ProspectCampaign] SET [IsOutreachPaused] = 1 WHERE [Id] = {paused.CampaignId}; SELECT 1;");
        var active = await SeedCampaignAsync(shareSenderWith: paused);
        var sentId = await QueueMessageAsync(active, "info@sentsecond.example", promote: true);
        var sender = new FakeMailSender(Accepted);
        using var provider = BuildProvider(sender);

        // First cycle picks the oldest message, which is held and moved back in the queue.
        Assert.Equal(DispatchStepResult.Held, await ProcessAsync(provider, paused, "instance-a"));
        Assert.Equal(DispatchStepResult.Accepted, await ProcessAsync(provider, paused, "instance-a"));

        Assert.Equal((byte)OutreachMessageStatus.Queued, Convert.ToByte(await StatusAsync(heldId)));
        Assert.Equal((byte)OutreachMessageStatus.Accepted, Convert.ToByte(await StatusAsync(sentId)));
        Assert.Equal(1, sender.SendCount);
    }

    // ------------------------------------------------------------------ setup

    private sealed record Setup(int CampaignId, int SenderId, int ProfileId);

    private static readonly SemaphoreSlim BusinessSetupLock = new(1, 1);
    private static bool _isBusinessReady;

    /// <summary>Grant, assistant and the US policy for business 1 (once), then a fresh sender, profile and campaign.</summary>
    private async Task<Setup> SeedCampaignAsync(string marketCode = Market, Setup? shareSenderWith = null)
    {
        await EnsureBusinessReadyAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];

        if (shareSenderWith != null)
        {
            var sharedCampaignId = Convert.ToInt32(await _fixture.ScalarAsync($@"
                INSERT INTO [sales].[ProspectCampaign]
                    ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [OutreachProfileId], [MarketCode],
                     [IsDryRun], [ActivatedByUserId], [ActivatedAtUtc])
                VALUES ({BusinessId}, N'Dispatch {suffix}', 2, 2, {shareSenderWith.SenderId}, {shareSenderWith.ProfileId}, '{marketCode}', 0, N'admin-1', GETUTCDATE());
                SELECT CAST(SCOPE_IDENTITY() AS INT);"));
            await _fixture.ScalarAsync($@"
                INSERT INTO [outreach].[ReadinessItem]
                    ([BusinessId], [ReadinessScopeTypeId], [SenderAccountId], [ProspectCampaignId], [ReadinessItemKeyTypeId],
                     [IsCompleted], [CompletedByUserId], [CompletedAtUtc])
                VALUES ({BusinessId}, 2, NULL, {sharedCampaignId}, 3, 1, N'admin-1', GETUTCDATE());
                SELECT 1;");
            return new Setup(sharedCampaignId, shareSenderWith.SenderId, shareSenderWith.ProfileId);
        }

        await using var context = _fixture.CreateContext();
        var profileId = await new OutreachProfileRepository(context).InsertAsync(new OutreachProfile
        {
            BusinessId = BusinessId,
            ProfileName = "Test " + suffix,
            PlatformName = "Chaplin Pro",
            ProductUrl = "https://chaplin.example",
            LegalEntityName = "3 Inventors Limited",
            RegistrationJurisdiction = "England and Wales",
            RegisteredOfficeAddress = "1 High Street, London",
            PrivacyNoticeUrl = "https://3inventors.example/privacy",
            ContactEmail = "privacy@3inventors.example",
            OptOutWording = "Reply or use the link to stop these emails.",
            OptOutBaseUrl = "https://portal.example"
        });

        var senders = new SenderAccountRepository(context);
        var senderId = await senders.InsertAsync(new SenderAccount
        {
            BusinessId = BusinessId,
            Host = "mail.pro.example",
            Port = 465,
            SecurityMode = SmtpSecurityMode.SslOnConnect,
            Username = $"sender{suffix}@pro.example",
            PasswordCipher = "cipher-not-a-secret",
            FromAddress = $"sender{suffix}@pro.example",
            DisplayName = "John Smith",
            DailyCap = 10,
            SendDaysMask = 127,
            SendWindowStartLocal = new TimeOnly(0, 0),
            SendWindowEndLocal = new TimeOnly(23, 59, 59),
            TimeZoneId = "Europe/London",
            Signature = "John Smith"
        });
        // R2.19: approval needs a passed connection test with the current settings.
        await senders.RecordTestResultAsync(senderId, BusinessId, "Passed: test", isPassed: true);
        Assert.True(await senders.ApproveAsync(senderId, BusinessId, "admin-1"));

        var campaignId = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [OutreachProfileId], [MarketCode],
                 [IsDryRun], [ActivatedByUserId], [ActivatedAtUtc])
            VALUES ({BusinessId}, N'Dispatch {suffix}', 2, 2, {senderId}, {profileId}, '{marketCode}', 0, N'admin-1', GETUTCDATE());
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[ReadinessItem]
                ([BusinessId], [ReadinessScopeTypeId], [SenderAccountId], [ProspectCampaignId], [ReadinessItemKeyTypeId],
                 [IsCompleted], [CompletedByUserId], [CompletedAtUtc])
            VALUES ({BusinessId}, 1, {senderId}, NULL, 1, 1, N'admin-1', GETUTCDATE()),
                   ({BusinessId}, 1, {senderId}, NULL, 2, 1, N'admin-1', GETUTCDATE()),
                   ({BusinessId}, 2, NULL, {campaignId}, 3, 1, N'admin-1', GETUTCDATE());
            SELECT 1;");

        return new Setup(campaignId, senderId, profileId);
    }

    private async Task EnsureBusinessReadyAsync()
    {
        await BusinessSetupLock.WaitAsync();
        try
        {
            if (_isBusinessReady)
                return;

            await _fixture.ScalarAsync($@"
                UPDATE [outreach].[BusinessEnhancedModule]
                SET [TermsAcceptedAtUtc] = ISNULL([TermsAcceptedAtUtc], GETUTCDATE()),
                    [TermsAcceptedByUserId] = ISNULL([TermsAcceptedByUserId], N'admin-1'),
                    [IsEnabled] = 1
                WHERE [BusinessId] = {BusinessId} AND [ModuleKey] = N'cold_outreach';
                UPDATE [notification].[BusinessAssistantSetting] SET [IsEnabled] = 1
                WHERE [BusinessId] = {BusinessId}
                  AND [AssistantTypeId] = (SELECT [Id] FROM [notification].[AssistantType] WHERE [Key] = N'cold_outreach');
                SELECT 1;");

            await using var context = _fixture.CreateContext();
            var policies = new CompliancePolicyRepository(context);
            if (await policies.GetApprovedAsync(BusinessId, Market) == null)
            {
                var policyId = await policies.InsertDraftAsync(BusinessId, Market, "test", null);
                Assert.True((await policies.ApproveAsync(policyId, BusinessId, "admin-1")).IsApproved);
            }

            _isBusinessReady = true;
        }
        finally
        {
            BusinessSetupLock.Release();
        }
    }

    private async Task<int> InsertProspectAsync(Setup setup, string email) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({BusinessId}, {setup.CampaignId}, N'Prospect', N'{email}', N'{email}', N'https://source.example/about', 2);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    /// <summary>An eligible prospect with an Approved first email; queued directly when <paramref name="promote"/> is set.</summary>
    private async Task<int> QueueMessageAsync(Setup setup, string email, bool promote = false)
    {
        var prospectId = await InsertProspectAsync(setup, email);
        await using var context = _fixture.CreateContext();
        var eligibility = new ProspectEligibilityRepository(context);
        await eligibility.UpsertImportFieldsAsync(BusinessId, prospectId, "limited company", "https://registry.example/company");
        Assert.True(await eligibility.SetVerifiedAsync(BusinessId, prospectId, "user-1", "https://source.example/contact"));

        var messages = new OutreachMessageRepository(context);
        var message = NewMessage(setup, prospectId, email);
        var id = await messages.InsertAsync(message);
        Assert.True(await messages.ApproveAsync(id, BusinessId, OutreachTextRules.ComputeContentHash(message.Subject, message.Body),
            "user-1", ApprovalKind.Manual, null, null));
        if (promote)
            Assert.True(await messages.PromoteToQueuedAsync(id, BusinessId, DateTime.UtcNow.AddSeconds(-1)));
        return id;
    }

    private static OutreachMessage NewMessage(Setup setup, int prospectId, string recipient) => new()
    {
        BusinessId = BusinessId,
        ProspectCampaignId = setup.CampaignId,
        ProspectId = prospectId,
        MessageSequence = 1,
        SenderAccountId = setup.SenderId,
        OutreachProfileId = setup.ProfileId,
        RecipientAddress = recipient,
        Subject = "Speaker coordination",
        Body = "Hello,\n\nWe help event teams keep speakers and files in one place.\n\nWould a short look help?",
        OptOutToken = OptOutTokenGenerator.NewToken()
    };

    // ------------------------------------------------------------------ dispatcher host

    private ServiceProvider BuildProvider(FakeMailSender mailSender)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new OutreachOptions { MinSpacingSeconds = 1, MaxSpacingSeconds = 1, MaxSmtpAttempts = 3, FailureThreshold = 3 });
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

        var gate = new Mock<IOutreachGateService>();
        gate.Setup(g => g.IsEntitledAsync(It.IsAny<int>())).ReturnsAsync(true);
        services.AddSingleton(gate.Object);
        services.AddSingleton(new PlatformMailIdentity());
        services.AddSingleton(Mock.Of<ISmtpConnectionTester>());
        services.AddSingleton<ISenderPasswordProtector>(new FakePasswordProtector());
        services.AddSingleton<IOutreachAdminAlert>(new FakeAdminAlert());
        services.AddSingleton<IOutreachMailSender>(mailSender);

        services.AddScoped<OutreachTransaction>();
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
        services.AddScoped<ColdOutreachAssistantService>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<DispatchStepResult> ProcessAsync(ServiceProvider provider, Setup setup, string instance)
    {
        using var scope = provider.CreateScope();
        var rules = await scope.ServiceProvider.GetRequiredService<DeliveryFailureRuleRepository>().GetActiveAsync();
        return await scope.ServiceProvider.GetRequiredService<OutreachDispatchService>()
            .ProcessAccountAsync(new DispatchAccount(BusinessId, setup.SenderId), rules, instance, CancellationToken.None);
    }

    private Task<object?> StatusAsync(int messageId) =>
        _fixture.ScalarAsync($"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {messageId}");

    private async Task<int> SenderUsedTodayAsync(Setup setup) =>
        Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT ISNULL(SUM([UsedCount]), 0) FROM [outreach].[SenderDailyQuota] WHERE [SenderAccountId] = {setup.SenderId}"));

    private Task ResetSpacingAsync(Setup setup) =>
        _fixture.ScalarAsync($"UPDATE [outreach].[SenderAccount] SET [NextSendAtUtc] = NULL WHERE [Id] = {setup.SenderId}; SELECT 1;");

    private static OutreachSendResult Result(SmtpAttemptResult attempt) =>
        new(attempt, SmtpOutcomeClassifier.Classify(attempt));

    private static OutreachSendResult Accepted(BuiltOutreachMessage message) =>
        Result(new SmtpAttemptResult(SendStep.Accepted, true, 250, "250 2.0.0 Ok: queued"));

    private sealed class FakeMailSender : IOutreachMailSender
    {
        private readonly Func<BuiltOutreachMessage, OutreachSendResult> _behaviour;
        private readonly TimeSpan _delay;
        private int _sendCount;

        public FakeMailSender(Func<BuiltOutreachMessage, OutreachSendResult> behaviour, TimeSpan? delay = null)
        {
            _behaviour = behaviour;
            _delay = delay ?? TimeSpan.Zero;
        }

        public int SendCount => _sendCount;

        public List<BuiltOutreachMessage> Sent { get; } = new();

        public async Task<OutreachSendResult> SendAsync(SenderAccount sender, BuiltOutreachMessage message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCount);
            lock (Sent)
                Sent.Add(message);
            if (_delay > TimeSpan.Zero)
                await Task.Delay(_delay, cancellationToken);
            return _behaviour(message);
        }
    }

    private sealed class FakePasswordProtector : ISenderPasswordProtector
    {
        public string Protect(string plainTextPassword) => "cipher";

        public bool TryUnprotect(string? cipherText, out string plainTextPassword)
        {
            plainTextPassword = "not-a-real-password";
            return true;
        }
    }

    private sealed class FakeAdminAlert : IOutreachAdminAlert
    {
        public Task RaiseAsync(string alertKey, string message, int? businessId = null) => Task.CompletedTask;

        public Task SendDigestAsync(IReadOnlyCollection<string> recipients, string subject, string plainTextBody) => Task.CompletedTask;
    }
}
