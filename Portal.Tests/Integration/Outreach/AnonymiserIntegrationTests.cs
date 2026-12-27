using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 25.1 against real SQL Server: anonymising a prospect wipes what identifies the person and the
/// email content, keeps the suppression entry, cancels unsent emails, and leaves every report figure
/// unchanged (R26.3, R26.8, R26.9, R27). An email being sent blocks it, and a failure part-way rolls
/// everything back. Every test seeds its own business.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class AnonymiserIntegrationTests
{
    private const string Address = "person@erase-me.example";
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private readonly OutreachSqlFixture _fixture;

    public AnonymiserIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Anonymise_WipesIdentityAndContent_KeepsSuppression_AndEveryReportFigure()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var (prospect, firstEmail, followUp) = await SeedContactedProspectAsync(setup);

        CampaignResultsSnapshot before;
        await using (var context = _fixture.CreateContext())
            before = await SnapshotAsync(context, setup);
        Assert.Equal(1, before.Contacted);
        Assert.Equal(1, before.Replies);
        Assert.Equal(1, before.Paid);
        Assert.Equal(1, before.OptOuts);

        await using (var context = _fixture.CreateContext())
        {
            var outcome = await Anonymiser(context).AnonymiseAsync(setup.BusinessId, prospect, AnonymisationReason.ErasureRequest, "operator-1");
            Assert.Equal(AnonymisationOutcome.Done, outcome);
        }

        // The person is no longer identifiable.
        Assert.Equal("Erased prospect", (string)(await _fixture.ScalarAsync($"SELECT [Name] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!);
        foreach (var column in new[] { "Email", "NormalizedEmail", "Phone", "Website", "PublicContactRole", "PublicEvidence", "WhyFit",
                     "ResearchSourceUrl", "RecommendedFirstContact", "Location", "NextAction", "NextActionContactName", "NextActionPhone", "ImportRowId" })
            Assert.Null(await _fixture.ScalarAsync($"SELECT [{column}] FROM [sales].[Prospect] WHERE [Id] = {prospect}"));

        // The email content is gone and the opt-out link no longer points at the person.
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync($@"
            SELECT COUNT(*) FROM [outreach].[OutreachMessage]
            WHERE [ProspectId] = {prospect}
              AND ([RecipientAddress] <> N'' OR [Subject] <> N'' OR [Body] <> N'' OR [MessageIdHeader] IS NOT NULL OR [SmtpResponseText] IS NOT NULL
                   OR [OptOutToken] NOT LIKE 'erased-%')")));
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync($@"
            SELECT COUNT(*) FROM [outreach].[SendAttempt] INNER JOIN [outreach].[OutreachMessage] ON [outreach].[OutreachMessage].[Id] = [outreach].[SendAttempt].[OutreachMessageId]
            WHERE [outreach].[OutreachMessage].[ProspectId] = {prospect} AND [outreach].[SendAttempt].[ResponseText] IS NOT NULL")));
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[OutcomeRecord] WHERE [ProspectId] = {prospect} AND [Note] IS NOT NULL")));
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [sales].[ProspectActivity] WHERE [ProspectId] = {prospect} AND ([Notes] IS NOT NULL OR [Outcome] IS NOT NULL)")));
        Assert.Null(await _fixture.ScalarAsync($"SELECT [Note] FROM [outreach].[ProspectAttribution] WHERE [ProspectId] = {prospect}"));
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [sales].[ActivitySelfEvaluation] WHERE [BusinessId] = {setup.BusinessId} AND ([Observations] IS NOT NULL OR [PreCallObjective] IS NOT NULL)")));

        // The unsent follow-up is cancelled.
        Assert.Equal((byte)OutreachMessageStatus.Cancelled, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {followUp}")));
        Assert.Equal((byte)OutreachMessageStatus.Accepted, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {firstEmail}")));

        // The suppression entry stays, so the address is never contacted again.
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[Suppression] WHERE [BusinessId] = {setup.BusinessId} AND [KeyValue] = N'{Address}'")));

        // The record says why and by whom.
        await using (var context = _fixture.CreateContext())
        {
            var record = await new ProspectAnonymisationRepository(context).GetAsync(setup.BusinessId, prospect);
            Assert.True(record!.IsIdentityRemoved);
            Assert.Equal(AnonymisationReason.ErasureRequest, record.Reason);
            Assert.Equal("operator-1", record.ActedByUserId);
        }

        // Every report figure is unchanged, including the opt-out that only the suppression list knew.
        await using (var context = _fixture.CreateContext())
            Assert.Equal(before, await SnapshotAsync(context, setup));

        // A second run changes nothing.
        await using (var context = _fixture.CreateContext())
            Assert.Equal(AnonymisationOutcome.AlreadyAnonymised,
                await Anonymiser(context).AnonymiseAsync(setup.BusinessId, prospect, AnonymisationReason.ErasureRequest, "operator-1"));
    }

    [SkippableFact]
    public async Task Anonymise_AlsoWipesWhatTheReplyMailboxReaderKept_ButKeepsTheUidKey()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var (prospect, firstEmail, _) = await SeedContactedProspectAsync(setup);
        var mailbox = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[ReplyMailbox] ([BusinessId], [SenderAccountId], [ReplyMailboxModeTypeId], [ImapHost], [ImapPort], [SmtpSecurityModeTypeId])
            VALUES ({setup.BusinessId}, {setup.SenderId}, 1, N'imap.own.example', 993, 1);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var inbound = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[InboundMessage]
                ([BusinessId], [ReplyMailboxId], [FolderName], [UidValidity], [Uid], [InboundMessageIdHeader], [ReceivedAtUtc], [FromAddress],
                 [InboundClassificationTypeId], [InboundMatchKindTypeId], [OutreachMessageId], [Evidence])
            VALUES ({setup.BusinessId}, {mailbox}, N'INBOX', 1, 42, N'reply.1@acme.example', GETUTCDATE(), N'{Address}', 1, 1, {firstEmail}, NULL);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await using (var context = _fixture.CreateContext())
            Assert.Equal(AnonymisationOutcome.Done,
                await Anonymiser(context).AnonymiseAsync(setup.BusinessId, prospect, AnonymisationReason.ErasureRequest, "operator-1"));

        var fromAddress = await _fixture.ScalarAsync($"SELECT [FromAddress] FROM [outreach].[InboundMessage] WHERE [Id] = {inbound}");
        var messageId = await _fixture.ScalarAsync($"SELECT [InboundMessageIdHeader] FROM [outreach].[InboundMessage] WHERE [Id] = {inbound}");
        Assert.True(fromAddress == null || fromAddress is DBNull);
        Assert.True(messageId == null || messageId is DBNull);
        Assert.Equal(42L, Convert.ToInt64(await _fixture.ScalarAsync($"SELECT [Uid] FROM [outreach].[InboundMessage] WHERE [Id] = {inbound}")));
        Assert.Equal((byte)InboundClassification.Reply, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [InboundClassificationTypeId] FROM [outreach].[InboundMessage] WHERE [Id] = {inbound}")));
    }

    [SkippableFact]
    public async Task Anonymise_IsRefused_WhileAnEmailIsBeingSent_AndChangesNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var (prospect, firstEmail, _) = await SeedContactedProspectAsync(setup);
        await _fixture.ScalarAsync($"UPDATE [outreach].[OutreachMessage] SET [OutreachMessageStatusTypeId] = {(byte)OutreachMessageStatus.Sending} WHERE [Id] = {firstEmail}; SELECT 1;");

        await using (var context = _fixture.CreateContext())
            Assert.Equal(AnonymisationOutcome.MessageInFlight,
                await Anonymiser(context).AnonymiseAsync(setup.BusinessId, prospect, AnonymisationReason.RetentionContacted, null));

        Assert.Equal(Address, (string)(await _fixture.ScalarAsync($"SELECT [Email] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!);
        Assert.Null(await _fixture.ScalarAsync($"SELECT [Id] FROM [outreach].[ProspectAnonymisation] WHERE [ProspectId] = {prospect}"));
    }

    [SkippableFact]
    public async Task Anonymise_RollsBackEverything_WhenItFailsPartWay()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var (prospect, _, followUp) = await SeedContactedProspectAsync(setup);
        var trigger = "TR_Test_FailProspect_" + Guid.NewGuid().ToString("N")[..8];
        await _fixture.ScalarAsync($@"
            EXEC(N'CREATE TRIGGER [sales].[{trigger}] ON [sales].[Prospect] AFTER UPDATE AS
                   IF EXISTS (SELECT 1 FROM inserted WHERE [Id] = {prospect}) THROW 51000, N''forced failure'', 1;');
            SELECT 1;");
        try
        {
            await using var context = _fixture.CreateContext();
            await Assert.ThrowsAnyAsync<Exception>(() =>
                Anonymiser(context).AnonymiseAsync(setup.BusinessId, prospect, AnonymisationReason.ErasureRequest, "operator-1"));
        }
        finally
        {
            await _fixture.ScalarAsync($"DROP TRIGGER IF EXISTS [sales].[{trigger}]; SELECT 1;");
        }

        // Nothing changed: the prospect, the emails and the unsent follow-up are as they were.
        Assert.Equal(Address, (string)(await _fixture.ScalarAsync($"SELECT [Email] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!);
        Assert.Equal((byte)OutreachMessageStatus.Draft, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {followUp}")));
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[OutreachMessage] WHERE [ProspectId] = {prospect} AND [Subject] = N''")));
        Assert.Null(await _fixture.ScalarAsync($"SELECT [Id] FROM [outreach].[ProspectAnonymisation] WHERE [ProspectId] = {prospect}"));
    }

    [SkippableFact]
    public async Task ClearResearch_KeepsTheNameAndAddress_AndIsUpgradedByFullAnonymisation()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var (prospect, _, _) = await SeedContactedProspectAsync(setup);

        await using (var context = _fixture.CreateContext())
            Assert.Equal(AnonymisationOutcome.Done, await Anonymiser(context).ClearResearchAsync(setup.BusinessId, prospect));

        Assert.Equal("Riverbank Video Ltd", (string)(await _fixture.ScalarAsync($"SELECT [Name] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!);
        Assert.Equal(Address, (string)(await _fixture.ScalarAsync($"SELECT [Email] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!);
        Assert.Null(await _fixture.ScalarAsync($"SELECT [WhyFit] FROM [sales].[Prospect] WHERE [Id] = {prospect}"));
        Assert.Null(await _fixture.ScalarAsync($"SELECT [ResearchSourceUrl] FROM [sales].[Prospect] WHERE [Id] = {prospect}"));

        await using (var context = _fixture.CreateContext())
        {
            Assert.Equal(AnonymisationOutcome.Done,
                await Anonymiser(context).AnonymiseAsync(setup.BusinessId, prospect, AnonymisationReason.RetentionContacted, null));
            var record = await new ProspectAnonymisationRepository(context).GetAsync(setup.BusinessId, prospect);
            Assert.True(record!.IsIdentityRemoved);
            Assert.Equal(AnonymisationReason.RetentionContacted, record.Reason);
        }
    }

    [SkippableFact]
    public async Task Anonymise_NeverTouchesAnotherBusinessesProspect()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var other = await SeedAsync();
        var (prospect, _, _) = await SeedContactedProspectAsync(setup);

        await using var context = _fixture.CreateContext();
        Assert.Equal(AnonymisationOutcome.NotFound,
            await Anonymiser(context).AnonymiseAsync(other.BusinessId, prospect, AnonymisationReason.ErasureRequest, "operator-1"));
        Assert.Equal(Address, (string)(await _fixture.ScalarAsync($"SELECT [Email] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!);
    }

    // ------------------------------------------------------------------ setup

    private sealed record Setup(int BusinessId, int CampaignId, int SenderId, int ProfileId);

    private sealed record CampaignResultsSnapshot(int Contacted, int Accepted, int Replies, int Paid, int OptOuts, int Bounces, int Trials);

    private static OutreachAnonymiser Anonymiser(PortalDbContext context) =>
        new(new ProspectAnonymisationRepository(context), new OutreachMessageRepository(context), new OutreachTransaction(context));

    private static async Task<CampaignResultsSnapshot> SnapshotAsync(PortalDbContext context, Setup setup)
    {
        var service = new OutreachReportService(new OutreachReportRepository(context), new ProspectAttributionRepository(context),
            new CampaignNoteRepository(context), new EvaluationGroupRepository(context), new ProspectCampaignRepository(context),
            new ProspectRepository(context), new AuditEntryRepository(context), new OutreachTransaction(context), new OutreachOptions(),
            new OutreachMarketService(new OutreachMarketRepository(context)));
        var figures = (await service.GetCampaignResultsAsync(setup.BusinessId, setup.CampaignId, 1, Today)).Figures;
        return new CampaignResultsSnapshot(figures.Contacted, figures.AcceptedEmails, figures.Replies, figures.PaidSubscriptions.Known,
            figures.OptOuts, figures.Bounces, figures.TrialRegistrations.Known);
    }

    /// <summary>
    /// A prospect with everything personal filled in: an accepted first email and an unsent follow-up, a
    /// positive reply with a note, a paid subscription with a note, an activity with notes, and an
    /// address suppressed by the opt-out page (which writes no outcome).
    /// </summary>
    private async Task<(int Prospect, int FirstEmail, int FollowUp)> SeedContactedProspectAsync(Setup setup)
    {
        var prospect = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect]
                ([BusinessId], [ProspectCampaignId], [Name], [Location], [PublicContactRole], [Phone], [Email], [NormalizedEmail], [Website],
                 [PublicEvidence], [WhyFit], [ResearchSourceUrl], [RecommendedFirstContact], [NextAction], [NextActionContactName],
                 [NextActionPhone], [ImportRowId], [Status])
            VALUES ({setup.BusinessId}, {setup.CampaignId}, N'Riverbank Video Ltd', N'Brighton', N'Founder', N'+44 1234 567890', N'{Address}', N'{Address}',
                 N'https://riverbank.example', N'Evidence text', N'Fits well', N'https://source.example', N'Call the founder', N'Call back',
                 N'Jane Doe', N'+44 7000 000000', N'A01', 3);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[ProspectEligibility] ([BusinessId], [ProspectId], [CorporateLegalStatus], [EligibilityEvidenceUrl], [VerifiedPageUrl])
            VALUES ({setup.BusinessId}, {prospect}, N'limited company', N'https://registry.example/x', N'https://riverbank.example/contact');
            INSERT INTO [sales].[ProspectActivity] ([BusinessId], [ProspectId], [ActivityTypeId], [Outcome], [Notes], [NextAction], [NextActionContactName])
            VALUES ({setup.BusinessId}, {prospect}, 6, N'Spoke to Jane', N'Jane Doe said call back', N'Call Jane', N'Jane Doe');
            INSERT INTO [sales].[ActivitySelfEvaluation] ([BusinessId], [ProspectActivityId], [EvaluatorUserId], [Observations], [PreCallObjective])
            VALUES ({setup.BusinessId}, SCOPE_IDENTITY(), N'operator-1', N'Jane was warm and open', N'Book a demo with Jane');
            SELECT 1;");

        int firstEmail, followUp;
        await using (var context = _fixture.CreateContext())
        {
            var messages = new OutreachMessageRepository(context);
            OutreachMessage New(byte sequence, string subject) => new()
            {
                BusinessId = setup.BusinessId,
                ProspectCampaignId = setup.CampaignId,
                ProspectId = prospect,
                MessageSequence = sequence,
                SenderAccountId = setup.SenderId,
                OutreachProfileId = setup.ProfileId,
                RecipientAddress = Address,
                Subject = subject,
                Body = "Hello Jane,\n\nA private note for the founder of Riverbank Video.",
                OptOutToken = OptOutTokenGenerator.NewToken(),
                FollowUpReviewState = sequence == 2 ? FollowUpReviewState.NotDue : null
            };
            firstEmail = await messages.InsertAsync(New(1, "Quick idea for Riverbank Video"));
            followUp = await messages.InsertAsync(New(2, "Following up for Riverbank Video"));
        }

        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[OutreachMessage]
            SET [OutreachMessageStatusTypeId] = {(byte)OutreachMessageStatus.Accepted}, [AcceptedAtUtc] = '2026-10-02T09:30:00',
                [MessageIdHeader] = N'<abc123@pro.example>', [SmtpResponseText] = N'250 OK queued for person@erase-me.example'
            WHERE [Id] = {firstEmail};
            INSERT INTO [outreach].[SendAttempt] ([OutreachMessageId], [AttemptNumber], [AttemptedAtUtc], [SendStepTypeId], [SmtpReplyCode], [ResponseText], [SendDecisionTypeId])
            VALUES ({firstEmail}, 1, '2026-10-02T09:30:00', 6, 250, N'250 OK queued for person@erase-me.example', 1);
            INSERT INTO [outreach].[OutcomeRecord] ([BusinessId], [ProspectId], [ProspectCampaignId], [OutreachMessageId], [OutcomeTypeId], [Note], [RecordedByUserId])
            VALUES ({setup.BusinessId}, {prospect}, {setup.CampaignId}, {firstEmail}, {(byte)OutcomeType.PositiveReply}, N'Jane wants a demo', N'operator-1');
            INSERT INTO [outreach].[ProspectAttribution] ([BusinessId], [ProspectId], [TrialRegistrations], [ActivatedTrials], [PaidSubscriptions], [Note], [RecordedByUserId], [RecordedAtUtc])
            VALUES ({setup.BusinessId}, {prospect}, 1, 1, 1, N'Jane signed up on the 9th', N'operator-1', GETUTCDATE());
            INSERT INTO [outreach].[Suppression] ([BusinessId], [SuppressionKeyTypeId], [KeyValue], [SuppressionSourceTypeId], [Reason])
            VALUES ({setup.BusinessId}, 1, N'{Address}', {(byte)SuppressionSource.OptOutPage}, N'Not relevant');
            SELECT 1;");

        return (prospect, firstEmail, followUp);
    }

    private async Task<Setup> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Anonymiser test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var context = _fixture.CreateContext();
        var profileId = await new OutreachProfileRepository(context).InsertAsync(new OutreachProfile
        {
            BusinessId = business,
            ProfileName = "Anonymiser " + suffix,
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
        var senderId = await new SenderAccountRepository(context).InsertAsync(new SenderAccount
        {
            BusinessId = business,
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
        var campaignId = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [OutreachProfileId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Anonymiser {suffix}', 2, 2, {senderId}, {profileId}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        return new Setup(business, campaignId, senderId, profileId);
    }
}
