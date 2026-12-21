using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 15.1 against real SQL Server: the Review_Queue lists Draft first emails only, in stable
/// order, with the position, the next message (wrapping), the exact preview, the attention list of
/// drafts that fail the approval checks, and the manual approval counter. Follow-ups, approved
/// emails and dry-run drafts of a real campaign never appear (R10.6, R10.15).
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class ReviewQueueIntegrationTests
{
    private const string UserId = "review-user";
    private const string CleanBody = "Hello,\n\nWe help event teams keep speakers and files in one place.\n\nWould a short look help?";

    private readonly OutreachSqlFixture _fixture;

    public ReviewQueueIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Queue_ListsDraftFirstEmailsInOrder_WithPositionNextAndPreview()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var first = await InsertDraftAsync(setup, "info@first.example");
        var second = await InsertDraftAsync(setup, "info@second.example");
        var third = await InsertDraftAsync(setup, "info@third.example");
        await InsertDraftAsync(setup, "info@followup.example", sequence: 2);
        await InsertDraftAsync(setup, "info@dryrun.example", isDryRun: true);
        var approved = await InsertDraftAsync(setup, "info@approved.example");
        await ApproveAsync(setup, approved);

        await using var context = _fixture.CreateContext();
        var service = Service(context);
        var campaign = (await new ProspectCampaignRepository(context).GetByIdUnfilteredAsync(setup.CampaignId, setup.BusinessId))!;

        var start = await service.GetAsync(setup.BusinessId, campaign, null);
        Assert.Equal(3, start.TotalCount);
        Assert.Equal(1, start.Position);
        Assert.Equal(first, start.Current!.Id);
        Assert.Equal(second, start.NextMessageId);
        Assert.True(start.CurrentCheck!.CanApprove, string.Join(" | ", start.CurrentCheck.Problems));
        Assert.NotNull(start.Preview);
        Assert.Contains("Would a short look help?", start.Preview!.HtmlBody);
        Assert.Empty(start.Attention);
        Assert.Equal(1, start.ManualApprovals);
        Assert.False(start.IsPolicyApproved);

        // The last message wraps to the first for Skip and Approve and next.
        var last = await service.GetAsync(setup.BusinessId, campaign, third);
        Assert.Equal(3, last.Position);
        Assert.Equal(first, last.NextMessageId);

        // An id that is not in the queue (approved, follow-up, another campaign) shows the first.
        Assert.Equal(first, (await service.GetAsync(setup.BusinessId, campaign, approved)).Current!.Id);
    }

    [SkippableFact]
    public async Task Queue_ListsDraftsThatFailTheChecks_InNeedsAttention()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        await InsertDraftAsync(setup, "info@clean.example");
        var withLink = await InsertDraftAsync(setup, "info@link.example", body: "Hello,\n\nSee www.northside.example for more.");
        var unverified = await InsertDraftAsync(setup, "info@unverified.example", verify: false);

        await using var context = _fixture.CreateContext();
        var campaign = (await new ProspectCampaignRepository(context).GetByIdUnfilteredAsync(setup.CampaignId, setup.BusinessId))!;
        var queue = await Service(context).GetAsync(setup.BusinessId, campaign, withLink);

        Assert.Equal(3, queue.TotalCount);
        Assert.Equal(2, queue.Position);
        Assert.False(queue.CurrentCheck!.CanApprove);
        Assert.Equal(new[] { withLink, unverified }, queue.Attention.Select(item => item.MessageId).ToArray());
        Assert.Contains(queue.Attention[0].Problems, problem => problem.StartsWith("The body contains"));
        Assert.Contains(queue.Attention[1].Problems, problem => problem.StartsWith(EligibilityConditions.Verified));
    }

    [SkippableFact]
    public async Task Queue_WithNoDrafts_IsEmpty()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var approved = await InsertDraftAsync(setup, "info@done.example");
        await ApproveAsync(setup, approved);

        await using var context = _fixture.CreateContext();
        var campaign = (await new ProspectCampaignRepository(context).GetByIdUnfilteredAsync(setup.CampaignId, setup.BusinessId))!;
        var queue = await Service(context).GetAsync(setup.BusinessId, campaign, null);

        Assert.Equal(0, queue.TotalCount);
        Assert.Null(queue.Current);
        Assert.Empty(queue.Attention);
    }

    [SkippableFact]
    public async Task NavigationCounts_CountDraftFirstEmailsAndDueFollowUps_InTheCampaignsMode()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        await InsertDraftAsync(setup, "info@a.example");
        await InsertDraftAsync(setup, "info@b.example");
        await InsertDraftAsync(setup, "info@dry.example", isDryRun: true);          // other mode: not counted
        var approved = await InsertDraftAsync(setup, "info@approved.example");
        await ApproveAsync(setup, approved);                                         // left the queue
        var notDue = await InsertDraftAsync(setup, "info@notdue.example", sequence: 2);
        var due = await InsertDraftAsync(setup, "info@due.example", sequence: 2);
        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[OutreachMessage] SET [FollowUpReviewStateTypeId] = {(byte)FollowUpReviewState.NotDue} WHERE [Id] = {notDue};
            UPDATE [outreach].[OutreachMessage] SET [FollowUpReviewStateTypeId] = {(byte)FollowUpReviewState.DueForReview} WHERE [Id] = {due};
            SELECT 1;");

        // A closed email campaign of the same business is never listed.
        var closed = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [OutreachProfileId], [MarketCode], [IsDryRun])
            VALUES ({setup.BusinessId}, N'Closed', 3, 2, {setup.SenderId}, {setup.ProfileId}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await using var context = _fixture.CreateContext();
        var counts = await new OutreachNavigationService(new OutreachMessageRepository(context)).GetCountsAsync(setup.BusinessId);

        var campaign = Assert.Single(counts.Campaigns);
        Assert.Equal(setup.CampaignId, campaign.CampaignId);
        Assert.NotEqual(closed, campaign.CampaignId);
        Assert.Equal(2, campaign.FirstEmails);
        Assert.Equal(1, campaign.FollowUpsDue);
        Assert.Equal(3, counts.ReviewTotal);
        Assert.Equal(0, counts.UnknownCount);
    }

    // ------------------------------------------------------------------ setup

    private sealed record Setup(int BusinessId, int CampaignId, int SenderId, int ProfileId);

    private static ReviewQueueService Service(PortalDbContext context)
    {
        var options = new OutreachOptions();
        var messages = new OutreachMessageRepository(context);
        var suppression = new SuppressionService(new SuppressionRepository(context), messages, new AuditEntryRepository(context));
        var eligibility = new EligibilityService(new ProspectRepository(context), new ProspectEligibilityRepository(context), suppression, options);
        var checks = new ApprovalCheckService(new ProspectRepository(context), new SenderAccountRepository(context),
            new OutreachProfileRepository(context), eligibility, options);
        var policies = new CompliancePolicyService(new CompliancePolicyRepository(context), new AuditEntryRepository(context), new OutreachMarketService(new OutreachMarketRepository(context)));
        return new ReviewQueueService(messages, checks, policies, options);
    }

    private async Task<Setup> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Review test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var context = _fixture.CreateContext();
        var profileId = await new OutreachProfileRepository(context).InsertAsync(new OutreachProfile
        {
            BusinessId = business,
            ProfileName = "Review " + suffix,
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
            VALUES ({business}, N'Review {suffix}', 2, 2, {senderId}, {profileId}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        return new Setup(business, campaignId, senderId, profileId);
    }

    /// <summary>An eligible prospect (verified unless told otherwise) with one Draft email.</summary>
    private async Task<int> InsertDraftAsync(Setup setup, string email, byte sequence = 1, bool isDryRun = false,
        string body = CleanBody, bool verify = true)
    {
        var prospectId = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({setup.BusinessId}, {setup.CampaignId}, N'Prospect {email}', N'{email}', N'{email}', N'https://source.example/about', 2);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await using var context = _fixture.CreateContext();
        var eligibility = new ProspectEligibilityRepository(context);
        await eligibility.UpsertImportFieldsAsync(setup.BusinessId, prospectId, "limited company", "https://registry.example/company");
        if (verify)
            Assert.True(await eligibility.SetVerifiedAsync(setup.BusinessId, prospectId, UserId, "https://source.example/contact"));

        return await new OutreachMessageRepository(context).InsertAsync(new OutreachMessage
        {
            BusinessId = setup.BusinessId,
            ProspectCampaignId = setup.CampaignId,
            ProspectId = prospectId,
            MessageSequence = sequence,
            SenderAccountId = setup.SenderId,
            OutreachProfileId = setup.ProfileId,
            IsDryRun = isDryRun,
            RecipientAddress = email,
            Subject = "Speaker coordination",
            Body = body,
            OptOutToken = OptOutTokenGenerator.NewToken()
        });
    }

    private async Task ApproveAsync(Setup setup, int messageId)
    {
        await using var context = _fixture.CreateContext();
        Assert.True(await new OutreachMessageRepository(context).ApproveAsync(messageId, setup.BusinessId,
            OutreachTextRules.ComputeContentHash("Speaker coordination", CleanBody), UserId, ApprovalKind.Manual, null, null));
    }
}
