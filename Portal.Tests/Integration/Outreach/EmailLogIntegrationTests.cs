using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 14.3: the Email log query against real SQL Server. Each test seeds its own two businesses,
/// so results never include other tests' rows. Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class EmailLogIntegrationTests
{
    private readonly OutreachSqlFixture _fixture;

    public EmailLogIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Page_ShowsOnlyTheBusiness_NewestFirst_WithNamesAndTestMailboxCount()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync(isDryRun: true);
        var (other, otherCampaign, otherSender) = await SeedAsync(isDryRun: false);
        await _fixture.ScalarAsync($"INSERT INTO [outreach].[CampaignTestMailbox] ([BusinessId], [ProspectCampaignId], [EmailAddress]) VALUES ({business}, {campaign}, N'a@test.example'), ({business}, {campaign}, N'b@test.example'); SELECT 1;");

        var older = await InsertMessageAsync(business, campaign, sender, "Older Ltd", "info@older.example", isDryRun: true);
        var newer = await InsertMessageAsync(business, campaign, sender, "Newer Ltd", "info@newer.example", isDryRun: true);
        await _fixture.ScalarAsync($"UPDATE [outreach].[OutreachMessage] SET [UpdatedAtUtc] = DATEADD(HOUR, -2, GETUTCDATE()) WHERE [Id] = {older}; SELECT 1;");
        await InsertMessageAsync(other, otherCampaign, otherSender, "Other Ltd", "info@other.example", isDryRun: false);

        await using var context = _fixture.CreateContext();
        var page = await new EmailLogRepository(context).GetPageAsync(business, new EmailLogFilter(), 1, 15);

        Assert.Equal(2, page.TotalCount);
        Assert.Equal(new[] { newer, older }, page.Rows.Select(row => row.MessageId));
        Assert.Equal("Newer Ltd", page.Rows[0].ProspectName);
        Assert.Equal("Log campaign", page.Rows[0].CampaignName);
        Assert.Equal("Europe/London", page.Rows[0].SenderTimeZoneId);
        Assert.Equal(2, page.Rows[0].TestMailboxCount);
        Assert.True(page.Rows[0].IsDryRun);
    }

    [SkippableFact]
    public async Task Filters_StatusTypeSearchAndPaging_AreApplied()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync(isDryRun: false);
        var draft = await InsertMessageAsync(business, campaign, sender, "Draft_Co 100%", "hello@draft.example", isDryRun: false);
        var approved = await InsertMessageAsync(business, campaign, sender, "Approved Co", "hello@approved.example", isDryRun: false);
        await using (var approveContext = _fixture.CreateContext())
        {
            var messages = new OutreachMessageRepository(approveContext);
            var message = await messages.GetByIdAsync(approved, business);
            Assert.True(await messages.ApproveAsync(approved, business, OutreachTextRules.ComputeContentHash(message!.Subject, message.Body),
                "user-1", ApprovalKind.Manual, null, null));
        }

        await using var context = _fixture.CreateContext();
        var log = new EmailLogRepository(context);

        var waiting = await log.GetPageAsync(business, new EmailLogFilter { Status = EmailLogStatusGroup.Waiting }, 1, 15);
        Assert.Equal(approved, Assert.Single(waiting.Rows).MessageId);

        // LIKE wildcards in the search are literal: "_" and "%" do not match other rows.
        var literal = await log.GetPageAsync(business, new EmailLogFilter { Search = "Draft_Co 100%" }, 1, 15);
        Assert.Equal(draft, Assert.Single(literal.Rows).MessageId);
        Assert.Empty((await log.GetPageAsync(business, new EmailLogFilter { Search = "_pproved" }, 1, 15)).Rows);
        Assert.Single((await log.GetPageAsync(business, new EmailLogFilter { Search = "approved.example" }, 1, 15)).Rows);

        Assert.Empty((await log.GetPageAsync(business, new EmailLogFilter { IsDryRun = true }, 1, 15)).Rows);
        Assert.Empty((await log.GetPageAsync(business, new EmailLogFilter { FromDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2)) }, 1, 15)).Rows);

        var secondPage = await log.GetPageAsync(business, new EmailLogFilter(), 2, 1);
        Assert.Equal(2, secondPage.TotalCount);
        Assert.Single(secondPage.Rows);

        var (waitingCount, problems) = await log.GetOpenCountsAsync(business);
        Assert.Equal(1, waitingCount);
        Assert.Equal(0, problems);
    }

    // ------------------------------------------------------------------ setup

    private async Task<(int Business, int Campaign, int Sender)> SeedAsync(bool isDryRun)
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Log test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));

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
            DisplayName = "Sender",
            DailyCap = 5,
            SendDaysMask = 31,
            SendWindowStartLocal = new TimeOnly(9, 0),
            SendWindowEndLocal = new TimeOnly(16, 0),
            TimeZoneId = "Europe/London",
            Signature = "Sender"
        });

        var campaign = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign] ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Log campaign', 2, 2, {sender}, 'UK', {(isDryRun ? 1 : 0)});
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        return (business, campaign, sender);
    }

    private async Task<int> InsertMessageAsync(int business, int campaign, int sender, string prospectName, string email, bool isDryRun)
    {
        var prospect = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({business}, {campaign}, N'{prospectName.Replace("'", "''")}', N'{email}', N'{email}', N'https://source.example', 2);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await using var context = _fixture.CreateContext();
        return await new OutreachMessageRepository(context).InsertAsync(new OutreachMessage
        {
            BusinessId = business,
            ProspectCampaignId = campaign,
            ProspectId = prospect,
            MessageSequence = 1,
            SenderAccountId = sender,
            IsDryRun = isDryRun,
            RecipientAddress = email,
            Subject = "Subject for " + prospectName,
            Body = "Hello",
            OptOutToken = OptOutTokenGenerator.NewToken()
        });
    }
}
