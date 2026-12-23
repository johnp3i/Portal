using Microsoft.AspNetCore.DataProtection;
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
/// Task 27.2 against real SQL Server, with a fake IMAP client: the inbox reader (R34.8 to R34.18, R34.25 to R34.27).
/// A certain match of a delivery status report or an automatic reply records an automatic outcome with review status
/// Pending; a plain reply only marks the email and cancels the follow-up; an uncertain match and an unrelated message
/// change nothing; a dry-run email never has an effect; nothing is applied twice; the mailbox is not even contacted
/// while a gate is closed. Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class InboxReaderIntegrationTests
{
    private const string OperatorId = "operator-inbox";
    private const byte Draft = 1, Approved = 2, Queued = 3, Accepted = 5, Cancelled = 8;

    private readonly OutreachSqlFixture _fixture;

    public InboxReaderIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------ the first read

    [SkippableFact]
    public async Task TheFirstRead_OnlyStartsFromTheEndOfTheFolder_AndTheNextReadContinuesFromThere()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        await world.ClearCursorAsync();
        world.Client.Next = request => request.AfterUid == null
            ? new InboxReadResult(true, SmtpTestFailureKind.None, null, 77, 120, true, Array.Empty<InboxFetchedMessage>())
            : Empty(77, 120);

        var first = await world.PollAsync();
        var second = await world.PollAsync();

        Assert.Equal(0, first.MessagesProcessed);
        Assert.Equal(0, second.MessagesProcessed);
        Assert.Null(world.Client.Requests[0].AfterUid);
        Assert.Equal(120L, world.Client.Requests[1].AfterUid);
        Assert.Equal(77L, world.Client.Requests[1].ExpectedUidValidity);
        var mailbox = await world.MailboxAsync();
        Assert.Equal(120L, mailbox.LastProcessedUid);
        Assert.NotNull(mailbox.LastReadAtUtc);
    }

    // ------------------------------------------------------------------ delivery status reports

    [SkippableFact]
    public async Task AHardBounce_WithACertainMatch_IsRecordedAutomatically_AsPending_AndSuppressesTheAddress()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("gone@bounce-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Accepted);
        var followUp = await world.InsertMessageAsync(prospect, 2, Approved);

        world.Deliver(Bounce("5.1.1", initial.Header));
        var summary = await world.PollAsync();

        Assert.Equal(1, summary.AutoOutcomes);
        var outcome = await world.OutcomeAsync(prospect);
        Assert.Equal((byte)OutcomeType.HardBounce, outcome.Type);
        Assert.True(outcome.IsAuto);
        Assert.Equal((byte)OutcomeReviewStatus.Pending, outcome.ReviewStatus);
        Assert.Null(outcome.RecordedBy);
        Assert.Equal(initial.Id, outcome.MessageId);
        Assert.True(await world.IsSuppressedAsync("gone@bounce-test.example"));
        Assert.Equal(Cancelled, await world.StatusAsync(followUp.Id));

        var inbound = await world.InboundAsync(1);
        Assert.Equal((byte)InboundClassification.FailedDsn, inbound.Classification);
        Assert.Equal((byte)InboundMatchKind.MessageId, inbound.MatchKind);
        Assert.Equal("5.1.1", inbound.Evidence);
        Assert.Equal(outcome.Id, inbound.OutcomeId);
        Assert.Equal(outcome.InboundId, inbound.Id);
    }

    [SkippableFact]
    public async Task TheSameMessage_IsNeverAppliedTwice()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("twice@bounce-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Accepted);

        world.Deliver(Bounce("5.1.1", initial.Header), uid: 1);
        await world.PollAsync();
        // The folder is read again from the start, for example after the cursor was lost: the same UID comes back.
        await world.ResetCursorAsync();
        var second = await world.PollAsync();

        Assert.Equal(0, second.AutoOutcomes);
        Assert.Equal(1, await world.OutcomeCountAsync(prospect));
        Assert.Equal(1, await world.InboundCountAsync());
    }

    [SkippableFact]
    public async Task AClass5Failure_ThatIsNotABadRecipient_RecordsNoOutcome_AndDoesNotSuppress()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("full@bounce-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Accepted);

        world.Deliver(Bounce("5.2.2", initial.Header));
        var summary = await world.PollAsync();

        Assert.Equal(0, summary.AutoOutcomes);
        Assert.Equal(0, await world.OutcomeCountAsync(prospect));
        Assert.False(await world.IsSuppressedAsync("full@bounce-test.example"));
        var inbound = await world.InboundAsync(1);
        Assert.Equal((byte)InboundClassification.FailedDsn, inbound.Classification);
        Assert.Contains("no recipient rule", inbound.Evidence);
        world.Alert.Verify(a => a.RaiseAsync(It.Is<string>(key => key.StartsWith("inbox-dsn-rule:")), It.IsAny<string>(), world.Business), Times.Once);
    }

    [SkippableFact]
    public async Task ADelayedReport_RecordsATemporaryFailure_AndNeverSuppresses()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("slow@bounce-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Accepted);

        world.Deliver(Report("delayed", "4.4.1", initial.Header));
        var summary = await world.PollAsync();

        Assert.Equal(1, summary.AutoOutcomes);
        var outcome = await world.OutcomeAsync(prospect);
        Assert.Equal((byte)OutcomeType.TemporaryDeliveryFailure, outcome.Type);
        Assert.Equal((byte)OutcomeReviewStatus.Pending, outcome.ReviewStatus);
        Assert.False(await world.IsSuppressedAsync("slow@bounce-test.example"));
    }

    [SkippableFact]
    public async Task AReportForAnEmailInUnknownStatus_FlagsDeliveryEvidence_AndResolvesNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("unknown@bounce-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Unknown);

        world.Deliver(Bounce("5.1.1", initial.Header));
        var summary = await world.PollAsync();

        Assert.Equal(0, summary.AutoOutcomes);
        Assert.Equal(Unknown, await world.StatusAsync(initial.Id));
        Assert.True(await world.HasDeliveryEvidenceAsync(initial.Id));
        Assert.Equal(0, await world.OutcomeCountAsync(prospect));
    }

    // ------------------------------------------------------------------ replies

    [SkippableFact]
    public async Task AnAutoReply_RecordsOutOfOffice_AndKeepsTheFollowUp()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("away@reply-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Accepted);
        var followUp = await world.InsertMessageAsync(prospect, 2, Approved);

        world.Deliver(Facts(f => f with { FromAddress = "away@reply-test.example", InReplyTo = $"<{initial.Header}>", AutoSubmitted = "auto-replied" }));
        var summary = await world.PollAsync();

        Assert.Equal(1, summary.AutoOutcomes);
        var outcome = await world.OutcomeAsync(prospect);
        Assert.Equal((byte)OutcomeType.OutOfOffice, outcome.Type);
        Assert.Equal((byte)OutcomeReviewStatus.Pending, outcome.ReviewStatus);
        Assert.Equal(Approved, await world.StatusAsync(followUp.Id));
    }

    [SkippableFact]
    public async Task APlainReply_MarksTheEmail_CancelsTheFollowUp_AndChoosesNoOutcome()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("jane@reply-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Accepted);
        var followUp = await world.InsertMessageAsync(prospect, 2, Approved);

        world.Deliver(Facts(f => f with
        {
            FromAddress = "jane@reply-test.example",
            InReplyTo = $"<{initial.Header}>",
            References = new[] { initial.Header }
        }));
        var summary = await world.PollAsync();

        Assert.Equal(1, summary.Replies);
        Assert.True(await world.IsReplyReceivedAsync(initial.Id));
        Assert.Equal(Cancelled, await world.StatusAsync(followUp.Id));
        Assert.Equal(0, await world.OutcomeCountAsync(prospect));
        Assert.False(await world.IsSuppressedAsync("jane@reply-test.example"));
        var inbound = await world.InboundAsync(1);
        Assert.Equal((byte)InboundClassification.Reply, inbound.Classification);
        Assert.Equal("jane@reply-test.example", inbound.FromAddress);
    }

    [SkippableFact]
    public async Task AReplyThatSaysStopInItsText_IsStillOnlyAReply_BecauseTheTextIsNeverRead()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("stop@reply-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Accepted);

        // The reader has no text input at all, so a "please unsubscribe me" reply looks like any other reply.
        world.Deliver(Facts(f => f with { FromAddress = "stop@reply-test.example", InReplyTo = $"<{initial.Header}>" }));
        await world.PollAsync();

        Assert.False(await world.IsSuppressedAsync("stop@reply-test.example"));
        Assert.Equal(0, await world.OutcomeCountAsync(prospect));
    }

    [SkippableFact]
    public async Task AnUncertainMatch_IsOnlyRecorded_WithNoEffect()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("sam@acme-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Accepted);
        var followUp = await world.InsertMessageAsync(prospect, 2, Approved);

        // No In-Reply-To: only the address and the domain say who it is from.
        world.Deliver(Facts(f => f with { FromAddress = "colleague@acme-test.example" }));
        var summary = await world.PollAsync();

        Assert.Equal(0, summary.Replies);
        Assert.False(await world.IsReplyReceivedAsync(initial.Id));
        Assert.Equal(Approved, await world.StatusAsync(followUp.Id));
        Assert.Equal(0, await world.OutcomeCountAsync(prospect));
        var inbound = await world.InboundAsync(1);
        Assert.Equal((byte)InboundMatchKind.AddressOrDomain, inbound.MatchKind);
        Assert.Equal(initial.Id, inbound.MessageId);
    }

    [SkippableFact]
    public async Task AFreeMailDomain_IsNeverAMatchByDomain()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("owner@gmail.com");
        await world.InsertMessageAsync(prospect, 1, Accepted);

        world.Deliver(Facts(f => f with { FromAddress = "somebody.else@gmail.com" }));
        await world.PollAsync();

        var inbound = await world.InboundAsync(1);
        Assert.Equal((byte)InboundClassification.Unmatched, inbound.Classification);
        Assert.Equal((byte)InboundMatchKind.None, inbound.MatchKind);
    }

    [SkippableFact]
    public async Task AnUnrelatedMessage_IsRecordedByIdentifiersOnly_WithoutTheSenderAddress()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("someone@known-test.example");
        await world.InsertMessageAsync(prospect, 1, Accepted);

        world.Deliver(Facts(f => f with { FromAddress = "friend@private.example", MessageId = "<private.1@private.example>" }));
        await world.PollAsync();

        var inbound = await world.InboundAsync(1);
        Assert.Equal((byte)InboundClassification.Unmatched, inbound.Classification);
        Assert.Null(inbound.FromAddress);
        Assert.Null(inbound.MessageId);
    }

    [SkippableFact]
    public async Task ACopyOfOurOwnEmail_IsNeverAReply()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("copy@reply-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Accepted);

        world.Deliver(Facts(f => f with { FromAddress = world.SenderAddress, InReplyTo = $"<{initial.Header}>" }));
        await world.PollAsync();

        Assert.False(await world.IsReplyReceivedAsync(initial.Id));
        Assert.Equal((byte)InboundClassification.Unmatched, (await world.InboundAsync(1)).Classification);
    }

    [SkippableFact]
    public async Task ADryRunEmail_NeverHasAnEffect_ButIsRecorded()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("dry@reply-test.example");
        var dry = await world.InsertMessageAsync(prospect, 1, Accepted, isDryRun: true);

        world.Deliver(Bounce("5.1.1", dry.Header));
        var summary = await world.PollAsync();

        Assert.Equal(0, summary.AutoOutcomes);
        Assert.Equal(0, await world.OutcomeCountAsync(prospect));
        Assert.False(await world.IsSuppressedAsync("dry@reply-test.example"));
        Assert.Equal(1, await world.InboundCountAsync());
    }

    // ------------------------------------------------------------------ gates and failures

    [SkippableFact]
    public async Task AMailbox_IsNotContacted_WhileAGateIsClosed()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        // The assistant is off.
        using (var world = await WorldAsync(isAssistantEnabled: false))
        {
            await world.PollAsync();
            Assert.Empty(world.Requests);
        }

        // The mailbox is pending approval again.
        using (var world = await WorldAsync())
        {
            await _fixture.ScalarAsync($"UPDATE [outreach].[ReplyMailbox] SET [ReplyMailboxStatusTypeId] = 1, [ApprovedByUserId] = NULL, [ApprovedAtUtc] = NULL WHERE [Id] = {world.MailboxId}; SELECT 1;");
            await world.PollAsync();
            Assert.Empty(world.Requests);
        }

        // The sender is paused.
        using (var world = await WorldAsync())
        {
            await _fixture.ScalarAsync($"UPDATE [outreach].[SenderAccount] SET [SenderAccountStatusTypeId] = {(byte)SenderAccountStatus.Paused} WHERE [Id] = {world.Sender}; SELECT 1;");
            await world.PollAsync();
            Assert.Empty(world.Requests);
        }
    }

    [SkippableFact]
    public async Task RepeatedReadFailures_AlertAtTheThreshold_AndNeverStopSending()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        world.Client.Next = _ => InboxReadResult.Failed(SmtpTestFailureKind.Authentication, "The mail server refused the username or password.");

        await world.PollAsync();
        world.Alert.Verify(a => a.RaiseAsync(It.Is<string>(key => key.StartsWith("inbox-failing:")), It.IsAny<string>(), world.Business), Times.Never);
        await world.PollAsync();

        world.Alert.Verify(a => a.RaiseAsync(It.Is<string>(key => key.StartsWith("inbox-failing:")), It.IsAny<string>(), world.Business), Times.Once);
        var mailbox = await world.MailboxAsync();
        Assert.Equal(2, mailbox.ConsecutiveFailureCount);
        Assert.Equal(ReplyMailboxStatus.Approved, mailbox.Status);
        Assert.Equal(SenderActive, Convert.ToByte(await _fixture.ScalarAsync($"SELECT [SenderAccountStatusTypeId] FROM [outreach].[SenderAccount] WHERE [Id] = {world.Sender}")));

        // A good read clears the count.
        world.Client.Next = _ => Empty(1, 1);
        await world.PollAsync();
        Assert.Equal(0, (await world.MailboxAsync()).ConsecutiveFailureCount);
    }

    [SkippableFact]
    public async Task APasswordThatCannotBeDecrypted_StopsReading_AndSetsTheMailboxFailing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        await _fixture.ScalarAsync($"UPDATE [outreach].[SenderAccount] SET [PasswordCipher] = N'not-a-valid-ciphertext' WHERE [Id] = {world.Sender}; SELECT 1;");

        await world.PollAsync();

        Assert.Empty(world.Requests);
        Assert.Equal(ReplyMailboxStatus.Failing, (await world.MailboxAsync()).Status);
    }

    [SkippableFact]
    public async Task TheCursor_AdvancesToTheLastMessage_AndMessagesAreAppliedInUidOrder()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var prospect = await world.InsertProspectAsync("order@reply-test.example");
        var initial = await world.InsertMessageAsync(prospect, 1, Accepted);

        world.Client.Next = request => new InboxReadResult(true, SmtpTestFailureKind.None, null, 1, 9, false, new[]
        {
            new InboxFetchedMessage(9, Facts(f => f with { FromAddress = "x@private.example", MessageId = "<b@private.example>" })),
            new InboxFetchedMessage(7, Facts(f => f with { FromAddress = "order@reply-test.example", InReplyTo = $"<{initial.Header}>" }))
        });
        await world.PollAsync();

        Assert.Equal(9L, (await world.MailboxAsync()).LastProcessedUid);
        Assert.Equal(2, await world.InboundCountAsync());
        Assert.Equal(7, Convert.ToInt64(await _fixture.ScalarAsync(
            $"SELECT MIN([Uid]) FROM [outreach].[InboundMessage] WHERE [ReplyMailboxId] = {world.MailboxId}")));
    }

    // ------------------------------------------------------------------ facts helpers

    private const byte Unknown = (byte)OutreachMessageStatus.Unknown;
    private const byte SenderActive = (byte)SenderAccountStatus.Active;

    private static InboxReadResult Empty(long validity, long highest) =>
        new(true, SmtpTestFailureKind.None, null, validity, highest, false, Array.Empty<InboxFetchedMessage>());

    private static InboundMessageFacts Facts(Func<InboundMessageFacts, InboundMessageFacts> change) =>
        change(new InboundMessageFacts { ReceivedAtUtc = DateTime.UtcNow });

    private static InboundMessageFacts Bounce(string status, string returnedId) => Report("failed", status, returnedId);

    private static InboundMessageFacts Report(string action, string status, string returnedId) => Facts(f => f with
    {
        FromAddress = "mailer-daemon@mail.example",
        DeliveryStatus = new InboundDeliveryStatus(action, status, "550 diagnostic text that must never be stored"),
        ReturnedMessageIds = new[] { returnedId }
    });

    // ------------------------------------------------------------------ the world of one test

    private async Task<World> WorldAsync(bool isAssistantEnabled = true)
    {
        var provider = new EphemeralDataProtectionProvider();
        var senderProtector = new SenderPasswordProtector(provider);
        var alert = new Mock<IOutreachAdminAlert>();
        var client = new FakeInboxClient();

        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Inbox reader test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[BusinessEnhancedModule]
                ([BusinessId], [ModuleKey], [IsEnabled], [IsPlatformSmtpAllowed], [GrantedByUserId], [GrantedAtUtc], [TermsAcceptedAtUtc], [TermsAcceptedByUserId])
            VALUES ({business}, N'{PortalModules.ColdOutreach}', 1, 0, N'{OperatorId}', GETUTCDATE(), GETUTCDATE(), N'{OperatorId}');
            SELECT 1;");
        if (isAssistantEnabled)
            await _fixture.ScalarAsync($@"
                INSERT INTO [notification].[BusinessAssistantSetting] ([BusinessId], [AssistantTypeId], [IsEnabled])
                SELECT {business}, [Id], 1 FROM [notification].[AssistantType] WHERE [Key] = N'cold_outreach';
                SELECT 1;");

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var senderAddress = $"sender{suffix}@own.example";
        int sender, mailbox;
        await using (var context = _fixture.CreateContext())
        {
            var senders = new SenderAccountRepository(context);
            sender = await senders.InsertAsync(new SenderAccount
            {
                BusinessId = business,
                Host = "mail.own.example",
                Port = 465,
                SecurityMode = SmtpSecurityMode.SslOnConnect,
                Username = senderAddress,
                PasswordCipher = senderProtector.Protect("sender-secret"),
                FromAddress = senderAddress,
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

            mailbox = await new ReplyMailboxRepository(context).InsertAsync(new ReplyMailbox
            {
                BusinessId = business,
                SenderAccountId = sender,
                Mode = ReplyMailboxMode.SameAsSender,
                ImapHost = "imap.own.example",
                ImapPort = 993,
                SecurityMode = SmtpSecurityMode.SslOnConnect,
                FolderName = "INBOX"
            });
        }

        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[ReplyMailbox]
            SET [ReplyMailboxStatusTypeId] = 2, [ApprovedByUserId] = N'{OperatorId}', [ApprovedAtUtc] = GETUTCDATE(),
                [LastUidValidity] = 1, [LastProcessedUid] = 0
            WHERE [Id] = {mailbox}; SELECT 1;");

        var campaign = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Inbox reader campaign', 2, 2, {sender}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        client.Username = senderAddress;
        var services = BuildServices(client, alert.Object, senderProtector);
        return new World(_fixture, services, client, alert, business, campaign, sender, mailbox, senderAddress);
    }

    private ServiceProvider BuildServices(FakeInboxClient client, IOutreachAdminAlert alert, SenderPasswordProtector senderProtector)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new OutreachOptions { InboxFailureThreshold = 2, InboxMaxMessagesPerPoll = 50 });
        services.AddScoped<PortalDbContext>(_ => _fixture.CreateContext());

        services.AddScoped(sp => new BusinessEnhancedModuleRepository(sp.GetRequiredService<PortalDbContext>()));
        services.AddScoped(sp => new CompliancePolicyRepository(sp.GetRequiredService<PortalDbContext>()));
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
        services.AddScoped(sp => new InboundMessageRepository(sp.GetRequiredService<PortalDbContext>()));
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
        services.AddSingleton(Mock.Of<IImapConnectionTester>());
        services.AddSingleton<ISenderPasswordProtector>(senderProtector);
        services.AddSingleton<IReplyMailboxPasswordProtector>(new ReplyMailboxPasswordProtector(new EphemeralDataProtectionProvider()));
        services.AddSingleton(alert);
        services.AddSingleton<IInboxClient>(client);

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
        services.AddScoped<ReplyMailboxService>();
        services.AddScoped<InboxReaderService>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>An IMAP client that answers for the mailbox of one test and leaves every other mailbox untouched.</summary>
    private sealed class FakeInboxClient : IInboxClient
    {
        public string Username { get; set; } = string.Empty;
        public List<InboxReadRequest> Requests { get; } = new();
        public Func<InboxReadRequest, InboxReadResult>? Next { get; set; }

        public Task<InboxReadResult> ReadAsync(InboxReadRequest request, CancellationToken cancellationToken)
        {
            if (request.Username != Username)
                return Task.FromResult(Empty(1, 0)); // a mailbox of another test

            Requests.Add(request);
            return Task.FromResult(Next?.Invoke(request) ?? Empty(request.ExpectedUidValidity ?? 1, request.AfterUid ?? 0));
        }
    }

    private sealed record SeededMessage(int Id, string Header);
    private sealed record OutcomeRow(int Id, byte Type, bool IsAuto, byte ReviewStatus, string? RecordedBy, int? MessageId, int? InboundId);
    private sealed record InboundRow(int Id, byte Classification, byte MatchKind, string? Evidence, string? FromAddress, int? MessageId, int? OutcomeId);

    private sealed class World : IDisposable
    {
        private readonly OutreachSqlFixture _fixture;
        private readonly ServiceProvider _services;
        private long _nextUid = 1;

        public World(OutreachSqlFixture fixture, ServiceProvider services, FakeInboxClient client, Mock<IOutreachAdminAlert> alert,
            int business, int campaign, int sender, int mailbox, string senderAddress)
        {
            _fixture = fixture;
            _services = services;
            Client = client;
            Alert = alert;
            Business = business;
            Campaign = campaign;
            Sender = sender;
            MailboxId = mailbox;
            SenderAddress = senderAddress;
        }

        public FakeInboxClient Client { get; }
        public Mock<IOutreachAdminAlert> Alert { get; }
        public int Business { get; }
        public int Campaign { get; }
        public int Sender { get; }
        public int MailboxId { get; }
        public string SenderAddress { get; }
        public List<InboxReadRequest> Requests => Client.Requests;

        /// <summary>The next poll finds exactly this message in the folder.</summary>
        public void Deliver(InboundMessageFacts facts, long? uid = null)
        {
            var messageUid = uid ?? _nextUid++;
            Client.Next = request => new InboxReadResult(true, SmtpTestFailureKind.None, null, request.ExpectedUidValidity ?? 1, messageUid, false,
                new[] { new InboxFetchedMessage(messageUid, facts) });
        }

        public async Task<InboxPollSummary> PollAsync()
        {
            using var scope = _services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<InboxReaderService>().PollAllAsync(DateTime.UtcNow, CancellationToken.None);
        }

        public async Task<ReplyMailbox> MailboxAsync()
        {
            await using var context = _fixture.CreateContext();
            return (await new ReplyMailboxRepository(context).GetByIdAsync(Business, MailboxId))!;
        }

        public Task ClearCursorAsync() => _fixture.ScalarAsync(
            $"UPDATE [outreach].[ReplyMailbox] SET [LastUidValidity] = NULL, [LastProcessedUid] = NULL WHERE [Id] = {MailboxId}; SELECT 1;");

        public Task ResetCursorAsync() => _fixture.ScalarAsync(
            $"UPDATE [outreach].[ReplyMailbox] SET [LastProcessedUid] = 0 WHERE [Id] = {MailboxId}; SELECT 1;");

        public async Task<int> InsertProspectAsync(string email) =>
            Convert.ToInt32(await _fixture.ScalarAsync($@"
                INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
                VALUES ({Business}, {Campaign}, N'Prospect {email}', N'{email}', N'{email}', N'https://source.example/about', 3);
                SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        /// <summary>A message moved to <paramref name="status"/> through the normal transitions, with a Message-ID without brackets.</summary>
        public async Task<SeededMessage> InsertMessageAsync(int prospect, byte sequence, byte status, bool isDryRun = false)
        {
            var email = Convert.ToString(await _fixture.ScalarAsync($"SELECT [NormalizedEmail] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!;
            var header = $"{Guid.NewGuid():N}@own.example";

            await using var context = _fixture.CreateContext();
            var messages = new OutreachMessageRepository(context);
            var message = new OutreachMessage
            {
                BusinessId = Business,
                ProspectCampaignId = Campaign,
                ProspectId = prospect,
                MessageSequence = sequence,
                SenderAccountId = Sender,
                RecipientAddress = email,
                IsDryRun = isDryRun,
                Subject = "Speaker coordination",
                Body = "Hello,\n\nWould a short look help?",
                OptOutToken = OptOutTokenGenerator.NewToken()
            };
            var id = await messages.InsertAsync(message);
            if (status == Draft)
                return new SeededMessage(id, header);

            Assert.True(await messages.ApproveAsync(id, Business, OutreachTextRules.ComputeContentHash(message.Subject, message.Body),
                OperatorId, ApprovalKind.Manual, null, null));
            if (status == Approved)
                return new SeededMessage(id, header);

            Assert.True(await messages.PromoteToQueuedAsync(id, Business, DateTime.UtcNow.AddSeconds(-1)));
            if (status == Queued)
                return new SeededMessage(id, header);

            Assert.True(await messages.ClaimAsync(id, Business, DateTime.UtcNow, null, isDryRun));
            if (status == Unknown)
            {
                Assert.True(await messages.SetMessageIdHeaderAsync(id, Business, header));
                Assert.True(await messages.MarkUnknownAsync(id, Business, "connection lost after data"));
            }
            else
            {
                Assert.True(await messages.MarkAcceptedAsync(id, Business, DateTime.UtcNow, header, "250 OK"));
            }

            return new SeededMessage(id, header);
        }

        public async Task<byte> StatusAsync(int message) =>
            Convert.ToByte(await _fixture.ScalarAsync($"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {message}"));

        public async Task<bool> IsReplyReceivedAsync(int message) =>
            Convert.ToBoolean(await _fixture.ScalarAsync($"SELECT [IsReplyReceived] FROM [outreach].[OutreachMessage] WHERE [Id] = {message}"));

        public async Task<bool> HasDeliveryEvidenceAsync(int message) =>
            Convert.ToBoolean(await _fixture.ScalarAsync($"SELECT [HasDeliveryEvidence] FROM [outreach].[OutreachMessage] WHERE [Id] = {message}"));

        public async Task<bool> IsSuppressedAsync(string address) =>
            Convert.ToInt32(await _fixture.ScalarAsync(
                $"SELECT COUNT(*) FROM [outreach].[Suppression] WHERE [BusinessId] = {Business} AND [KeyValue] = N'{address}'")) > 0;

        public async Task<int> OutcomeCountAsync(int prospect) =>
            Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[OutcomeRecord] WHERE [ProspectId] = {prospect}"));

        public async Task<int> InboundCountAsync() =>
            Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[InboundMessage] WHERE [ReplyMailboxId] = {MailboxId}"));

        public async Task<OutcomeRow> OutcomeAsync(int prospect)
        {
            var id = Convert.ToInt32(await _fixture.ScalarAsync($"SELECT MAX([Id]) FROM [outreach].[OutcomeRecord] WHERE [ProspectId] = {prospect}"));
            return new OutcomeRow(
                id,
                Convert.ToByte(await _fixture.ScalarAsync($"SELECT [OutcomeTypeId] FROM [outreach].[OutcomeRecord] WHERE [Id] = {id}")),
                Convert.ToBoolean(await _fixture.ScalarAsync($"SELECT [IsAutoRecorded] FROM [outreach].[OutcomeRecord] WHERE [Id] = {id}")),
                Convert.ToByte(await _fixture.ScalarAsync($"SELECT [OutcomeReviewStatusTypeId] FROM [outreach].[OutcomeRecord] WHERE [Id] = {id}")),
                await _fixture.ScalarAsync($"SELECT [RecordedByUserId] FROM [outreach].[OutcomeRecord] WHERE [Id] = {id}") as string,
                NullableInt(await _fixture.ScalarAsync($"SELECT [OutreachMessageId] FROM [outreach].[OutcomeRecord] WHERE [Id] = {id}")),
                NullableInt(await _fixture.ScalarAsync($"SELECT [InboundMessageId] FROM [outreach].[OutcomeRecord] WHERE [Id] = {id}")));
        }

        /// <summary>The n-th inbound message of the mailbox, oldest first.</summary>
        public async Task<InboundRow> InboundAsync(int n)
        {
            var id = Convert.ToInt32(await _fixture.ScalarAsync($@"
                SELECT [Id] FROM [outreach].[InboundMessage] WHERE [ReplyMailboxId] = {MailboxId}
                ORDER BY [Id] OFFSET {n - 1} ROWS FETCH NEXT 1 ROWS ONLY"));
            return new InboundRow(
                id,
                Convert.ToByte(await _fixture.ScalarAsync($"SELECT [InboundClassificationTypeId] FROM [outreach].[InboundMessage] WHERE [Id] = {id}")),
                Convert.ToByte(await _fixture.ScalarAsync($"SELECT [InboundMatchKindTypeId] FROM [outreach].[InboundMessage] WHERE [Id] = {id}")),
                await _fixture.ScalarAsync($"SELECT [Evidence] FROM [outreach].[InboundMessage] WHERE [Id] = {id}") as string,
                await _fixture.ScalarAsync($"SELECT [FromAddress] FROM [outreach].[InboundMessage] WHERE [Id] = {id}") as string,
                NullableInt(await _fixture.ScalarAsync($"SELECT [OutreachMessageId] FROM [outreach].[InboundMessage] WHERE [Id] = {id}")),
                NullableInt(await _fixture.ScalarAsync($"SELECT [OutcomeRecordId] FROM [outreach].[InboundMessage] WHERE [Id] = {id}")));
        }

        private static int? NullableInt(object? value) => value == null || value is DBNull ? null : Convert.ToInt32(value);

        public void Dispose() => _services.Dispose();
    }
}
