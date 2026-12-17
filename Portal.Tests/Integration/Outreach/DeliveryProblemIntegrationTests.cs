using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 18.1 against real SQL Server: the Delivery problems list (Failed and Unknown only, the
/// status, campaign and reason filters, "unclassified", the last send attempt, other businesses
/// never shown) and the action each row offers. Every test seeds its own business and rules.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class DeliveryProblemIntegrationTests
{
    private const byte Failed = 6, Unknown = 7, Accepted = 5, Draft = 1;

    private readonly OutreachSqlFixture _fixture;

    public DeliveryProblemIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task List_ShowsOnlyFailedAndUnknown_WithTheLastAttemptAndTheRule()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var temporary = await InsertRuleAsync("Mailbox full " + suffix, DeliveryFailureClass.Temporary, retryCount: 1);
        var (business, campaign, sender) = await SeedAsync("Events");

        var full = await InsertMessageAsync(business, campaign, sender, "full@one.example", Failed, temporary);
        await InsertAttemptAsync(full, 1, DateTime.UtcNow.AddHours(-3), 452, "4.2.2", "first reply", isUnclassified: false, temporary);
        await InsertAttemptAsync(full, 2, DateTime.UtcNow.AddHours(-1), 452, "4.2.2", "Mailbox over quota", isUnclassified: false, temporary);
        await InsertMessageAsync(business, campaign, sender, "lost@two.example", Unknown, null);
        await InsertMessageAsync(business, campaign, sender, "fine@three.example", Accepted, null);
        await InsertMessageAsync(business, campaign, sender, "draft@four.example", Draft, null);

        // Another business's failure never shows.
        var (otherBusiness, otherCampaign, otherSender) = await SeedAsync("Other");
        await InsertMessageAsync(otherBusiness, otherCampaign, otherSender, "full@other.example", Failed, temporary);

        await using var context = _fixture.CreateContext();
        var page = await Service(context).GetPageAsync(business, new DeliveryProblemFilter(), 1);

        Assert.Equal(2, page.TotalCount);
        Assert.Equal(1, page.FailedCount);
        Assert.Equal(1, page.UnknownCount);
        Assert.Contains(page.Rules, rule => rule.Id == temporary);
        Assert.Contains(page.Campaigns, option => option.Id == campaign);

        var row = Assert.Single(page.Rows, candidate => candidate.RecipientAddress == "full@one.example");
        Assert.Equal(OutreachMessageStatus.Failed, row.Status);
        Assert.Equal(temporary, row.RuleId);
        Assert.Equal(DeliveryFailureClass.Temporary, row.RuleClass);
        Assert.Equal(452, row.ReplyCode);
        Assert.Equal("4.2.2", row.EnhancedCode);
        Assert.Equal("Mailbox over quota", row.ResponseText);   // the last attempt, not the first
        Assert.Equal("Events", row.CampaignName);
        Assert.Equal(DeliveryProblemAction.Retry, DeliveryProblemService.ActionFor(row));

        var unknown = Assert.Single(page.Rows, candidate => candidate.RecipientAddress == "lost@two.example");
        Assert.Equal(DeliveryProblemAction.Reconcile, DeliveryProblemService.ActionFor(unknown));
        Assert.Null(unknown.ResponseText);
    }

    [SkippableFact]
    public async Task Filters_NarrowByStatusCampaignReasonAndUnclassified()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var badAddress = await InsertRuleAsync("Address does not exist " + suffix, DeliveryFailureClass.PermanentRecipient, retryCount: 0);
        var policy = await InsertRuleAsync("Policy refusal " + suffix, DeliveryFailureClass.PermanentPolicy, retryCount: 0);
        var (business, campaign, sender) = await SeedAsync("First");
        var second = await InsertCampaignAsync(business, sender, "Second");

        var bounced = await InsertMessageAsync(business, campaign, sender, "old@bounce.example", Failed, badAddress);
        await InsertAttemptAsync(bounced, 1, DateTime.UtcNow, 550, "5.1.1", "User unknown", isUnclassified: false, badAddress);
        await InsertMessageAsync(business, second, sender, "office@policy.example", Failed, policy);
        var unclassified = await InsertMessageAsync(business, second, sender, "team@norule.example", Failed, null);
        await InsertAttemptAsync(unclassified, 1, DateTime.UtcNow, 553, null, "Sender address rejected", isUnclassified: true, null);
        await InsertMessageAsync(business, campaign, sender, "lost@unknown.example", Unknown, null);

        await using var context = _fixture.CreateContext();
        var service = Service(context);

        Assert.Equal(4, (await service.GetPageAsync(business, new DeliveryProblemFilter(), 1)).TotalCount);
        Assert.Equal(3, (await service.GetPageAsync(business, new DeliveryProblemFilter { Status = OutreachMessageStatus.Failed }, 1)).TotalCount);
        Assert.Single((await service.GetPageAsync(business, new DeliveryProblemFilter { Status = OutreachMessageStatus.Unknown }, 1)).Rows);
        Assert.Equal(2, (await service.GetPageAsync(business, new DeliveryProblemFilter { CampaignId = second }, 1)).TotalCount);

        var bounce = Assert.Single((await service.GetPageAsync(business, new DeliveryProblemFilter { Reason = "Address does not exist " + suffix }, 1)).Rows);
        Assert.Equal("old@bounce.example", bounce.RecipientAddress);
        Assert.Equal(DeliveryProblemAction.CorrectAddress, DeliveryProblemService.ActionFor(bounce));

        // "Unclassified" is a Failed email with no rule; the Unknown one is not part of it.
        var noRule = Assert.Single((await service.GetPageAsync(business,
            new DeliveryProblemFilter { Reason = DeliveryProblemRepository.UnclassifiedReason }, 1)).Rows);
        Assert.Equal("team@norule.example", noRule.RecipientAddress);
        Assert.True(noRule.IsUnclassified);
        Assert.Equal(DeliveryProblemAction.NoRule, DeliveryProblemService.ActionFor(noRule));

        var paused = Assert.Single((await service.GetPageAsync(business, new DeliveryProblemFilter { Reason = "Policy refusal " + suffix }, 1)).Rows);
        Assert.Equal(DeliveryProblemAction.SenderPaused, DeliveryProblemService.ActionFor(paused));
    }

    [SkippableFact]
    public async Task ConfirmedNotSent_IsOfferedRetry_AndPagingClampsToTheLastPage()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync("Paging");
        var reconciled = await InsertMessageAsync(business, campaign, sender, "checked@notsent.example", Failed, null);
        await _fixture.ScalarAsync($"UPDATE [outreach].[OutreachMessage] SET [UnknownResolutionTypeId] = 2 WHERE [Id] = {reconciled}");
        for (var index = 0; index < DeliveryProblemRepository.DefaultPageSize; index++)
            await InsertMessageAsync(business, campaign, sender, $"p{index}@paging.example", Unknown, null);

        await using var context = _fixture.CreateContext();
        var service = Service(context);

        var lastPage = await service.GetPageAsync(business, new DeliveryProblemFilter(), 99);
        Assert.Equal(DeliveryProblemRepository.DefaultPageSize + 1, lastPage.TotalCount);
        Assert.Equal(2, lastPage.Page);
        Assert.Single(lastPage.Rows);

        var row = Assert.Single((await service.GetPageAsync(business, new DeliveryProblemFilter { Status = OutreachMessageStatus.Failed }, 1)).Rows);
        Assert.Equal(UnknownResolution.ConfirmedNotSent, row.UnknownResolution);
        Assert.Equal(DeliveryProblemAction.Retry, DeliveryProblemService.ActionFor(row));
    }

    // ------------------------------------------------------------------ setup

    private static DeliveryProblemService Service(Portal.Infrastructure.Data.PortalDbContext context) =>
        new(new DeliveryProblemRepository(context), new DeliveryFailureRuleRepository(context));

    private async Task<int> InsertRuleAsync(string reasonName, DeliveryFailureClass failureClass, int retryCount) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[DeliveryFailureRule]
                ([ReasonName], [ResponseTextPattern], [DeliveryFailureClassTypeId], [RetryCount], [InitialBackoffSeconds], [IsActive])
            VALUES (N'{reasonName}', N'never-matches-{Guid.NewGuid():N}', {(byte)failureClass}, {retryCount}, {(retryCount > 0 ? 60 : 0)}, 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    private async Task<(int Business, int Campaign, int Sender)> SeedAsync(string campaignName)
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Delivery test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        var suffix = Guid.NewGuid().ToString("N")[..8];
        await using var context = _fixture.CreateContext();
        var sender = await new SenderAccountRepository(context).InsertAsync(new SenderAccount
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

        return (business, await InsertCampaignAsync(business, sender, campaignName), sender);
    }

    private async Task<int> InsertCampaignAsync(int business, int sender, string name) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'{name}', 2, 2, {sender}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    /// <summary>A prospect and its message, put straight into <paramref name="status"/>; the list only reads.</summary>
    private async Task<int> InsertMessageAsync(int business, int campaign, int sender, string email, byte status, int? ruleId)
    {
        var prospect = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({business}, {campaign}, N'Prospect {email}', N'{email}', N'{email}', N'https://source.example/about', 2);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        var rule = ruleId.HasValue ? ruleId.Value.ToString() : "NULL";
        return Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[OutreachMessage]
                ([BusinessId], [ProspectCampaignId], [ProspectId], [MessageSequence], [SenderAccountId], [RecipientAddress], [Subject], [Body],
                 [OutreachMessageStatusTypeId], [LastDeliveryFailureRuleId], [OptOutToken], [UpdatedAtUtc])
            VALUES ({business}, {campaign}, {prospect}, 1, {sender}, N'{email}', N'Speaker coordination', N'Hello',
                    {status}, {rule}, '{OptOutTokenGenerator.NewToken()}', GETUTCDATE());
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
    }

    private async Task InsertAttemptAsync(int message, int attemptNumber, DateTime atUtc, int? replyCode, string? enhancedCode,
        string responseText, bool isUnclassified, int? ruleId)
    {
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[SendAttempt]
                ([OutreachMessageId], [AttemptNumber], [AttemptedAtUtc], [SendStepTypeId], [SmtpReplyCode], [EnhancedStatusCode], [ResponseText],
                 [DeliveryFailureRuleId], [IsUnclassified], [SendDecisionTypeId])
            VALUES ({message}, {attemptNumber}, '{atUtc.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}', 4, {(replyCode?.ToString() ?? "NULL")},
                    {(enhancedCode == null ? "NULL" : $"'{enhancedCode}'")}, N'{responseText}', {(ruleId?.ToString() ?? "NULL")},
                    {(isUnclassified ? 1 : 0)}, 3);
            UPDATE [outreach].[OutreachMessage] SET [AttemptCount] = {attemptNumber} WHERE [Id] = {message};");
    }
}
