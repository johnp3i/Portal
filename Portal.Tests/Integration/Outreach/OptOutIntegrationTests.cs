using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 12.2 against real SQL Server: the public opt-out (R20, R23.8). Opening the page records
/// nothing; a confirmation suppresses the address (and the domain when asked, never a free webmail
/// domain), cancels the unsent messages it blocks, notes each affected prospect, and is idempotent;
/// a dry-run token writes nothing; malformed and unknown tokens get the same neutral result.
/// Every test seeds its own business, so nothing leaks between tests.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class OptOutIntegrationTests
{
    private const string AdminUserId = "super-admin-optout";
    private const byte Draft = 1, Approved = 2, Queued = 3, Sending = 4, Cancelled = 8;

    private readonly OutreachSqlFixture _fixture;

    public OptOutIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Get_RecordsNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var (message, token, _) = await InsertMessageAsync(business, campaign, sender, "events@open.example", Queued);

        await using var context = _fixture.CreateContext();
        var page = await Service(context).GetPageAsync(token);

        Assert.True(page.IsValid);
        Assert.False(page.IsDryRun);
        Assert.Equal(0, await SuppressionCountAsync(business));
        Assert.Equal(Queued, await StatusAsync(message));
    }

    [SkippableFact]
    public async Task Confirm_SuppressesTheAddress_CancelsUnsent_AndNotesTheProspect_Once()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var (message, token, prospect) = await InsertMessageAsync(business, campaign, sender, "Events@Confirm.example", Queued);
        var (sending, _, _) = await InsertMessageAsync(business, campaign, sender, "events@confirm.example", Sending);
        var (other, _, _) = await InsertMessageAsync(business, campaign, sender, "sales@confirm.example", Approved);

        await using (var context = _fixture.CreateContext())
        {
            var result = await Service(context).ConfirmAsync(token, includeDomain: false, reason: "  Not relevant  ", DateTime.UtcNow);
            Assert.Equal(OptOutConfirmOutcome.Confirmed, result.Outcome);
            Assert.True(result.IsAddressCreated);
            Assert.False(result.IsDomainCreated);
        }

        Assert.Equal(1, await SuppressionCountAsync(business));
        Assert.Equal("Not relevant", await _fixture.ScalarAsync($@"
            SELECT [Reason] FROM [outreach].[Suppression]
            WHERE [BusinessId] = {business} AND [SuppressionKeyTypeId] = {(byte)SuppressionKeyType.Address} AND [KeyValue] = N'events@confirm.example'
              AND [SuppressionSourceTypeId] = {(byte)SuppressionSource.OptOutPage} AND [CreatedByUserId] IS NULL"));
        Assert.Equal(Cancelled, await StatusAsync(message));
        Assert.Equal(Sending, await StatusAsync(sending));   // R20.10: in flight, not touched
        Assert.Equal(Approved, await StatusAsync(other));    // another address at the domain
        Assert.Equal(1, await NoteCountAsync(prospect));

        // A repeated confirmation shows the same result and creates nothing new (R20.5).
        await using (var context = _fixture.CreateContext())
        {
            var again = await Service(context).ConfirmAsync(token, includeDomain: false, reason: null, DateTime.UtcNow);
            Assert.Equal(OptOutConfirmOutcome.Confirmed, again.Outcome);
            Assert.False(again.IsAddressCreated);
        }
        Assert.Equal(1, await SuppressionCountAsync(business));
        Assert.Equal(1, await NoteCountAsync(prospect));
    }

    [SkippableFact]
    public async Task Confirm_WithTheCompanyBox_AlsoSuppressesTheDomain_AndNotesEveryAffectedProspect()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var (message, token, prospect) = await InsertMessageAsync(business, campaign, sender, "info@company.example", Queued);
        var (colleague, _, colleagueProspect) = await InsertMessageAsync(business, campaign, sender, "sales@company.example", Draft);
        var (subdomain, _, _) = await InsertMessageAsync(business, campaign, sender, "info@uk.company.example", Approved);

        await using (var context = _fixture.CreateContext())
        {
            var result = await Service(context).ConfirmAsync(token, includeDomain: true, reason: null, DateTime.UtcNow);
            Assert.True(result.IsAddressCreated);
            Assert.True(result.IsDomainCreated);
            Assert.Equal(2, result.CancelledMessages);
        }

        Assert.Equal(2, await SuppressionCountAsync(business));
        Assert.Equal(Cancelled, await StatusAsync(message));
        Assert.Equal(Cancelled, await StatusAsync(colleague));
        Assert.Equal(Approved, await StatusAsync(subdomain));   // R21.3: exactly the domain, not its subdomains
        Assert.Equal(1, await NoteCountAsync(prospect));
        Assert.Equal(1, await NoteCountAsync(colleagueProspect));
    }

    [SkippableFact]
    public async Task Confirm_WithTheCompanyBox_NeverSuppressesAFreeWebmailDomain()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var (_, token, _) = await InsertMessageAsync(business, campaign, sender, "someone@gmail.com", Approved);

        await using var context = _fixture.CreateContext();
        var result = await Service(context).ConfirmAsync(token, includeDomain: true, reason: null, DateTime.UtcNow);

        Assert.True(result.IsAddressCreated);
        Assert.False(result.IsDomainCreated);
        Assert.Equal(1, await SuppressionCountAsync(business));
    }

    [SkippableFact]
    public async Task DryRunToken_ShowsTheNormalPages_AndWritesNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var (message, token, prospect) = await InsertMessageAsync(business, campaign, sender, "events@dryrun.example", Approved, isDryRun: true);

        await using var context = _fixture.CreateContext();
        var service = Service(context);
        var page = await service.GetPageAsync(token);
        var result = await service.ConfirmAsync(token, includeDomain: true, reason: "test", DateTime.UtcNow);

        Assert.True(page.IsValid);
        Assert.True(page.IsDryRun);
        Assert.Equal(OptOutConfirmOutcome.Confirmed, result.Outcome);
        Assert.Equal(0, await SuppressionCountAsync(business));
        Assert.Equal(Approved, await StatusAsync(message));
        Assert.Equal(0, await NoteCountAsync(prospect));
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("not a token with spaces and more than forty chars")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]   // well-formed, unknown
    public async Task InvalidTokens_AllGetTheSameNeutralResult_AndWriteNothing(string? token)
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var service = Service(context);
        var before = Convert.ToInt32(await _fixture.ScalarAsync("SELECT COUNT(*) FROM [outreach].[Suppression]"));

        Assert.Same(OptOutPageInfo.Invalid, await service.GetPageAsync(token));
        Assert.Same(OptOutConfirmResult.InvalidToken, await service.ConfirmAsync(token, includeDomain: true, reason: "x", DateTime.UtcNow));
        Assert.Equal(before, Convert.ToInt32(await _fixture.ScalarAsync("SELECT COUNT(*) FROM [outreach].[Suppression]")));
    }

    [SkippableFact]
    public async Task Confirm_ALongReason_IsTruncatedTo500Characters()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var (_, token, _) = await InsertMessageAsync(business, campaign, sender, "events@long.example", Approved);

        await using var context = _fixture.CreateContext();
        await Service(context).ConfirmAsync(token, includeDomain: false, reason: new string('r', 700), DateTime.UtcNow);

        Assert.Equal(500, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT LEN([Reason]) FROM [outreach].[Suppression] WHERE [BusinessId] = {business}")));
    }

    // ------------------------------------------------------------------ one-click (RFC 8058)

    [SkippableFact]
    public async Task OneClickPost_WithoutNonce_SuppressesTheAddressOnly_AndAnswersPlainText()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var (message, token, prospect) = await InsertMessageAsync(business, campaign, sender, "info@oneclick.example", Queued);
        var (colleague, _, _) = await InsertMessageAsync(business, campaign, sender, "sales@oneclick.example", Approved);

        await using var context = _fixture.CreateContext();
        var response = await Controller(context).Confirm(token, nonce: null, includeDomain: true, reason: "ignored",
            listUnsubscribe: Portal.Web.Controllers.OptOutController.OneClickValue);

        var content = Assert.IsType<Microsoft.AspNetCore.Mvc.ContentResult>(response);
        Assert.StartsWith("text/plain", content.ContentType);
        Assert.Equal(1, await SuppressionCountAsync(business));   // the address only, never the domain
        Assert.Null(await _fixture.ScalarAsync($"SELECT [Reason] FROM [outreach].[Suppression] WHERE [BusinessId] = {business}"));
        Assert.Equal(Cancelled, await StatusAsync(message));
        Assert.Equal(Approved, await StatusAsync(colleague));
        Assert.Equal(1, await NoteCountAsync(prospect));

        // The provider may retry: the same answer, nothing new.
        await using var again = _fixture.CreateContext();
        Assert.IsType<Microsoft.AspNetCore.Mvc.ContentResult>(await Controller(again).Confirm(token, null, false, null, "One-Click"));
        Assert.Equal(1, await SuppressionCountAsync(business));
    }

    [SkippableFact]
    public async Task PostWithoutNonceOrOneClick_RecordsNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var (message, token, _) = await InsertMessageAsync(business, campaign, sender, "info@forged.example", Queued);

        await using var context = _fixture.CreateContext();
        var response = await Controller(context).Confirm(token, nonce: null, includeDomain: false, reason: null, listUnsubscribe: "yes please");

        Assert.IsType<Microsoft.AspNetCore.Mvc.ViewResult>(response);   // the confirmation page again
        Assert.Equal(0, await SuppressionCountAsync(business));
        Assert.Equal(Queued, await StatusAsync(message));
    }

    [SkippableFact]
    public async Task OneClickPost_WithADryRunToken_WritesNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var (message, token, _) = await InsertMessageAsync(business, campaign, sender, "info@dryclick.example", Approved, isDryRun: true);

        await using var context = _fixture.CreateContext();
        Assert.IsType<Microsoft.AspNetCore.Mvc.ContentResult>(await Controller(context).Confirm(token, null, false, null, "One-Click"));

        Assert.Equal(0, await SuppressionCountAsync(business));
        Assert.Equal(Approved, await StatusAsync(message));
    }

    // ------------------------------------------------------------------ setup

    private static Portal.Web.Controllers.OptOutController Controller(PortalDbContext context) =>
        new(Service(context), new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), new OutreachOptions(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Portal.Web.Controllers.OptOutController>.Instance)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };

    private static OptOutService Service(PortalDbContext context)
    {
        var messages = new OutreachMessageRepository(context);
        var suppression = new SuppressionService(new SuppressionRepository(context), messages, new AuditEntryRepository(context));
        return new OptOutService(messages, new OutreachProfileRepository(context), new ProspectActivityRepository(context),
            suppression, new OutreachTransaction(context), new OutreachOptions());
    }

    private async Task<(int Business, int Campaign, int Sender)> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Opt-out test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));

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

        var campaign = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Opt-out test campaign', 2, 2, {sender}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        return (business, campaign, sender);
    }

    /// <summary>A prospect and its message moved to <paramref name="status"/> through the normal transitions.</summary>
    private async Task<(int Message, string Token, int Prospect)> InsertMessageAsync(int business, int campaign, int sender,
        string email, byte status, bool isDryRun = false)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var prospect = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({business}, {campaign}, N'Prospect', N'{email}', N'{normalized}', N'https://source.example/about', 2);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var token = OptOutTokenGenerator.NewToken();
        var message = new OutreachMessage
        {
            BusinessId = business,
            ProspectCampaignId = campaign,
            ProspectId = prospect,
            MessageSequence = 1,
            SenderAccountId = sender,
            IsDryRun = isDryRun,
            RecipientAddress = normalized,
            Subject = "Speaker coordination",
            Body = "Hello,\n\nWould a short look help?",
            OptOutToken = token
        };
        var id = await messages.InsertAsync(message);
        if (status == Draft)
            return (id, token, prospect);

        Assert.True(await messages.ApproveAsync(id, business, OutreachTextRules.ComputeContentHash(message.Subject, message.Body),
            AdminUserId, ApprovalKind.Manual, null, null));
        if (status == Approved)
            return (id, token, prospect);

        Assert.True(await messages.PromoteToQueuedAsync(id, business, DateTime.UtcNow.AddSeconds(-1)));
        if (status == Queued)
            return (id, token, prospect);

        Assert.True(await messages.ClaimAsync(id, business, DateTime.UtcNow, null, false));
        return (id, token, prospect);
    }

    private async Task<byte> StatusAsync(int message) =>
        Convert.ToByte(await _fixture.ScalarAsync($"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {message}"));

    private async Task<int> SuppressionCountAsync(int business) =>
        Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[Suppression] WHERE [BusinessId] = {business}"));

    private async Task<int> NoteCountAsync(int prospect) =>
        Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [sales].[ProspectActivity] WHERE [ProspectId] = {prospect} AND [ActivityTypeId] = {OptOutService.ActivityTypeNote} AND [Sentiment] = {OptOutService.SentimentNegative}"));
}
