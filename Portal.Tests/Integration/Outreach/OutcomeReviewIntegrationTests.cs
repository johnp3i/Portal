using Moq;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Notification;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Notifications;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 27.4 against real SQL Server: reviewing automatic outcomes (R34.19 to R34.24). Confirm and Reject are limited to
/// a Super Admin, the founder and designated reviewers; a reject needs a reason and removes exactly the suppression
/// the outcome created; the list has 15 rows per page; new outcomes go out in one digest at most an hour; an outcome
/// that waits longer than the escalation period gets a reminder and an administrator alert; nothing is marked as
/// announced while there is nobody to tell. Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class OutcomeReviewIntegrationTests
{
    private const string FounderId = "founder-review";
    private const string OperatorId = "operator-review";
    private const string ReviewerId = "reviewer-review";

    private readonly OutreachSqlFixture _fixture;

    public OutcomeReviewIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------ confirm and reject

    [SkippableFact]
    public async Task Reject_NeedsAReason_RemovesOnlyTheSuppressionTheOutcomeCreated_AndIsAudited()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var (outcome, _) = await world.InsertPendingAsync("gone@review-test.example", withSuppression: true);
        var (other, _) = await world.InsertPendingAsync("other@review-test.example", withSuppression: true);

        var noReason = await world.Service.RejectAsync(world.Business, outcome, "  ", FounderId, isSuperAdmin: false);
        Assert.False(noReason.Success);
        Assert.Equal(1, await world.SuppressionCountAsync("gone@review-test.example"));

        var result = await world.Service.RejectAsync(world.Business, outcome, "The address is fine, it was a mailbox glitch", FounderId, isSuperAdmin: false);

        Assert.True(result.Success, result.Message);
        Assert.Equal((byte)OutcomeReviewStatus.Rejected, await world.ReviewStatusAsync(outcome));
        Assert.Equal(0, await world.SuppressionCountAsync("gone@review-test.example"));
        Assert.Equal(1, await world.SuppressionCountAsync("other@review-test.example"));
        Assert.Equal((byte)OutcomeReviewStatus.Pending, await world.ReviewStatusAsync(other));
        Assert.Equal(FounderId, await _fixture.ScalarAsync($"SELECT [ReviewedByUserId] FROM [outreach].[OutcomeRecord] WHERE [Id] = {outcome}"));
        Assert.Contains("mailbox glitch", Convert.ToString(await _fixture.ScalarAsync($"SELECT [ReviewReason] FROM [outreach].[OutcomeRecord] WHERE [Id] = {outcome}")));
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [BusinessId] = {world.Business} AND [EntityType] = N'OutcomeReview' AND [EntityId] = {outcome} AND [ActionType] = N'Rejected'")));
    }

    [SkippableFact]
    public async Task Confirm_KeepsTheOutcome_AndLeavesTheList_ExactlyOnce()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var (outcome, _) = await world.InsertPendingAsync("keep@review-test.example", withSuppression: true);

        var first = await world.Service.ConfirmAsync(world.Business, outcome, FounderId, isSuperAdmin: false);
        var second = await world.Service.ConfirmAsync(world.Business, outcome, FounderId, isSuperAdmin: false);

        Assert.True(first.Success, first.Message);
        Assert.False(second.Success);
        Assert.Equal((byte)OutcomeReviewStatus.Confirmed, await world.ReviewStatusAsync(outcome));
        Assert.Equal(1, await world.SuppressionCountAsync("keep@review-test.example"));
        Assert.Equal(0, (await world.Service.GetPendingPageAsync(world.Business, 1)).Total);
    }

    [SkippableFact]
    public async Task OnlyASuperAdmin_TheFounder_OrADesignatedReviewer_MayReview()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var (outcome, _) = await world.InsertPendingAsync("who@review-test.example");

        var stranger = await world.Service.ConfirmAsync(world.Business, outcome, OperatorId, isSuperAdmin: false);
        Assert.False(stranger.Success);
        Assert.Equal((byte)OutcomeReviewStatus.Pending, await world.ReviewStatusAsync(outcome));

        Assert.True((await world.Service.SaveReviewersAsync(world.Business, new[] { ReviewerId }, FounderId, isSuperAdmin: false)).Success);
        Assert.True(await world.Service.CanReviewAsync(world.Business, ReviewerId, isSuperAdmin: false));
        Assert.True(await world.Service.CanReviewAsync(world.Business, FounderId, isSuperAdmin: false));
        Assert.True(await world.Service.CanReviewAsync(world.Business, OperatorId, isSuperAdmin: true));
        Assert.False(await world.Service.CanReviewAsync(world.Business, OperatorId, isSuperAdmin: false));
        Assert.False(await world.Service.CanReviewAsync(world.Business, string.Empty, isSuperAdmin: false));

        var byReviewer = await world.Service.RejectAsync(world.Business, outcome, "Not a bounce", ReviewerId, isSuperAdmin: false);
        Assert.True(byReviewer.Success, byReviewer.Message);
    }

    [SkippableFact]
    public async Task AnOutcomeOfAnotherBusiness_CannotBeReviewed()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        using var other = await WorldAsync();
        var (outcome, _) = await other.InsertPendingAsync("theirs@review-test.example");

        var result = await world.Service.ConfirmAsync(world.Business, outcome, FounderId, isSuperAdmin: false);

        Assert.False(result.Success);
        Assert.Equal((byte)OutcomeReviewStatus.Pending, await other.ReviewStatusAsync(outcome));
    }

    [SkippableFact]
    public async Task OnlyASuperAdminOrTheFounder_MayDesignateReviewers_AndTheListIsReplaced()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();

        Assert.False((await world.Service.SaveReviewersAsync(world.Business, new[] { ReviewerId }, OperatorId, isSuperAdmin: false)).Success);
        Assert.True((await world.Service.SaveReviewersAsync(world.Business, new[] { "a", "b", "a" }, FounderId, isSuperAdmin: false)).Success);
        Assert.Equal(new[] { "a", "b" }, (await world.Service.GetReviewersAsync(world.Business)).Select(r => r.UserId));

        Assert.True((await world.Service.SaveReviewersAsync(world.Business, new[] { "c" }, OperatorId, isSuperAdmin: true)).Success);
        Assert.Equal(new[] { "c" }, (await world.Service.GetReviewersAsync(world.Business)).Select(r => r.UserId));

        var tooMany = Enumerable.Range(0, OutcomeReviewService.MaxReviewers + 1).Select(i => "u" + i).ToList();
        Assert.False((await world.Service.SaveReviewersAsync(world.Business, tooMany, FounderId, isSuperAdmin: false)).Success);
    }

    [SkippableFact]
    public async Task TheList_Has15RowsPerPage_OldestFirst_AndCountsOnlyPending()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var ids = new List<int>();
        for (var i = 0; i < 17; i++)
            ids.Add((await world.InsertPendingAsync($"p{i}@review-page.example")).Outcome);
        Assert.True((await world.Service.ConfirmAsync(world.Business, ids[16], FounderId, false)).Success);

        var first = await world.Service.GetPendingPageAsync(world.Business, 1);
        var second = await world.Service.GetPendingPageAsync(world.Business, 2);
        var beyond = await world.Service.GetPendingPageAsync(world.Business, 99);

        Assert.Equal(16, first.Total);
        Assert.Equal(15, first.Rows.Count);
        Assert.Single(second.Rows);
        Assert.Equal(2, first.TotalPages);
        Assert.Equal(2, beyond.Page);
        Assert.Equal(ids[0], first.Rows[0].OutcomeId);
        Assert.Equal(16, await world.Service.CountPendingAsync(world.Business));
    }

    [SkippableFact]
    public async Task ThePendingRow_ShowsTheEvidence_AndWhetherTheAddressIsSuppressed()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var (outcome, _) = await world.InsertPendingAsync("evidence@review-test.example", withSuppression: true);

        var row = Assert.Single((await world.Service.GetPendingPageAsync(world.Business, 1)).Rows);

        Assert.Equal(outcome, row.OutcomeId);
        Assert.Equal(OutcomeType.HardBounce, row.Type);
        Assert.True(row.IsSuppressed);
        Assert.Equal("evidence@review-test.example", row.ProspectEmail);
    }

    // ------------------------------------------------------------------ digest and reminder

    [SkippableFact]
    public async Task NewOutcomes_GoOutInOneDigest_ToTheRecipientsAndTheReviewers_AtMostOncePerHour()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        Assert.True((await world.Service.SaveReviewersAsync(world.Business, new[] { ReviewerId }, FounderId, false)).Success);
        world.ReviewerEmail = $"reviewer{world.Suffix}@review-test.example";
        await world.InsertPendingAsync("one@review-test.example");
        await world.InsertPendingAsync("two@review-test.example");

        var first = await world.Notifier.RunAsync(DateTime.UtcNow);

        Assert.Equal(1, first.DigestsSent);
        var digest = Assert.Single(world.Digests);
        Assert.Contains(world.OwnerEmail, digest.Recipients);
        Assert.Contains(world.ReviewerEmail, digest.Recipients);
        Assert.Contains("2 new automatic outcome", digest.Subject);
        Assert.Contains("Prospect one@review-test.example", digest.Body);
        Assert.Contains("Prospect two@review-test.example", digest.Body);
        Assert.DoesNotContain("diagnostic", digest.Body, StringComparison.OrdinalIgnoreCase);

        // A third one arrives within the hour: nothing more is sent.
        await world.InsertPendingAsync("three@review-test.example");
        var second = await world.Notifier.RunAsync(DateTime.UtcNow);
        Assert.Equal(0, second.DigestsSent);
        Assert.Single(world.Digests);

        // After the hour the new one goes out, and only the new one.
        await world.BackdateDigestAsync(TimeSpan.FromMinutes(61));
        var third = await world.Notifier.RunAsync(DateTime.UtcNow);
        Assert.Equal(1, third.DigestsSent);
        Assert.Equal(2, world.Digests.Count);
        Assert.Contains("1 new automatic outcome", world.Digests[1].Subject);
    }

    [SkippableFact]
    public async Task AnOutcomeStillPendingAfterTheEscalationPeriod_GetsAReminder_AndAnAdministratorAlert()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var (outcome, _) = await world.InsertPendingAsync("late@review-test.example");
        await world.Notifier.RunAsync(DateTime.UtcNow);
        Assert.Single(world.Digests);
        world.Alert.Verify(a => a.RaiseAsync(It.Is<string>(k => k == $"outcome-overdue:{world.Business}"), It.IsAny<string>(), world.Business), Times.Never);

        // Announced 25 hours ago and still waiting.
        await _fixture.ScalarAsync($"UPDATE [outreach].[OutcomeRecord] SET [LastReminderAtUtc] = DATEADD(HOUR, -25, GETUTCDATE()) WHERE [Id] = {outcome}; SELECT 1;");
        var summary = await world.Notifier.RunAsync(DateTime.UtcNow);

        Assert.Equal(1, summary.RemindersSent);
        Assert.Equal(2, world.Digests.Count);
        Assert.StartsWith("Reminder", world.Digests[1].Subject);
        world.Alert.Verify(a => a.RaiseAsync(It.Is<string>(k => k == $"outcome-overdue:{world.Business}"), It.IsAny<string>(), world.Business), Times.Once);

        // The reminder restarts the clock: no second one right away.
        Assert.Equal(0, (await world.Notifier.RunAsync(DateTime.UtcNow)).RemindersSent);
    }

    [SkippableFact]
    public async Task ConfirmedOrRejectedOutcomes_AreNeverAnnounced()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        var (outcome, _) = await world.InsertPendingAsync("done@review-test.example");
        Assert.True((await world.Service.ConfirmAsync(world.Business, outcome, FounderId, false)).Success);

        var summary = await world.Notifier.RunAsync(DateTime.UtcNow);

        Assert.Equal(0, summary.DigestsSent);
        Assert.Empty(world.Digests);
    }

    [SkippableFact]
    public async Task WithNobodyToTell_NothingIsMarkedAnnounced_AndAnAlertIsRaised()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync(hasRecipients: false);
        var (outcome, _) = await world.InsertPendingAsync("lonely@review-test.example");

        var summary = await world.Notifier.RunAsync(DateTime.UtcNow);

        Assert.Equal(0, summary.DigestsSent);
        Assert.Empty(world.Digests);
        var announced = await _fixture.ScalarAsync($"SELECT [LastReminderAtUtc] FROM [outreach].[OutcomeRecord] WHERE [Id] = {outcome}");
        Assert.True(announced == null || announced is DBNull);
        world.Alert.Verify(a => a.RaiseAsync(It.Is<string>(k => k == $"outcome-recipients:{world.Business}"), It.IsAny<string>(), world.Business), Times.AtLeastOnce);

        // Once there is somebody, the same outcome is announced.
        world.HasRecipients = true;
        Assert.Equal(1, (await world.Notifier.RunAsync(DateTime.UtcNow)).DigestsSent);
    }

    [SkippableFact]
    public async Task TheNavigationCount_IsThePendingNumber_OfTheBusiness()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var world = await WorldAsync();
        await world.InsertPendingAsync("n1@review-test.example");
        await world.InsertPendingAsync("n2@review-test.example");

        await using var context = _fixture.CreateContext();
        var counts = await new OutreachNavigationService(new OutreachMessageRepository(context), new OutcomeRepository(context)).GetCountsAsync(world.Business);

        Assert.Equal(2, counts.PendingOutcomeReviews);
    }

    // ------------------------------------------------------------------ the world of one test

    private async Task<World> WorldAsync(bool hasRecipients = true)
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Outcome review test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var context = _fixture.CreateContext();
        var sender = await new SenderAccountRepository(context).InsertAsync(new SenderAccount
        {
            BusinessId = business,
            Host = "mail.own.example",
            Port = 465,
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
        var campaign = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Review test campaign', 2, 2, {sender}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        return new World(_fixture, context, business, campaign, suffix, hasRecipients);
    }

    private sealed record Digest(IReadOnlyCollection<string> Recipients, string Subject, string Body);

    private sealed class World : IDisposable
    {
        private readonly OutreachSqlFixture _fixture;
        private readonly PortalDbContext _context;
        private readonly OutcomeRepository _outcomes;

        public World(OutreachSqlFixture fixture, PortalDbContext context, int business, int campaign, string suffix, bool hasRecipients)
        {
            _fixture = fixture;
            _context = context;
            Business = business;
            Campaign = campaign;
            Suffix = suffix;
            HasRecipients = hasRecipients;
            OwnerEmail = $"owner{suffix}@review-test.example";
            _outcomes = new OutcomeRepository(context);

            var options = new OutreachOptions { FounderUserId = FounderId, OutcomeDigestMinutes = 60, OutcomeEscalationHours = 24 };
            var reviewers = new OutcomeReviewerRepository(context);
            var audit = new AuditEntryRepository(context);
            Service = new OutcomeReviewService(_outcomes, reviewers, new SuppressionRepository(context), audit, new OutreachTransaction(context), options);

            var recipients = new Mock<IDigestRecipientResolver>();
            recipients.Setup(r => r.ResolveAsync(It.IsAny<int>(), It.IsAny<BusinessAssistantSetting?>()))
                .ReturnsAsync((int id, BusinessAssistantSetting? _) =>
                    id == Business && HasRecipients ? new DigestRecipients { PrimaryEmail = OwnerEmail } : null);

            var emails = new Mock<IPortalUserEmailResolver>();
            emails.Setup(e => e.ResolveByUserIdAsync(ReviewerId)).ReturnsAsync(() => ReviewerEmail);

            Alert.Setup(a => a.SendDigestAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<string>()))
                .Callback((IReadOnlyCollection<string> to, string subject, string body) =>
                {
                    // Other businesses of the shared test database have no recipients here, so only this one is ever sent.
                    Digests.Add(new Digest(to, subject, body));
                })
                .Returns(Task.CompletedTask);

            Notifier = new OutcomeReviewNotifier(_outcomes, reviewers, audit, new BusinessEnhancedModuleRepository(context),
                recipients.Object, emails.Object, Alert.Object, options);
        }

        public int Business { get; }
        public int Campaign { get; }
        public string Suffix { get; }
        public string OwnerEmail { get; }
        public string? ReviewerEmail { get; set; }
        public bool HasRecipients { get; set; }
        public OutcomeReviewService Service { get; }
        public OutcomeReviewNotifier Notifier { get; }
        public Mock<IOutreachAdminAlert> Alert { get; } = new();
        public List<Digest> Digests { get; } = new();

        public async Task<(int Outcome, int Prospect)> InsertPendingAsync(string email, bool withSuppression = false)
        {
            var prospect = Convert.ToInt32(await _fixture.ScalarAsync($@"
                INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
                VALUES ({Business}, {Campaign}, N'Prospect {email}', N'{email}', N'{email}', N'https://source.example/about', 3);
                SELECT CAST(SCOPE_IDENTITY() AS INT);"));

            var outcome = await _outcomes.InsertAsync(new OutcomeRecord
            {
                BusinessId = Business,
                ProspectId = prospect,
                ProspectCampaignId = Campaign,
                OutcomeType = OutcomeType.HardBounce,
                Note = "Recorded automatically from the reply mailbox: 5.1.1",
                RecordedByUserId = null,
                IsAutoRecorded = true,
                ReviewStatus = OutcomeReviewStatus.Pending
            });

            if (withSuppression)
                await _fixture.ScalarAsync($@"
                    INSERT INTO [outreach].[Suppression]
                        ([BusinessId], [SuppressionKeyTypeId], [KeyValue], [Reason], [SuppressionSourceTypeId], [OutcomeRecordId], [CreatedByUserId])
                    VALUES ({Business}, {(byte)SuppressionKeyType.Address}, N'{email}', N'Hard bounce', {(byte)SuppressionSource.HardBounce}, {outcome}, N'system:inbox-reader');
                    SELECT 1;");

            return (outcome, prospect);
        }

        public async Task<int> SuppressionCountAsync(string email) =>
            Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[Suppression] WHERE [BusinessId] = {Business} AND [KeyValue] = N'{email}'"));

        public async Task<byte> ReviewStatusAsync(int outcome) =>
            Convert.ToByte(await _fixture.ScalarAsync($"SELECT [OutcomeReviewStatusTypeId] FROM [outreach].[OutcomeRecord] WHERE [Id] = {outcome}"));

        /// <summary>Moves the last digest of this business back in time, so the hourly throttle can be tested without waiting.</summary>
        public Task BackdateDigestAsync(TimeSpan by) => _fixture.ScalarAsync($@"
            UPDATE [outreach].[AuditEntry] SET [CreatedAtUtc] = DATEADD(MINUTE, -{(int)by.TotalMinutes}, [CreatedAtUtc])
            WHERE [BusinessId] = {Business} AND [EntityType] = N'OutcomeReview' AND [ActionType] = N'DigestSent'; SELECT 1;");

        public void Dispose() => _context.Dispose();
    }
}
