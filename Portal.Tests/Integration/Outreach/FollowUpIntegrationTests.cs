using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 22.2 against real SQL Server: the follow-up schedule (due date from the accepted first email,
/// Due for review once the date has come, an Unknown email keeps it waiting, an expired review
/// approval returns to Due for review) and the Follow_Up_Review (both confirmations required, the
/// expiry at the end of the sender's local day, a reply outcome blocks, the preview uses the first
/// email's subject). Every test seeds its own business.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class FollowUpIntegrationTests
{
    private const string UserId = "followup-user";
    private const string London = "Europe/London";
    private const string FirstSubject = "Speaker coordination";
    private const string FirstBody = "Hello,\n\nWe help event teams keep speakers and files in one place.\n\nWould a short look help?";
    private const string FollowUpSubject = "Following up";
    private const string FollowUpBody = "Hello again,\n\nA short follow-up on my note last week. Would a two-minute walkthrough help?";

    private readonly OutreachSqlFixture _fixture;

    public FollowUpIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Scheduler_SetsTheDueDate_AndMarksItDueOnceTheDateHasCome()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var now = DateTime.UtcNow;
        var longAgo = now.AddDays(-30);
        var (_, dueFollowUp) = await InsertPairAsync(setup, "info@due.example", acceptedAtUtc: longAgo);
        var (_, laterFollowUp) = await InsertPairAsync(setup, "info@later.example", acceptedAtUtc: now);
        var (_, unsentFollowUp) = await InsertPairAsync(setup, "info@unsent.example", acceptedAtUtc: null);

        await using (var context = _fixture.CreateContext())
        {
            var result = await new FollowUpScheduler(new OutreachMessageRepository(context)).RunAsync(setup.BusinessId, now);
            Assert.Equal(2, result.DueDatesSet);
            Assert.Equal(1, result.BecameDue);
        }

        var due = await GetAsync(setup, dueFollowUp);
        Assert.Equal(FollowUpReviewState.DueForReview, due.FollowUpReviewState);
        Assert.Equal(FollowUpScheduler.ComputeDueDate(longAgo, London, CampaignOutreachService.DefaultFollowUpDelayBusinessDays), due.FollowUpDueDate);

        var later = await GetAsync(setup, laterFollowUp);
        Assert.Equal(FollowUpReviewState.NotDue, later.FollowUpReviewState);
        Assert.Equal(FollowUpScheduler.ComputeDueDate(now, London, CampaignOutreachService.DefaultFollowUpDelayBusinessDays), later.FollowUpDueDate);

        // A first email that was never sent gives no due date.
        Assert.Null((await GetAsync(setup, unsentFollowUp)).FollowUpDueDate);
    }

    [SkippableFact]
    public async Task Scheduler_UsesTheCampaignsFollowUpDelay()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[CampaignLimit] ([BusinessId], [ProspectCampaignId], [EmailDailyLimit], [FollowUpDelayBusinessDays])
            VALUES ({setup.BusinessId}, {setup.CampaignId}, 5, 2);
            SELECT 1;");
        var accepted = DateTime.UtcNow;
        var (_, followUp) = await InsertPairAsync(setup, "info@delay.example", acceptedAtUtc: accepted);

        await using (var context = _fixture.CreateContext())
            await new FollowUpScheduler(new OutreachMessageRepository(context)).RunAsync(setup.BusinessId, accepted);

        Assert.Equal(FollowUpScheduler.ComputeDueDate(accepted, London, 2), (await GetAsync(setup, followUp)).FollowUpDueDate);
    }

    [SkippableFact]
    public async Task Scheduler_KeepsAFollowUpWaiting_WhileTheProspectHasAnUnknownEmail()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var (initial, followUp) = await InsertPairAsync(setup, "info@unknown.example", acceptedAtUtc: DateTime.UtcNow.AddDays(-30));
        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[OutreachMessage] SET [FollowUpDueDate] = '2026-01-05' WHERE [Id] = {followUp};
            UPDATE [outreach].[OutreachMessage] SET [OutreachMessageStatusTypeId] = 7 WHERE [Id] = {initial};
            SELECT 1;");

        await using (var context = _fixture.CreateContext())
            Assert.Equal(0, (await new FollowUpScheduler(new OutreachMessageRepository(context)).RunAsync(setup.BusinessId, DateTime.UtcNow)).BecameDue);
        Assert.Equal(FollowUpReviewState.NotDue, (await GetAsync(setup, followUp)).FollowUpReviewState);

        // Reconciled as sent: the follow-up becomes due on the next pass.
        await _fixture.ScalarAsync($"UPDATE [outreach].[OutreachMessage] SET [OutreachMessageStatusTypeId] = 5 WHERE [Id] = {initial}; SELECT 1;");
        await using (var context = _fixture.CreateContext())
            Assert.Equal(1, (await new FollowUpScheduler(new OutreachMessageRepository(context)).RunAsync(setup.BusinessId, DateTime.UtcNow)).BecameDue);
    }

    [SkippableFact]
    public async Task Approve_NeedsBothConfirmations_AndExpiresAtTheEndOfTheSendersDay()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var followUp = await InsertDueFollowUpAsync(setup, "info@approve.example");
        var now = DateTime.UtcNow;

        await using (var context = _fixture.CreateContext())
        {
            var service = ReviewService(context);
            var rowVersion = (await new OutreachMessageRepository(context).GetByIdAsync(followUp, setup.BusinessId))!.RowVersion;

            Assert.False((await service.ApproveAsync(setup.BusinessId, followUp, rowVersion, true, false, UserId, now)).Success);
            Assert.False((await service.ApproveAsync(setup.BusinessId, followUp, rowVersion, false, true, UserId, now)).Success);
            var approved = await service.ApproveAsync(setup.BusinessId, followUp, rowVersion, true, true, UserId, now);
            Assert.True(approved.Success, approved.Message);
        }

        var message = await GetAsync(setup, followUp);
        Assert.Equal(OutreachMessageStatus.Approved, message.Status);
        Assert.Equal(FollowUpReviewState.ReviewApproved, message.FollowUpReviewState);
        Assert.Equal(UserId, message.FollowUpReviewedByUserId);
        Assert.Equal(OutreachTextRules.ComputeContentHash(FollowUpSubject, FollowUpBody), message.ApprovedContentHash);
        var expected = FollowUpScheduler.ApprovalExpiresAtUtc(now, London);
        Assert.True(Math.Abs((message.FollowUpApprovalExpiresAtUtc!.Value - expected).TotalSeconds) < 1);
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [BusinessId] = {setup.BusinessId} AND [ActionType] = N'{FollowUpReviewService.AuditApproved}'")));
    }

    [SkippableFact]
    public async Task ExpiredApproval_ReturnsToDueForReview_WithTheApprovalCleared()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var followUp = await InsertDueFollowUpAsync(setup, "info@expire.example");
        await using (var context = _fixture.CreateContext())
        {
            var rowVersion = (await new OutreachMessageRepository(context).GetByIdAsync(followUp, setup.BusinessId))!.RowVersion;
            Assert.True((await ReviewService(context).ApproveAsync(setup.BusinessId, followUp, rowVersion, true, true, UserId, DateTime.UtcNow)).Success);
        }
        await _fixture.ScalarAsync($"UPDATE [outreach].[OutreachMessage] SET [FollowUpApprovalExpiresAtUtc] = DATEADD(MINUTE, -1, GETUTCDATE()) WHERE [Id] = {followUp}; SELECT 1;");

        await using (var context = _fixture.CreateContext())
            Assert.Equal(1, (await new FollowUpScheduler(new OutreachMessageRepository(context)).RunAsync(setup.BusinessId, DateTime.UtcNow)).ApprovalsExpired);

        var message = await GetAsync(setup, followUp);
        Assert.Equal(OutreachMessageStatus.Draft, message.Status);
        Assert.Equal(FollowUpReviewState.DueForReview, message.FollowUpReviewState);
        Assert.Null(message.ApprovedContentHash);
        Assert.Null(message.FollowUpApprovalExpiresAtUtc);
    }

    [SkippableFact]
    public async Task Approve_IsBlockedByAReplyOutcome()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var followUp = await InsertDueFollowUpAsync(setup, "info@replied.example");

        await using var context = _fixture.CreateContext();
        var message = (await new OutreachMessageRepository(context).GetByIdAsync(followUp, setup.BusinessId))!;
        await new OutcomeRepository(context).InsertAsync(new OutcomeRecord
        {
            BusinessId = setup.BusinessId,
            ProspectId = message.ProspectId,
            ProspectCampaignId = setup.CampaignId,
            OutcomeType = OutcomeType.Question,
            Note = "Asked about pricing",
            RecordedByUserId = UserId,
            RecordedAtUtc = DateTime.UtcNow,
            ReviewStatus = OutcomeReviewStatus.NotRequired
        });

        var result = await ReviewService(context).ApproveAsync(setup.BusinessId, followUp, message.RowVersion, true, true, UserId, DateTime.UtcNow);

        Assert.False(result.Success);
        Assert.Contains("question", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(OutreachMessageStatus.Draft, (await GetAsync(setup, followUp)).Status);
    }

    [SkippableFact]
    public async Task Queue_ShowsTheDueFollowUp_WithTheFirstEmailsSubject_AndListsTheNotDueOnes()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var due = await InsertDueFollowUpAsync(setup, "info@queue.example");
        var (_, later) = await InsertPairAsync(setup, "info@notyet.example", acceptedAtUtc: DateTime.UtcNow);
        await using (var context = _fixture.CreateContext())
            await new FollowUpScheduler(new OutreachMessageRepository(context)).RunAsync(setup.BusinessId, DateTime.UtcNow);

        await using var read = _fixture.CreateContext();
        var campaign = (await new ProspectCampaignRepository(read).GetByIdUnfilteredAsync(setup.CampaignId, setup.BusinessId))!;
        var queue = await ReviewService(read).GetQueueAsync(setup.BusinessId, campaign, null, DateTime.UtcNow);

        Assert.Equal(1, queue.TotalCount);
        Assert.Equal(due, queue.Current!.Id);
        Assert.Empty(queue.CurrentBlockers);
        Assert.True(queue.IsThreaded);
        Assert.Equal(FirstSubject, queue.SentSubject);
        Assert.NotNull(queue.Preview);
        var notDue = Assert.Single(queue.NotDue);
        Assert.Equal(later, notDue.MessageId);
        Assert.NotNull(notDue.DueDate);
    }

    // ------------------------------------------------------------------ setup

    private sealed record Setup(int BusinessId, int CampaignId, int SenderId, int ProfileId);

    private static FollowUpReviewService ReviewService(PortalDbContext context)
    {
        var options = new OutreachOptions();
        var messages = new OutreachMessageRepository(context);
        var suppression = new SuppressionService(new SuppressionRepository(context), messages, new AuditEntryRepository(context));
        var eligibility = new EligibilityService(new ProspectRepository(context), new ProspectEligibilityRepository(context), suppression, options);
        var checks = new ApprovalCheckService(new ProspectRepository(context), new SenderAccountRepository(context),
            new OutreachProfileRepository(context), eligibility, options);
        var policies = new CompliancePolicyService(new CompliancePolicyRepository(context), new AuditEntryRepository(context), new OutreachMarketService(new OutreachMarketRepository(context)));
        return new FollowUpReviewService(messages, checks, policies, new OutcomeRepository(context), new AuditEntryRepository(context),
            new ProspectCampaignRepository(context), options);
    }

    private async Task<OutreachMessage> GetAsync(Setup setup, int id)
    {
        await using var context = _fixture.CreateContext();
        return (await new OutreachMessageRepository(context).GetByIdAsync(id, setup.BusinessId))!;
    }

    /// <summary>A pair whose first email was accepted 30 days ago, scheduled so the follow-up is Due for review.</summary>
    private async Task<int> InsertDueFollowUpAsync(Setup setup, string email)
    {
        var (_, followUp) = await InsertPairAsync(setup, email, acceptedAtUtc: DateTime.UtcNow.AddDays(-30));
        await using var context = _fixture.CreateContext();
        await new FollowUpScheduler(new OutreachMessageRepository(context)).RunAsync(setup.BusinessId, DateTime.UtcNow);
        Assert.Equal(FollowUpReviewState.DueForReview, (await GetAsync(setup, followUp)).FollowUpReviewState);
        return followUp;
    }

    private async Task<Setup> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Follow-up test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var context = _fixture.CreateContext();
        var profileId = await new OutreachProfileRepository(context).InsertAsync(new OutreachProfile
        {
            BusinessId = business,
            ProfileName = "Follow-up " + suffix,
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
            TimeZoneId = London,
            Signature = "John Smith"
        });
        var campaignId = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [OutreachProfileId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Follow-up {suffix}', 2, 2, {senderId}, {profileId}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        return new Setup(business, campaignId, senderId, profileId);
    }

    /// <summary>
    /// An eligible, verified prospect with a first email and a Not due follow-up. When
    /// <paramref name="acceptedAtUtc"/> is set the first email goes through the normal transitions
    /// to Accepted at that time, with a stored Message-ID.
    /// </summary>
    private async Task<(int Initial, int FollowUp)> InsertPairAsync(Setup setup, string email, DateTime? acceptedAtUtc)
    {
        var prospectId = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({setup.BusinessId}, {setup.CampaignId}, N'Prospect {email}', N'{email}', N'{email}', N'https://source.example/about', 3);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await using var context = _fixture.CreateContext();
        var eligibility = new ProspectEligibilityRepository(context);
        await eligibility.UpsertImportFieldsAsync(setup.BusinessId, prospectId, "limited company", "https://registry.example/company");
        Assert.True(await eligibility.SetVerifiedAsync(setup.BusinessId, prospectId, UserId, "https://source.example/contact"));

        var messages = new OutreachMessageRepository(context);
        OutreachMessage NewMessage(byte sequence, string subject, string body) => new()
        {
            BusinessId = setup.BusinessId,
            ProspectCampaignId = setup.CampaignId,
            ProspectId = prospectId,
            MessageSequence = sequence,
            SenderAccountId = setup.SenderId,
            OutreachProfileId = setup.ProfileId,
            RecipientAddress = email,
            Subject = subject,
            Body = body,
            OptOutToken = OptOutTokenGenerator.NewToken(),
            FollowUpReviewState = sequence == 2 ? FollowUpReviewState.NotDue : null
        };

        var initial = await messages.InsertAsync(NewMessage(1, FirstSubject, FirstBody));
        var followUp = await messages.InsertAsync(NewMessage(2, FollowUpSubject, FollowUpBody));

        if (acceptedAtUtc.HasValue)
        {
            Assert.True(await messages.ApproveAsync(initial, setup.BusinessId, OutreachTextRules.ComputeContentHash(FirstSubject, FirstBody),
                UserId, ApprovalKind.Manual, null, null));
            Assert.True(await messages.PromoteToQueuedAsync(initial, setup.BusinessId, DateTime.UtcNow.AddSeconds(-1)));
            Assert.True(await messages.ClaimAsync(initial, setup.BusinessId, DateTime.UtcNow, null, false));
            Assert.True(await messages.MarkAcceptedAsync(initial, setup.BusinessId, acceptedAtUtc.Value, $"<{Guid.NewGuid():N}@pro.example>", "250 OK"));
        }

        return (initial, followUp);
    }
}
