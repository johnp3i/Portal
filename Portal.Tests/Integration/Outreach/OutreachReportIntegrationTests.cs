using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 23.4 against real SQL Server: the campaign email results read real accepted emails only
/// (dry runs and drafts never count), the attribution save (blank = Unknown, an invalid field
/// rejects the whole save, audited), campaign notes, and evaluation groups (market fixed once the
/// group has campaigns, exclusion reason length, every change audited, the group report).
/// Every test seeds its own business. Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class OutreachReportIntegrationTests
{
    private const string UserId = "report-user";
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private readonly OutreachSqlFixture _fixture;

    public OutreachReportIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task CampaignResults_CountRealAcceptedEmailsOnly()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var campaign = await AddCampaignAsync(setup, "UK", "Results");
        var first = await AddProspectAsync(setup, campaign, "info@first.example");
        var second = await AddProspectAsync(setup, campaign, "info@second.example");
        var dryRun = await AddProspectAsync(setup, campaign, "info@dry.example");
        var draft = await AddProspectAsync(setup, campaign, "info@draft.example");

        var accepted = new DateTime(2026, 10, 2, 9, 30, 0, DateTimeKind.Utc);
        await AddMessageAsync(setup, campaign, first, 1, OutreachMessageStatus.Accepted, accepted);
        await AddMessageAsync(setup, campaign, first, 2, OutreachMessageStatus.Accepted, accepted.AddDays(5));
        await AddMessageAsync(setup, campaign, second, 1, OutreachMessageStatus.Accepted, accepted.AddDays(1));
        await AddMessageAsync(setup, campaign, dryRun, 1, OutreachMessageStatus.Accepted, accepted.AddDays(-10), isDryRun: true);
        await AddMessageAsync(setup, campaign, draft, 1, OutreachMessageStatus.Draft, null);

        await using (var context = _fixture.CreateContext())
        {
            Assert.True((await Service(context).SaveAttributionAsync(setup.BusinessId, first, "1", "1", "1", null, UserId, DateTime.UtcNow)).Success);
            // A dry-run prospect's attribution never reaches the figures.
            Assert.True((await Service(context).SaveAttributionAsync(setup.BusinessId, dryRun, "4", "4", "4", null, UserId, DateTime.UtcNow)).Success);
        }

        await using (var context = _fixture.CreateContext())
        {
            var results = await Service(context).GetCampaignResultsAsync(setup.BusinessId, campaign, 1, Today);
            var figures = results.Figures;
            Assert.Equal(2, figures.Contacted);
            Assert.Equal(3, figures.AcceptedEmails);
            Assert.Equal(1, figures.PaidSubscriptions.Known);
            Assert.Equal(1, figures.PaidSubscriptions.UnknownProspects);
            Assert.Equal(50m, figures.ConversionRatePercent);
            Assert.Equal(new DateOnly(2026, 10, 2), figures.WindowStart);
        }
    }

    [SkippableFact]
    public async Task CampaignResults_WithNobodyContacted_AreNotAvailable()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var campaign = await AddCampaignAsync(setup, "UK", "Empty");

        await using var context = _fixture.CreateContext();
        var figures = (await Service(context).GetCampaignResultsAsync(setup.BusinessId, campaign, 1, Today)).Figures;
        Assert.Equal(0, figures.Contacted);
        Assert.Null(figures.ConversionRatePercent);
        Assert.Null(figures.WindowStart);
    }

    [SkippableFact]
    public async Task SaveAttribution_BlankStaysUnknown_InvalidRejectsTheWholeSave_AndIsAudited()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var campaign = await AddCampaignAsync(setup, "UK", "Attribution");
        var prospect = await AddProspectAsync(setup, campaign, "info@attr.example");

        await using (var context = _fixture.CreateContext())
        {
            var saved = await Service(context).SaveAttributionAsync(setup.BusinessId, prospect, "2", "", "0", "  Trial started  ", UserId, DateTime.UtcNow);
            Assert.True(saved.Success, saved.Message);
        }

        await using (var context = _fixture.CreateContext())
        {
            var stored = await Service(context).GetAttributionAsync(setup.BusinessId, prospect);
            Assert.NotNull(stored);
            Assert.Equal(2, stored!.TrialRegistrations);
            Assert.Null(stored.ActivatedTrials);
            Assert.Equal(0, stored.PaidSubscriptions);
            Assert.Equal("Trial started", stored.Note);
            Assert.Equal(UserId, stored.RecordedByUserId);
        }

        await using (var context = _fixture.CreateContext())
        {
            var rejected = await Service(context).SaveAttributionAsync(setup.BusinessId, prospect, "5", "-1", "x", null, UserId, DateTime.UtcNow);
            Assert.False(rejected.Success);
            Assert.Contains("Activated trials", rejected.Message);
            Assert.Contains("Paid subscriptions", rejected.Message);
        }

        await using (var context = _fixture.CreateContext())
        {
            // The stored values are unchanged.
            var stored = await Service(context).GetAttributionAsync(setup.BusinessId, prospect);
            Assert.Equal(2, stored!.TrialRegistrations);
            Assert.Equal(0, stored.PaidSubscriptions);
        }

        Assert.Equal(1, await AuditCountAsync(setup.BusinessId, OutreachReportService.AttributionAuditEntity));

        // Another business cannot write to this prospect.
        var other = await SeedAsync();
        await using (var context = _fixture.CreateContext())
            Assert.False((await Service(context).SaveAttributionAsync(other.BusinessId, prospect, "1", "1", "1", null, UserId, DateTime.UtcNow)).Success);
    }

    [SkippableFact]
    public async Task CampaignNotes_AreValidated_AndListedNewestFirst()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var campaign = await AddCampaignAsync(setup, "UK", "Notes");

        await using (var context = _fixture.CreateContext())
        {
            var service = Service(context);
            Assert.False((await service.AddCampaignNoteAsync(setup.BusinessId, campaign, 1, "   ", UserId)).Success);
            Assert.False((await service.AddCampaignNoteAsync(setup.BusinessId, campaign, 1, new string('a', 4001), UserId)).Success);
            Assert.False((await service.AddCampaignNoteAsync(setup.BusinessId, campaign, 9, "Valid text", UserId)).Success);
            Assert.True((await service.AddCampaignNoteAsync(setup.BusinessId, campaign, (byte)CampaignNoteCategory.Objections, "Switching effort, not price.", UserId)).Success);
            Assert.True((await service.AddCampaignNoteAsync(setup.BusinessId, campaign, (byte)CampaignNoteCategory.ReplyPatterns, new string('b', 4000), UserId)).Success);
        }

        await using (var context = _fixture.CreateContext())
        {
            var results = await Service(context).GetCampaignResultsAsync(setup.BusinessId, campaign, 1, Today);
            Assert.Equal(2, results.NotesTotal);
            Assert.Equal(CampaignNoteCategory.ReplyPatterns, results.Notes[0].Category);
            Assert.Equal("Switching effort, not price.", results.Notes[1].NoteText);
        }
    }

    [SkippableFact]
    public async Task Group_MarketIsFixedOnceItHasCampaigns_AndEveryChangeIsAudited()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var ukOne = await AddCampaignAsync(setup, "UK", "UK one");
        var ukTwo = await AddCampaignAsync(setup, "UK", "UK two");
        var us = await AddCampaignAsync(setup, "US", "US one");
        var none = Array.Empty<GroupMembershipInput>();

        int groupId;
        await using (var context = _fixture.CreateContext())
        {
            var created = await Service(context).SaveGroupAsync(setup.BusinessId, null, "UK first round", "uk", "South East", none, UserId);
            Assert.True(created.Success, created.Message);
            groupId = created.Id!.Value;

            // Names are unique per business.
            Assert.False((await Service(context).SaveGroupAsync(setup.BusinessId, null, "UK first round", "UK", null, none, UserId)).Success);
        }

        await using (var context = _fixture.CreateContext())
        {
            var form = await Service(context).GetGroupFormAsync(setup.BusinessId, groupId);
            Assert.False(form!.IsMarketFixed);
            Assert.Equal(new[] { ukOne, ukTwo }.OrderBy(id => id), form.Candidates.Select(candidate => candidate.CampaignId).OrderBy(id => id));

            // A campaign of another market is refused.
            var wrongMarket = await Service(context).SaveGroupAsync(setup.BusinessId, groupId, "UK first round", "UK", "South East",
                new[] { new GroupMembershipInput(us, GroupMembership.Included, null) }, UserId);
            Assert.False(wrongMarket.Success);

            // The exclusion reason is at most 500 characters.
            var tooLong = await Service(context).SaveGroupAsync(setup.BusinessId, groupId, "UK first round", "UK", "South East",
                new[] { new GroupMembershipInput(ukTwo, GroupMembership.Excluded, new string('r', 501)) }, UserId);
            Assert.False(tooLong.Success);
            Assert.Contains("UK two", tooLong.Message);

            var saved = await Service(context).SaveGroupAsync(setup.BusinessId, groupId, "UK first round", "UK", "South East", new[]
            {
                new GroupMembershipInput(ukOne, GroupMembership.Included, null),
                new GroupMembershipInput(ukTwo, GroupMembership.Excluded, "Internal test list")
            }, UserId);
            Assert.True(saved.Success, saved.Message);
        }

        await using (var context = _fixture.CreateContext())
        {
            var form = await Service(context).GetGroupFormAsync(setup.BusinessId, groupId);
            Assert.True(form!.IsMarketFixed);
            Assert.Equal(GroupMembership.Included, form.Candidates.Single(candidate => candidate.CampaignId == ukOne).Membership);
            var excluded = form.Candidates.Single(candidate => candidate.CampaignId == ukTwo);
            Assert.Equal(GroupMembership.Excluded, excluded.Membership);
            Assert.Equal("Internal test list", excluded.ExclusionNote);

            var marketChange = await Service(context).SaveGroupAsync(setup.BusinessId, groupId, "UK first round", "US", "South East", none, UserId);
            Assert.False(marketChange.Success);
            Assert.Contains("fixed at UK", marketChange.Message);

            // Not chosen removes the row.
            Assert.True((await Service(context).SaveGroupAsync(setup.BusinessId, groupId, "UK first round", "UK", "South East",
                new[] { new GroupMembershipInput(ukTwo, GroupMembership.NotChosen, null) }, UserId)).Success);
        }

        await using (var context = _fixture.CreateContext())
        {
            var form = await Service(context).GetGroupFormAsync(setup.BusinessId, groupId);
            Assert.Equal(GroupMembership.NotChosen, form!.Candidates.Single(candidate => candidate.CampaignId == ukTwo).Membership);
        }

        // Created, UK one included, UK two excluded, UK two removed.
        Assert.Equal(4, await AuditCountAsync(setup.BusinessId, OutreachReportService.GroupAuditEntity));
    }

    [SkippableFact]
    public async Task Group_MarketChangeWithoutCampaigns_NeverBringsInACampaignOfTheOldMarket()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var uk = await AddCampaignAsync(setup, "UK", "UK only");

        await using var context = _fixture.CreateContext();
        var groupId = (await Service(context).SaveGroupAsync(setup.BusinessId, null, "Switch", "UK", null, Array.Empty<GroupMembershipInput>(), UserId)).Id!.Value;

        var result = await Service(context).SaveGroupAsync(setup.BusinessId, groupId, "Switch", "FR", null,
            new[] { new GroupMembershipInput(uk, GroupMembership.Included, null) }, UserId);
        Assert.False(result.Success);
        Assert.Contains("FR", result.Message);

        // Changing the market alone is allowed while the group has no campaigns.
        Assert.True((await Service(context).SaveGroupAsync(setup.BusinessId, groupId, "Switch", "FR", null,
            new[] { new GroupMembershipInput(uk, GroupMembership.NotChosen, null) }, UserId)).Success);
    }

    [SkippableFact]
    public async Task GroupReport_TotalsTheIncludedCampaigns_AndListsTheExcludedWithTheirReason()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var one = await AddCampaignAsync(setup, "UK", "Report one");
        var two = await AddCampaignAsync(setup, "UK", "Report two");
        var test = await AddCampaignAsync(setup, "UK", "Report test");
        var accepted = new DateTime(2026, 11, 2, 10, 0, 0, DateTimeKind.Utc);

        var a = await AddProspectAsync(setup, one, "info@a.example");
        var b = await AddProspectAsync(setup, two, "info@b.example");
        var c = await AddProspectAsync(setup, two, "info@c.example");
        var t = await AddProspectAsync(setup, test, "info@t.example");
        await AddMessageAsync(setup, one, a, 1, OutreachMessageStatus.Accepted, accepted);
        await AddMessageAsync(setup, two, b, 1, OutreachMessageStatus.Accepted, accepted.AddDays(-3));
        await AddMessageAsync(setup, two, c, 1, OutreachMessageStatus.Accepted, accepted);
        await AddMessageAsync(setup, test, t, 1, OutreachMessageStatus.Accepted, accepted);

        int groupId;
        await using (var context = _fixture.CreateContext())
        {
            var service = Service(context);
            Assert.True((await service.SaveAttributionAsync(setup.BusinessId, a, "1", "1", "1", null, UserId, DateTime.UtcNow)).Success);
            Assert.True((await service.SaveAttributionAsync(setup.BusinessId, t, "1", "1", "1", null, UserId, DateTime.UtcNow)).Success);
            groupId = (await service.SaveGroupAsync(setup.BusinessId, null, "Report group", "UK", null, Array.Empty<GroupMembershipInput>(), UserId)).Id!.Value;
            Assert.True((await service.SaveGroupAsync(setup.BusinessId, groupId, "Report group", "UK", null, new[]
            {
                new GroupMembershipInput(one, GroupMembership.Included, null),
                new GroupMembershipInput(two, GroupMembership.Included, null),
                new GroupMembershipInput(test, GroupMembership.Excluded, "Internal test list")
            }, UserId)).Success);
        }

        await using (var context = _fixture.CreateContext())
        {
            var report = await Service(context).GetGroupReportAsync(setup.BusinessId, groupId, Today);
            Assert.NotNull(report);
            Assert.Equal(3, report!.Total.Contacted);
            Assert.Equal(1, report.Total.PaidSubscriptions.Known);
            Assert.Equal(33.33m, report.Total.ConversionRatePercent);
            Assert.Equal(new DateOnly(2026, 10, 30), report.Total.WindowStart);

            Assert.Equal(2, report.Included.Count);
            var rowTwo = report.Included.Single(row => row.CampaignId == two);
            Assert.Equal(2, rowTwo.Figures.Contacted);
            Assert.Equal(1, rowTwo.DistinctSubjects);
            Assert.Equal("Speaker coordination", rowTwo.Subject);
            Assert.True(rowTwo.IsLimitDefault);

            var excluded = Assert.Single(report.Excluded);
            Assert.Equal(test, excluded.CampaignId);
            Assert.Equal("Internal test list", excluded.Reason);

            // The campaign's own results are unchanged by the group.
            var own = await Service(context).GetCampaignResultsAsync(setup.BusinessId, test, 1, Today);
            Assert.Equal(1, own.Figures.Contacted);
            Assert.Equal(1, own.Figures.PaidSubscriptions.Known);
        }

        // Another business never sees the group.
        var other = await SeedAsync();
        await using (var context = _fixture.CreateContext())
            Assert.Null(await Service(context).GetGroupReportAsync(other.BusinessId, groupId, Today));
    }

    // ------------------------------------------------------------------ markets (migration 243)

    [SkippableFact]
    public async Task MarketTable_IsSeededWithTheEuMembersTheUkTheUsAndAustralia()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        await using var context = _fixture.CreateContext();
        var codes = (await new OutreachMarketService(new OutreachMarketRepository(context)).GetActiveAsync()).Select(market => market.Code).ToHashSet();

        foreach (var code in new[] { "UK", "US", "FR", "AU", "CY", "GR", "DE", "ES", "IT", "IE", "MT", "NL" })
            Assert.Contains(code, codes);
        // 27 EU member states + UK + US + AU.
        Assert.True(codes.Count >= 30, $"Expected at least 30 active markets, found {codes.Count}.");
    }

    [SkippableFact]
    public async Task Group_CanUseAnEuMarket_AndRejectsAnUnknownOrSwitchedOffOne()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var none = Array.Empty<GroupMembershipInput>();
        var cyprus = await AddCampaignAsync(setup, "CY", "Cyprus one");
        var greece = await AddCampaignAsync(setup, "GR", "Greece one");

        await using var context = _fixture.CreateContext();
        var service = Service(context);

        var created = await service.SaveGroupAsync(setup.BusinessId, null, "Cyprus pilot", "cy", "Nicosia", none, UserId);
        Assert.True(created.Success, created.Message);
        var groupId = created.Id!.Value;

        var form = await service.GetGroupFormAsync(setup.BusinessId, groupId);
        Assert.Equal(new[] { cyprus }, form!.Candidates.Select(candidate => candidate.CampaignId));
        Assert.DoesNotContain(greece, form.Candidates.Select(candidate => candidate.CampaignId));

        Assert.False((await service.SaveGroupAsync(setup.BusinessId, null, "Nowhere", "QQ", null, none, UserId)).Success);

        // A switched-off market cannot be chosen for a new group.
        var testCode = "Z" + (char)('A' + Random.Shared.Next(0, 26));
        await _fixture.ScalarAsync($@"
            IF NOT EXISTS (SELECT 1 FROM [outreach].[Market] WHERE [Code] = '{testCode}')
                INSERT INTO [outreach].[Market] ([Code], [Name], [IsActive], [SortOrder]) VALUES ('{testCode}', N'Test market {testCode}', 0, 999);
            UPDATE [outreach].[Market] SET [IsActive] = 0 WHERE [Code] = '{testCode}';
            SELECT 1;");
        Assert.False((await service.SaveGroupAsync(setup.BusinessId, null, "Switched off", testCode, null, none, UserId)).Success);
    }

    [SkippableFact]
    public async Task DatabaseRejectsAMarketCodeThatIsNotInTheTable()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [MarketCode], [IsDryRun])
            VALUES ({setup.BusinessId}, N'Unknown market', 2, 1, 'QQ', 0);
            SELECT 1;"));
    }

    [SkippableFact]
    public async Task CampaignInAGroup_IsReportedAsSuch_SoItsMarketCanBeLocked()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var inGroup = await AddCampaignAsync(setup, "UK", "In a group");
        var free = await AddCampaignAsync(setup, "UK", "Not in a group");

        await using var context = _fixture.CreateContext();
        var service = Service(context);
        var groupId = (await service.SaveGroupAsync(setup.BusinessId, null, "Lock test", "UK", null, Array.Empty<GroupMembershipInput>(), UserId)).Id!.Value;
        Assert.True((await service.SaveGroupAsync(setup.BusinessId, groupId, "Lock test", "UK", null,
            new[] { new GroupMembershipInput(inGroup, GroupMembership.Excluded, "Test list") }, UserId)).Success);

        var groups = new EvaluationGroupRepository(context);
        Assert.True(await groups.IsCampaignInAnyGroupAsync(setup.BusinessId, inGroup));
        Assert.False(await groups.IsCampaignInAnyGroupAsync(setup.BusinessId, free));

        var other = await SeedAsync();
        Assert.False(await groups.IsCampaignInAnyGroupAsync(other.BusinessId, inGroup));
    }

    // ------------------------------------------------------------------ setup

    private sealed record Setup(int BusinessId, int SenderId, int ProfileId);

    private static OutreachReportService Service(PortalDbContext context) =>
        new(new OutreachReportRepository(context), new ProspectAttributionRepository(context), new CampaignNoteRepository(context),
            new EvaluationGroupRepository(context), new ProspectCampaignRepository(context), new ProspectRepository(context),
            new AuditEntryRepository(context), new OutreachTransaction(context), new OutreachOptions(),
            new OutreachMarketService(new OutreachMarketRepository(context)));

    private async Task<int> AuditCountAsync(int businessId, string entityType) =>
        Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [BusinessId] = {businessId} AND [EntityType] = N'{entityType}'"));

    private async Task<Setup> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Report test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var context = _fixture.CreateContext();
        var profileId = await new OutreachProfileRepository(context).InsertAsync(new OutreachProfile
        {
            BusinessId = business,
            ProfileName = "Report " + suffix,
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
        return new Setup(business, senderId, profileId);
    }

    private async Task<int> AddCampaignAsync(Setup setup, string market, string name) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [OutreachProfileId], [MarketCode], [IsDryRun])
            VALUES ({setup.BusinessId}, N'{name}', 2, 2, {setup.SenderId}, {setup.ProfileId}, '{market}', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    private async Task<int> AddProspectAsync(Setup setup, int campaignId, string email) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [Status])
            VALUES ({setup.BusinessId}, {campaignId}, N'Prospect {email}', N'{email}', N'{email}', 3);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    /// <summary>A message set straight to the given status; the transitions themselves are covered elsewhere.</summary>
    private async Task AddMessageAsync(Setup setup, int campaignId, int prospectId, byte sequence, OutreachMessageStatus status,
        DateTime? acceptedAtUtc, bool isDryRun = false)
    {
        int id;
        await using (var context = _fixture.CreateContext())
        {
            id = await new OutreachMessageRepository(context).InsertAsync(new OutreachMessage
            {
                BusinessId = setup.BusinessId,
                ProspectCampaignId = campaignId,
                ProspectId = prospectId,
                MessageSequence = sequence,
                SenderAccountId = setup.SenderId,
                OutreachProfileId = setup.ProfileId,
                RecipientAddress = $"p{prospectId}@recipient.example",
                Subject = sequence == 1 ? "Speaker coordination" : "Following up",
                Body = "Hello,\n\nA short note.",
                OptOutToken = OptOutTokenGenerator.NewToken(),
                FollowUpReviewState = sequence == 2 ? FollowUpReviewState.NotDue : null
            });
        }

        var acceptedSql = acceptedAtUtc.HasValue ? $"'{acceptedAtUtc.Value:yyyy-MM-ddTHH:mm:ss}'" : "NULL";
        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[OutreachMessage]
            SET [OutreachMessageStatusTypeId] = {(byte)status}, [AcceptedAtUtc] = {acceptedSql}, [IsDryRun] = {(isDryRun ? 1 : 0)}
            WHERE [Id] = {id};
            SELECT 1;");
    }
}
