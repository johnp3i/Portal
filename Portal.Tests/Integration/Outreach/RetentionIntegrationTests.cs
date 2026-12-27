using Moq;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 25.1 against real SQL Server: the retention job. Preview mode lists and audits and changes
/// nothing; enforced mode anonymises exactly the prospects whose period has run out (never a reply, a
/// conversion, a hold, a call campaign or a dry-run-only prospect); one failure never stops the run;
/// only a Super Admin can switch it on. Every test seeds its own business.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class RetentionIntegrationTests
{
    private readonly OutreachSqlFixture _fixture;

    public RetentionIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Candidates_AreExactlyTheUnprotectedProspectsPastTheirPeriod()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await SetEnforcedSqlAsync(false);
        var setup = await SeedAsync();

        var oldUncontacted = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 200);
        var youngUncontacted = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 100);
        var oldContacted = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 500);
        await AddMessageAsync(setup, oldContacted, setup.EmailCampaign, daysAgo: 400);
        var recentlyContacted = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 500);
        await AddMessageAsync(setup, recentlyContacted, setup.EmailCampaign, daysAgo: 300);
        var dryRunOnly = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 179);
        await AddMessageAsync(setup, dryRunOnly, setup.EmailCampaign, daysAgo: 5, isDryRun: true);
        var replied = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 500);
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[OutcomeRecord] ([BusinessId], [ProspectId], [ProspectCampaignId], [OutcomeTypeId], [RecordedByUserId])
            VALUES ({setup.BusinessId}, {replied}, {setup.EmailCampaign}, {(byte)OutcomeType.NeutralReply}, N'operator-1'); SELECT 1;");
        // Phase D: a reply the reader found, with no outcome recorded yet, is engagement too.
        var readerReplied = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 500);
        await AddMessageAsync(setup, readerReplied, setup.EmailCampaign, daysAgo: 400);
        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[OutreachMessage] SET [IsReplyReceived] = 1, [ReplyReceivedAtUtc] = DATEADD(DAY, -399, GETUTCDATE())
            WHERE [ProspectId] = {readerReplied}; SELECT 1;");
        var held = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 500);
        var converted = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 500, convertedLeadId: 77);
        var callCampaign = await AddProspectAsync(setup, setup.CallCampaign, daysOld: 500);

        await using (var context = _fixture.CreateContext())
            Assert.True((await Service(context, new Mock<IOutreachAdminAlert>()).SetHoldAsync(setup.BusinessId, held, true, "operator-1")).Success);

        await using (var context = _fixture.CreateContext())
        {
            var overview = await Service(context, new Mock<IOutreachAdminAlert>()).GetOverviewAsync(setup.BusinessId, DateTime.UtcNow, 1);
            var due = overview.Rows.ToDictionary(row => row.Candidate.ProspectId);

            Assert.Equal(new[] { oldUncontacted, oldContacted }.OrderBy(id => id), due.Keys.OrderBy(id => id));
            Assert.Equal(AnonymisationReason.RetentionUncontacted, due[oldUncontacted].Reason);
            Assert.Equal(AnonymisationReason.RetentionContacted, due[oldContacted].Reason);
            Assert.False(overview.IsEnforced);
            _ = (youngUncontacted, recentlyContacted, dryRunOnly, replied, readerReplied, converted, callCampaign);
        }

        // A dry-run email is not contact: that prospect counts as uncontacted, so two days later (179 + 2 days
        // old, past the 180-day period) it is due. Had the dry run counted as contact it would not be due until
        // 365 days after that email.
        await using (var context = _fixture.CreateContext())
        {
            var overview = await Service(context, new Mock<IOutreachAdminAlert>()).GetOverviewAsync(setup.BusinessId, DateTime.UtcNow.AddDays(2), 1);
            Assert.Contains(overview.Rows, row => row.Candidate.ProspectId == dryRunOnly && row.Reason == AnonymisationReason.RetentionUncontacted);
        }
    }

    [SkippableFact]
    public async Task Preview_ChangesNothing_AndWritesOneAuditEntryPerBusiness()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await SetEnforcedSqlAsync(false);
        var setup = await SeedAsync();
        var due = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 200);

        RetentionRunResult result;
        await using (var context = _fixture.CreateContext())
            result = await Service(context, new Mock<IOutreachAdminAlert>()).RunAsync(DateTime.UtcNow);

        Assert.False(result.IsEnforced);
        Assert.Equal(0, result.Anonymised);
        Assert.Equal("Prospect due", (string)(await _fixture.ScalarAsync($"SELECT [Name] FROM [sales].[Prospect] WHERE [Id] = {due}"))!);
        Assert.Null(await _fixture.ScalarAsync($"SELECT [Id] FROM [outreach].[ProspectAnonymisation] WHERE [ProspectId] = {due}"));
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync($@"
            SELECT COUNT(*) FROM [outreach].[AuditEntry]
            WHERE [BusinessId] = {setup.BusinessId} AND [ActionType] = N'{OutreachRetentionService.AuditPreview}'")));
        Assert.Contains("Preview", (string)(await _fixture.ScalarAsync(
            $"SELECT [Value] FROM [dbo].[PlatformConfig] WHERE [Key] = N'{OutreachRetentionService.LastRunSummaryKey}'"))!);
    }

    [SkippableFact]
    public async Task Enforced_AnonymisesOnlyTheDueOnes_AuditsEach_AndALaterRunDoesNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await SetEnforcedSqlAsync(true);
        try
        {
            var setup = await SeedAsync();
            var due = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 200);
            var dueContacted = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 500);
            await AddMessageAsync(setup, dueContacted, setup.EmailCampaign, daysAgo: 400);
            var young = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 10);
            var callCampaign = await AddProspectAsync(setup, setup.CallCampaign, daysOld: 900);
            var disqualified = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 10, status: 6);

            RetentionRunResult result;
            await using (var context = _fixture.CreateContext())
                result = await Service(context, new Mock<IOutreachAdminAlert>()).RunAsync(DateTime.UtcNow);

            Assert.True(result.IsEnforced);
            Assert.True(result.Anonymised >= 2);
            Assert.True(result.ResearchCleared >= 1);
            Assert.Equal(0, result.Failed);

            foreach (var id in new[] { due, dueContacted })
            {
                Assert.Equal("Erased prospect", (string)(await _fixture.ScalarAsync($"SELECT [Name] FROM [sales].[Prospect] WHERE [Id] = {id}"))!);
                Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
                    $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [EntityId] = {id} AND [ActionType] = N'{OutreachRetentionService.AuditAnonymised}'")));
            }

            Assert.Equal("Prospect due", (string)(await _fixture.ScalarAsync($"SELECT [Name] FROM [sales].[Prospect] WHERE [Id] = {young}"))!);
            Assert.Equal("Prospect due", (string)(await _fixture.ScalarAsync($"SELECT [Name] FROM [sales].[Prospect] WHERE [Id] = {callCampaign}"))!);

            // A disqualified prospect only loses its research data; the name and address stay.
            Assert.Equal("Prospect due", (string)(await _fixture.ScalarAsync($"SELECT [Name] FROM [sales].[Prospect] WHERE [Id] = {disqualified}"))!);
            Assert.Null(await _fixture.ScalarAsync($"SELECT [WhyFit] FROM [sales].[Prospect] WHERE [Id] = {disqualified}"));
            Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync(
                $"SELECT [IsIdentityRemoved] FROM [outreach].[ProspectAnonymisation] WHERE [ProspectId] = {disqualified}")));

            // Nothing left to do for this business on the next run.
            await using var context2 = _fixture.CreateContext();
            var overview = await Service(context2, new Mock<IOutreachAdminAlert>()).GetOverviewAsync(setup.BusinessId, DateTime.UtcNow, 1);
            Assert.Empty(overview.Rows);
            Assert.True(overview.IsEnforced);
        }
        finally
        {
            await SetEnforcedSqlAsync(false);
        }
    }

    [SkippableFact]
    public async Task OneFailure_NeverStopsTheRun_IsAuditedAndAlerted_AndLeavesThatProspectUnchanged()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await SetEnforcedSqlAsync(true);
        var trigger = "TR_Test_FailRetention_" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var setup = await SeedAsync();
            var failing = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 200);
            var fine = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 210);
            await _fixture.ScalarAsync($@"
                EXEC(N'CREATE TRIGGER [sales].[{trigger}] ON [sales].[Prospect] AFTER UPDATE AS
                       IF EXISTS (SELECT 1 FROM inserted WHERE [Id] = {failing}) THROW 51000, N''forced failure'', 1;');
                SELECT 1;");

            var alert = new Mock<IOutreachAdminAlert>();
            RetentionRunResult result;
            await using (var context = _fixture.CreateContext())
                result = await Service(context, alert).RunAsync(DateTime.UtcNow);

            Assert.True(result.Failed >= 1);
            Assert.Equal("Erased prospect", (string)(await _fixture.ScalarAsync($"SELECT [Name] FROM [sales].[Prospect] WHERE [Id] = {fine}"))!);
            Assert.Equal("Prospect due", (string)(await _fixture.ScalarAsync($"SELECT [Name] FROM [sales].[Prospect] WHERE [Id] = {failing}"))!);
            Assert.Null(await _fixture.ScalarAsync($"SELECT [Id] FROM [outreach].[ProspectAnonymisation] WHERE [ProspectId] = {failing}"));
            Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
                $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [EntityId] = {failing} AND [ActionType] = N'{OutreachRetentionService.AuditFailed}'")));
            alert.Verify(a => a.RaiseAsync(It.Is<string>(key => key.StartsWith("retention-failed")), It.IsAny<string>(), setup.BusinessId), Times.AtLeastOnce);
        }
        finally
        {
            await _fixture.ScalarAsync($"DROP TRIGGER IF EXISTS [sales].[{trigger}]; SELECT 1;");
            await SetEnforcedSqlAsync(false);
        }
    }

    [SkippableFact]
    public async Task OnlyASuperAdmin_CanSwitchRetentionOn_AndItIsAudited()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await SetEnforcedSqlAsync(false);
        try
        {
            await using var context = _fixture.CreateContext();
            var service = Service(context, new Mock<IOutreachAdminAlert>());

            Assert.False((await service.SetEnforcedAsync(true, "operator-1", isSuperAdmin: false)).Success);
            Assert.False(await service.IsEnforcedAsync());

            Assert.True((await service.SetEnforcedAsync(true, "admin-1", isSuperAdmin: true)).Success);
            Assert.True(await service.IsEnforcedAsync());
            Assert.False((await service.SetEnforcedAsync(true, "admin-1", isSuperAdmin: true)).Success);

            Assert.True((await service.SetEnforcedAsync(false, "admin-1", isSuperAdmin: true)).Success);
            Assert.False(await service.IsEnforcedAsync());
        }
        finally
        {
            await SetEnforcedSqlAsync(false);
        }
    }

    [SkippableFact]
    public async Task Hold_CreatesTheEligibilityRowWhenMissing_IsAuditedAndIsPerBusiness()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var other = await SeedAsync();
        var prospect = await AddProspectAsync(setup, setup.EmailCampaign, daysOld: 200);
        Assert.Null(await _fixture.ScalarAsync($"SELECT [Id] FROM [outreach].[ProspectEligibility] WHERE [ProspectId] = {prospect}"));

        await using var context = _fixture.CreateContext();
        var service = Service(context, new Mock<IOutreachAdminAlert>());

        Assert.False((await service.SetHoldAsync(other.BusinessId, prospect, true, "operator-1")).Success);
        Assert.True((await service.SetHoldAsync(setup.BusinessId, prospect, true, "operator-1")).Success);
        Assert.True(Convert.ToBoolean(await _fixture.ScalarAsync($"SELECT [IsRetentionHold] FROM [outreach].[ProspectEligibility] WHERE [ProspectId] = {prospect}")));
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [EntityId] = {prospect} AND [ActionType] = N'{OutreachRetentionService.AuditHoldSet}'")));

        Assert.True((await service.SetHoldAsync(setup.BusinessId, prospect, false, "operator-1")).Success);
        Assert.False(Convert.ToBoolean(await _fixture.ScalarAsync($"SELECT [IsRetentionHold] FROM [outreach].[ProspectEligibility] WHERE [ProspectId] = {prospect}")));
    }

    // ------------------------------------------------------------------ setup

    private sealed record Setup(int BusinessId, int EmailCampaign, int CallCampaign, int SenderId, int ProfileId);

    private static OutreachRetentionService Service(PortalDbContext context, Mock<IOutreachAdminAlert> alert) =>
        new(new ProspectAnonymisationRepository(context), new ProspectEligibilityRepository(context),
            new OutreachAnonymiser(new ProspectAnonymisationRepository(context), new OutreachMessageRepository(context), new OutreachTransaction(context)),
            new AuditEntryRepository(context), new PlatformConfigRepository(context), alert.Object, new OutreachOptions());

    private Task SetEnforcedSqlAsync(bool isEnforced) => _fixture.ScalarAsync($@"
        MERGE [dbo].[PlatformConfig] AS target
        USING (SELECT N'{OutreachRetentionService.EnforcedKey}' AS [Key]) AS source ON target.[Key] = source.[Key]
        WHEN MATCHED THEN UPDATE SET [Value] = N'{(isEnforced ? "true" : "false")}'
        WHEN NOT MATCHED THEN INSERT ([Key], [Value]) VALUES (source.[Key], N'{(isEnforced ? "true" : "false")}');
        SELECT 1;");

    /// <summary>A prospect created <paramref name="daysOld"/> days ago, with a name and research text so a wipe is visible.</summary>
    private async Task<int> AddProspectAsync(Setup setup, int campaignId, int daysOld, byte status = 1, int? convertedLeadId = null) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [WhyFit], [Status], [ConvertedLeadRequestId], [CreatedAtUtc])
            VALUES ({setup.BusinessId}, {campaignId}, N'Prospect due', N'p{Guid.NewGuid():N}@retention.example', N'p{Guid.NewGuid():N}@retention.example',
                    N'Research text', {status}, {(convertedLeadId.HasValue ? convertedLeadId.Value.ToString() : "NULL")}, DATEADD(DAY, -{daysOld}, GETUTCDATE()));
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    /// <summary>An email of the prospect accepted <paramref name="daysAgo"/> days ago.</summary>
    private async Task AddMessageAsync(Setup setup, int prospectId, int campaignId, int daysAgo, bool isDryRun = false)
    {
        int id;
        await using (var context = _fixture.CreateContext())
        {
            id = await new OutreachMessageRepository(context).InsertAsync(new OutreachMessage
            {
                BusinessId = setup.BusinessId,
                ProspectCampaignId = campaignId,
                ProspectId = prospectId,
                MessageSequence = 1,
                SenderAccountId = setup.SenderId,
                OutreachProfileId = setup.ProfileId,
                RecipientAddress = $"p{prospectId}@retention.example",
                Subject = "Quick idea",
                Body = "Hello,\n\nA short note.",
                OptOutToken = OptOutTokenGenerator.NewToken()
            });
        }

        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[OutreachMessage]
            SET [OutreachMessageStatusTypeId] = {(byte)OutreachMessageStatus.Accepted}, [IsDryRun] = {(isDryRun ? 1 : 0)},
                [AcceptedAtUtc] = DATEADD(DAY, -{daysAgo}, GETUTCDATE())
            WHERE [Id] = {id};
            SELECT 1;");
    }

    private async Task<Setup> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Retention test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var context = _fixture.CreateContext();
        var profileId = await new OutreachProfileRepository(context).InsertAsync(new OutreachProfile
        {
            BusinessId = business,
            ProfileName = "Retention " + suffix,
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
        var emailCampaign = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [OutreachProfileId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Retention email {suffix}', 2, 2, {senderId}, {profileId}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var callCampaign = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign] ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [IsDryRun])
            VALUES ({business}, N'Retention calls {suffix}', 2, 1, 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        return new Setup(business, emailCampaign, callCampaign, senderId, profileId);
    }
}
