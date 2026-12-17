using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 16b (R37.3, R37.4, R37.6) against real SQL Server: the day figures, the totals since the
/// start (real emails only) and the attention items of the Cold Outreach Daily Report. Every test
/// seeds its own business. Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class ColdOutreachReportIntegrationTests
{
    private const string OperatorId = "operator-report";
    private const byte Draft = 1, Approved = 2, Accepted = 5;

    private readonly OutreachSqlFixture _fixture;

    public ColdOutreachReportIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Report_CountsTheDay_TheTotals_AndTheOpenItems()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var replied = await InsertProspectAsync(business, campaign, "Brightside Ltd", "hello@brightside.example");
        await InsertMessageAsync(business, campaign, sender, replied, "hello@brightside.example", Accepted, isDryRun: false);
        var optedOut = await InsertProspectAsync(business, campaign, "Harbour Ltd", "office@harbour.example");
        await InsertMessageAsync(business, campaign, sender, optedOut, "office@harbour.example", Accepted, isDryRun: false);
        var dry = await InsertProspectAsync(business, campaign, "Dry Ltd", "info@dry.example");
        await InsertMessageAsync(business, campaign, sender, dry, "info@dry.example", Accepted, isDryRun: true);
        var waiting = await InsertProspectAsync(business, campaign, "Waiting Ltd", "info@waiting.example");
        await InsertMessageAsync(business, campaign, sender, waiting, "info@waiting.example", Approved, isDryRun: false);

        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[OutcomeRecord] ([BusinessId], [ProspectId], [ProspectCampaignId], [OutcomeTypeId], [RecordedByUserId], [RecordedAtUtc], [IsAutoRecorded], [OutcomeReviewStatusTypeId])
            VALUES ({business}, {replied}, {campaign}, 1, N'{OperatorId}', GETUTCDATE(), 0, 0);
            INSERT INTO [outreach].[Suppression] ([BusinessId], [SuppressionKeyTypeId], [KeyValue], [Reason], [SuppressionSourceTypeId], [CreatedByUserId])
            VALUES ({business}, 1, N'office@harbour.example', N'Not for us', 1, NULL);
            UPDATE [outreach].[SenderAccount] SET [SenderAccountStatusTypeId] = 3, [PauseReason] = N'Authentication failed' WHERE [Id] = {sender};
            UPDATE [sales].[ProspectCampaign] SET [IsOutreachPaused] = 1 WHERE [Id] = {campaign};
            SELECT 1;");

        await using var context = _fixture.CreateContext();
        var service = new ColdOutreachReportService(new ColdOutreachReportRepository(context));
        var now = DateTime.UtcNow;
        var report = await service.BuildAsync(business, "Test business", DateOnly.FromDateTime(now), now.AddHours(-1), now.AddHours(1),
            isPlatformPaused: true, isTest: false);

        Assert.Equal(2, report.Day.AcceptedReal);
        Assert.Equal(1, report.Day.AcceptedDryRun);
        Assert.Equal(1, report.Day.PositiveReplies);
        Assert.Equal(1, report.Day.OptOutsPage);
        Assert.Equal(1, report.Day.OutcomesRecorded);
        Assert.Equal(1, report.Day.NewSuppressions);

        Assert.Equal(new ColdOutreachTotals(2, 1, 1, 0), report.Totals);   // the dry run is not contacted
        Assert.Equal(1, report.WaitingNow);

        Assert.Contains(report.Attention, item => item.Contains("paused by a Super Admin"));
        Assert.Contains(report.Attention, item => item.Contains("is paused: Authentication failed"));
        Assert.Contains(report.Attention, item => item.Contains("email is paused"));
        Assert.Contains(report.Attention, item => item.StartsWith("Positive reply from Brightside Ltd"));
        Assert.False(report.IsEmpty);
    }

    [SkippableFact]
    public async Task Report_OnAQuietDay_IsEmpty()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, campaign, sender) = await SeedAsync();
        var prospect = await InsertProspectAsync(business, campaign, "Quiet Ltd", "info@quiet.example");
        await InsertMessageAsync(business, campaign, sender, prospect, "info@quiet.example", Draft, isDryRun: false);

        await using var context = _fixture.CreateContext();
        var service = new ColdOutreachReportService(new ColdOutreachReportRepository(context));
        // A day long ago: nothing happened in it, and nothing is paused or Unknown now.
        var report = await service.BuildAsync(business, "Test business", new DateOnly(2020, 1, 1),
            new DateTime(2020, 1, 1), new DateTime(2020, 1, 2), isPlatformPaused: false, isTest: false);

        Assert.True(report.IsEmpty);
    }

    // ------------------------------------------------------------------ setup

    private async Task<(int Business, int Campaign, int Sender)> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Report test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));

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
            VALUES ({business}, N'Report campaign', 2, 2, {sender}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        return (business, campaign, sender);
    }

    private async Task<int> InsertProspectAsync(int business, int campaign, string name, string email) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({business}, {campaign}, N'{name}', N'{email}', N'{email}', N'https://source.example/about', 3);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    private async Task InsertMessageAsync(int business, int campaign, int sender, int prospect, string email, byte status, bool isDryRun)
    {
        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var message = new OutreachMessage
        {
            BusinessId = business,
            ProspectCampaignId = campaign,
            ProspectId = prospect,
            MessageSequence = 1,
            SenderAccountId = sender,
            IsDryRun = isDryRun,
            RecipientAddress = email,
            Subject = "Speaker coordination",
            Body = "Hello,\n\nWould a short look help?",
            OptOutToken = OptOutTokenGenerator.NewToken()
        };
        var id = await messages.InsertAsync(message);
        if (status == Draft)
            return;

        Assert.True(await messages.ApproveAsync(id, business, OutreachTextRules.ComputeContentHash(message.Subject, message.Body),
            OperatorId, ApprovalKind.Manual, null, null));
        if (status == Approved)
            return;

        Assert.True(await messages.PromoteToQueuedAsync(id, business, DateTime.UtcNow.AddSeconds(-1)));
        Assert.True(await messages.ClaimAsync(id, business, DateTime.UtcNow, null, false));
        Assert.True(await messages.MarkAcceptedAsync(id, business, DateTime.UtcNow, $"<{Guid.NewGuid():N}@own.example>", "250 OK"));
    }
}
