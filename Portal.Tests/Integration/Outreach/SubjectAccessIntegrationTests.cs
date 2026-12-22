using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 25.1 against real SQL Server: the Subject access tool. A search matches the address
/// case-insensitively within the business only; an export holds no token or secret and is audited with a
/// reference; an objection and an erasure need the privilege, an objection suppresses and cancels unsent
/// emails, an erasure needs the typed address and rolls back completely when it cannot finish.
/// Every test seeds its own business.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class SubjectAccessIntegrationTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private readonly OutreachSqlFixture _fixture;

    public SubjectAccessIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Search_MatchesCaseInsensitively_WithinTheBusinessOnly_AndNeverRevealsAnotherBusiness()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var other = await SeedAsync();
        var (prospect, _, _, address) = await SeedProspectAsync(setup);

        await using var context = _fixture.CreateContext();
        var service = Service(context);

        var found = await service.SearchAsync(setup.BusinessId, "  " + address.ToUpperInvariant() + " ");
        Assert.True(found.IsAddressValid);
        var match = Assert.Single(found.Matches);
        Assert.Equal(prospect, match.Prospect.Id);
        Assert.Equal(2, match.MessageCount);
        Assert.Equal(1, match.ActivityCount);
        Assert.Equal(1, match.UnsentCount);
        Assert.True(match.HasReply);

        // Another business gets the same answer as for an address nobody has.
        var elsewhere = await service.SearchAsync(other.BusinessId, address);
        Assert.True(elsewhere.IsAddressValid);
        Assert.Empty(elsewhere.Matches);
        Assert.Empty((await service.SearchAsync(setup.BusinessId, "nobody@nowhere.example")).Matches);

        Assert.False((await service.SearchAsync(setup.BusinessId, "not an address")).IsAddressValid);
        Assert.False((await service.SearchAsync(setup.BusinessId, "  ")).IsAddressValid);
    }

    [SkippableFact]
    public async Task Export_ContainsTheData_NoTokenOrSecret_AndIsAudited()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var (prospect, firstEmail, _, address) = await SeedProspectAsync(setup);
        var token = (string)(await _fixture.ScalarAsync($"SELECT [OptOutToken] FROM [outreach].[OutreachMessage] WHERE [Id] = {firstEmail}"))!;

        await using var context = _fixture.CreateContext();
        var service = Service(context);

        Assert.False((await service.ExportAsync(setup.BusinessId + 9999, prospect, "operator-1", Now)).Success);

        var result = await service.ExportAsync(setup.BusinessId, prospect, "operator-1", Now);
        Assert.True(result.Success, result.Message);
        var export = result.Data!;
        Assert.Contains(address, export.Json);
        Assert.Contains("Jane Doe said call back", export.Json);
        Assert.Contains("Quick idea for Riverbank Video", export.Json);
        Assert.DoesNotContain(token, export.Json);
        Assert.DoesNotContain("OptOutToken", export.Json);
        Assert.DoesNotContain("cipher", export.Json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", export.Json, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("DR-" + Now.Year + "-", export.Reference);
        Assert.EndsWith(".json", export.FileName);

        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync($@"
            SELECT COUNT(*) FROM [outreach].[AuditEntry]
            WHERE [BusinessId] = {setup.BusinessId} AND [EntityId] = {prospect} AND [ActionType] = N'{SubjectAccessService.AuditExported}' AND [ActedByUserId] = N'operator-1'")));
    }

    [SkippableFact]
    public async Task Objection_NeedsThePrivilege_SuppressesTheAddress_AndCancelsUnsentEmails()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var (prospect, firstEmail, followUp, address) = await SeedProspectAsync(setup);

        await using var context = _fixture.CreateContext();
        var service = Service(context);

        Assert.False((await service.RecordObjectionAsync(setup.BusinessId, prospect, "operator-1", isPrivileged: false, Now)).Success);
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[Suppression] WHERE [BusinessId] = {setup.BusinessId}")));

        var result = await service.RecordObjectionAsync(setup.BusinessId, prospect, "owner-1", isPrivileged: true, Now);
        Assert.True(result.Success, result.Message);
        Assert.Equal(1, result.Data!.CancelledMessages);
        Assert.StartsWith("DR-", result.Data.Reference);

        Assert.Equal((byte)SuppressionSource.Objection, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [SuppressionSourceTypeId] FROM [outreach].[Suppression] WHERE [BusinessId] = {setup.BusinessId} AND [KeyValue] = N'{address}'")));
        Assert.Equal((byte)OutreachMessageStatus.Cancelled, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {followUp}")));
        Assert.Equal((byte)OutreachMessageStatus.Accepted, Convert.ToByte(await _fixture.ScalarAsync(
            $"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {firstEmail}")));
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [EntityId] = {prospect} AND [ActionType] = N'{SubjectAccessService.AuditObjection}'")));
    }

    [SkippableFact]
    public async Task Erase_NeedsThePrivilegeAndTheTypedAddress_KeepsOnlyTheSuppression_AndIsAudited()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var (prospect, _, _, address) = await SeedProspectAsync(setup);

        await using var context = _fixture.CreateContext();
        var service = Service(context);

        Assert.False((await service.EraseAsync(setup.BusinessId, prospect, address, "operator-1", isPrivileged: false, Now)).Success);
        var wrong = await service.EraseAsync(setup.BusinessId, prospect, "someone@else.example", "owner-1", isPrivileged: true, Now);
        Assert.False(wrong.Success);
        Assert.Contains("does not match", wrong.Message);
        Assert.Equal(address, (string)(await _fixture.ScalarAsync($"SELECT [Email] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!);

        // The typed address is compared case-insensitively.
        var result = await service.EraseAsync(setup.BusinessId, prospect, address.ToUpperInvariant(), "owner-1", isPrivileged: true, Now);
        Assert.True(result.Success, result.Message);
        Assert.StartsWith("DR-", result.Data!.Reference);

        Assert.Equal("Erased prospect", (string)(await _fixture.ScalarAsync($"SELECT [Name] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!);
        Assert.Null(await _fixture.ScalarAsync($"SELECT [Email] FROM [sales].[Prospect] WHERE [Id] = {prospect}"));
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[Suppression] WHERE [BusinessId] = {setup.BusinessId} AND [KeyValue] = N'{address}'")));
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [EntityId] = {prospect} AND [ActionType] = N'{SubjectAccessService.AuditErased}' AND [ActedByUserId] = N'owner-1'")));

        // The erased person can no longer be found, and a second erasure changes nothing.
        Assert.Empty((await service.SearchAsync(setup.BusinessId, address)).Matches);
        Assert.False((await service.EraseAsync(setup.BusinessId, prospect, null, "owner-1", isPrivileged: true, Now)).Success);
    }

    [SkippableFact]
    public async Task Erase_WhileAnEmailIsBeingSent_ChangesNothing_NotEvenTheSuppression()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var (prospect, firstEmail, _, address) = await SeedProspectAsync(setup);
        await _fixture.ScalarAsync($"UPDATE [outreach].[OutreachMessage] SET [OutreachMessageStatusTypeId] = {(byte)OutreachMessageStatus.Sending} WHERE [Id] = {firstEmail}; SELECT 1;");

        await using var context = _fixture.CreateContext();
        var result = await Service(context).EraseAsync(setup.BusinessId, prospect, address, "owner-1", isPrivileged: true, Now);

        Assert.False(result.Success);
        Assert.Contains("being sent", result.Message);
        Assert.Equal(address, (string)(await _fixture.ScalarAsync($"SELECT [Email] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!);
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync($"SELECT COUNT(*) FROM [outreach].[Suppression] WHERE [BusinessId] = {setup.BusinessId}")));
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[AuditEntry] WHERE [EntityId] = {prospect} AND [ActionType] = N'{SubjectAccessService.AuditErased}'")));
    }

    [SkippableFact]
    public async Task Erase_NeverTouchesAnotherBusinessesProspect()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var other = await SeedAsync();
        var (prospect, _, _, address) = await SeedProspectAsync(setup);

        await using var context = _fixture.CreateContext();
        var result = await Service(context).EraseAsync(other.BusinessId, prospect, address, "owner-1", isPrivileged: true, Now);

        Assert.False(result.Success);
        Assert.Equal(address, (string)(await _fixture.ScalarAsync($"SELECT [Email] FROM [sales].[Prospect] WHERE [Id] = {prospect}"))!);
    }

    // ------------------------------------------------------------------ setup

    private sealed record Setup(int BusinessId, int CampaignId, int SenderId, int ProfileId);

    private static SubjectAccessService Service(PortalDbContext context)
    {
        var messages = new OutreachMessageRepository(context);
        var suppression = new SuppressionService(new SuppressionRepository(context), messages, new AuditEntryRepository(context));
        return new SubjectAccessService(new ProspectRepository(context), new ProspectCampaignRepository(context), messages,
            new OutcomeRepository(context), new ProspectActivityRepository(context), new ProspectAttributionRepository(context),
            suppression, new OutreachAnonymiser(new ProspectAnonymisationRepository(context), messages, new OutreachTransaction(context)),
            new AuditEntryRepository(context), new OutreachTransaction(context));
    }

    /// <summary>A prospect with an accepted first email, an unsent follow-up, an activity and a reply outcome.</summary>
    private async Task<(int Prospect, int FirstEmail, int FollowUp, string Address)> SeedProspectAsync(Setup setup)
    {
        var address = $"p{Guid.NewGuid():N}@subject-access.example";
        var prospect = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [Phone], [WhyFit], [Status])
            VALUES ({setup.BusinessId}, {setup.CampaignId}, N'Riverbank Video Ltd', N'{address}', N'{address}', N'+44 1234 567890', N'Fits well', 3);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectActivity] ([BusinessId], [ProspectId], [ActivityTypeId], [OccurredAtUtc], [Outcome], [Notes])
            VALUES ({setup.BusinessId}, {prospect}, 6, GETUTCDATE(), N'Spoke to Jane', N'Jane Doe said call back');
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
                RecipientAddress = address,
                Subject = subject,
                Body = "Hello Jane,\n\nA private note for the founder.",
                OptOutToken = OptOutTokenGenerator.NewToken(),
                FollowUpReviewState = sequence == 2 ? FollowUpReviewState.NotDue : null
            };
            firstEmail = await messages.InsertAsync(New(1, "Quick idea for Riverbank Video"));
            followUp = await messages.InsertAsync(New(2, "Following up for Riverbank Video"));
        }

        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[OutreachMessage]
            SET [OutreachMessageStatusTypeId] = {(byte)OutreachMessageStatus.Accepted}, [AcceptedAtUtc] = '2026-10-02T09:30:00'
            WHERE [Id] = {firstEmail};
            INSERT INTO [outreach].[OutcomeRecord] ([BusinessId], [ProspectId], [ProspectCampaignId], [OutreachMessageId], [OutcomeTypeId], [Note], [RecordedByUserId])
            VALUES ({setup.BusinessId}, {prospect}, {setup.CampaignId}, {firstEmail}, {(byte)OutcomeType.PositiveReply}, N'Jane wants a demo', N'operator-1');
            SELECT 1;");

        return (prospect, firstEmail, followUp, address);
    }

    private async Task<Setup> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Subject access test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var context = _fixture.CreateContext();
        var profileId = await new OutreachProfileRepository(context).InsertAsync(new OutreachProfile
        {
            BusinessId = business,
            ProfileName = "Subject access " + suffix,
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
            VALUES ({business}, N'Subject access {suffix}', 2, 2, {senderId}, {profileId}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        return new Setup(business, campaignId, senderId, profileId);
    }
}
