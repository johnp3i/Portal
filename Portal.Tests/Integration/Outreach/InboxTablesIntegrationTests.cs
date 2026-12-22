using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 26.1 against real SQL Server: migration 240. The reply mailbox needs the fields of its mode,
/// is unique per sender and cannot be Approved without an approver; an inbound message can be recorded
/// once per folder, UID validity and UID and once per Message-ID; the new OutreachMessage columns default
/// to "no reply, no evidence" and load through the repository; a reviewer is unique per business.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class InboxTablesIntegrationTests
{
    private readonly OutreachSqlFixture _fixture;

    public InboxTablesIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task ReplyMailbox_NeedsTheFieldsOfItsMode()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, sender, _) = await SeedAsync();

        // No reply mailbox needs nothing else.
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[ReplyMailbox] ([BusinessId], [SenderAccountId], [ReplyMailboxModeTypeId]) VALUES ({business}, {sender}, 0);
            SELECT 1;");
        await _fixture.ScalarAsync($"DELETE FROM [outreach].[ReplyMailbox] WHERE [SenderAccountId] = {sender}; SELECT 1;");

        // Same as the sender without a host is refused; with host, port and security it is accepted.
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[ReplyMailbox] ([BusinessId], [SenderAccountId], [ReplyMailboxModeTypeId]) VALUES ({business}, {sender}, 1);
            SELECT 1;"));
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[ReplyMailbox] ([BusinessId], [SenderAccountId], [ReplyMailboxModeTypeId], [ImapHost], [ImapPort], [SmtpSecurityModeTypeId])
            VALUES ({business}, {sender}, 1, N'mail.pro.example', 993, 1);
            SELECT 1;");

        // One reply mailbox per sender.
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[ReplyMailbox] ([BusinessId], [SenderAccountId], [ReplyMailboxModeTypeId]) VALUES ({business}, {sender}, 0);
            SELECT 1;"));

        // A bad port is refused.
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.ScalarAsync(
            $"UPDATE [outreach].[ReplyMailbox] SET [ImapPort] = 70000 WHERE [SenderAccountId] = {sender}; SELECT 1;"));

        // Approved needs an approver and a time.
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.ScalarAsync(
            $"UPDATE [outreach].[ReplyMailbox] SET [ReplyMailboxStatusTypeId] = 2 WHERE [SenderAccountId] = {sender}; SELECT 1;"));
        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[ReplyMailbox] SET [ReplyMailboxStatusTypeId] = 2, [ApprovedByUserId] = N'admin-1', [ApprovedAtUtc] = GETUTCDATE()
            WHERE [SenderAccountId] = {sender}; SELECT 1;");
    }

    [SkippableFact]
    public async Task ReplyMailbox_SeparateNeedsAUsernameAndAReplyAddress()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, sender, _) = await SeedAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[ReplyMailbox] ([BusinessId], [SenderAccountId], [ReplyMailboxModeTypeId], [ImapHost], [ImapPort], [SmtpSecurityModeTypeId])
            VALUES ({business}, {sender}, 2, N'mail.pro.example', 993, 1);
            SELECT 1;"));

        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[ReplyMailbox]
                ([BusinessId], [SenderAccountId], [ReplyMailboxModeTypeId], [ImapHost], [ImapPort], [SmtpSecurityModeTypeId], [Username], [PasswordCipher], [ReplyAddress])
            VALUES ({business}, {sender}, 2, N'mail.pro.example', 993, 1, N'replies@pro.example', N'cipher-not-a-secret', N'replies@pro.example');
            SELECT 1;");
    }

    [SkippableFact]
    public async Task InboundMessage_IsRecordedOncePerUid_AndOncePerMessageId()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, sender, _) = await SeedAsync();
        var mailbox = await AddMailboxAsync(business, sender);

        string Insert(long uid, string? messageId, long validity = 1) => $@"
            INSERT INTO [outreach].[InboundMessage]
                ([BusinessId], [ReplyMailboxId], [FolderName], [UidValidity], [Uid], [InboundMessageIdHeader], [ReceivedAtUtc], [InboundClassificationTypeId], [InboundMatchKindTypeId])
            VALUES ({business}, {mailbox}, N'INBOX', {validity}, {uid}, {(messageId == null ? "NULL" : $"N'{messageId}'")}, GETUTCDATE(), 5, 0);
            SELECT 1;";

        await _fixture.ScalarAsync(Insert(1, "<a@x.example>"));

        // The same UID of the same folder and validity, or the same Message-ID, cannot be applied twice.
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.ScalarAsync(Insert(1, "<other@x.example>")));
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.ScalarAsync(Insert(2, "<a@x.example>")));

        // A new UID validity starts a new numbering; messages without an id are never limited by the id key.
        await _fixture.ScalarAsync(Insert(1, "<b@x.example>", validity: 2));
        await _fixture.ScalarAsync(Insert(3, null));
        await _fixture.ScalarAsync(Insert(4, null));
    }

    [SkippableFact]
    public async Task OutreachMessage_ReplyAndEvidenceFlagsDefaultToOff_AndLoadThroughTheRepository()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, _, message) = await SeedAsync();

        await using var context = _fixture.CreateContext();
        var loaded = await new OutreachMessageRepository(context).GetByIdAsync(message, business);

        Assert.NotNull(loaded);
        Assert.False(loaded!.IsReplyReceived);
        Assert.Null(loaded.ReplyReceivedAtUtc);
        Assert.False(loaded.HasDeliveryEvidence);
    }

    [SkippableFact]
    public async Task OutcomeReviewer_IsUniquePerBusiness_AndAnOutcomeCanPointAtItsInboundMessage()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var (business, sender, message) = await SeedAsync();
        var mailbox = await AddMailboxAsync(business, sender);

        await _fixture.ScalarAsync($"INSERT INTO [outreach].[OutcomeReviewer] ([BusinessId], [UserId], [AddedByUserId]) VALUES ({business}, N'user-1', N'admin-1'); SELECT 1;");
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.ScalarAsync(
            $"INSERT INTO [outreach].[OutcomeReviewer] ([BusinessId], [UserId], [AddedByUserId]) VALUES ({business}, N'user-1', N'admin-2'); SELECT 1;"));

        var inbound = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[InboundMessage]
                ([BusinessId], [ReplyMailboxId], [FolderName], [UidValidity], [Uid], [ReceivedAtUtc], [InboundClassificationTypeId], [InboundMatchKindTypeId], [OutreachMessageId])
            VALUES ({business}, {mailbox}, N'INBOX', 1, 1, GETUTCDATE(), 2, 1, {message});
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        var prospect = Convert.ToInt32(await _fixture.ScalarAsync($"SELECT [ProspectId] FROM [outreach].[OutreachMessage] WHERE [Id] = {message}"));
        var campaign = Convert.ToInt32(await _fixture.ScalarAsync($"SELECT [ProspectCampaignId] FROM [outreach].[OutreachMessage] WHERE [Id] = {message}"));
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[OutcomeRecord] ([BusinessId], [ProspectId], [ProspectCampaignId], [OutreachMessageId], [OutcomeTypeId], [IsAutoRecorded], [OutcomeReviewStatusTypeId], [InboundMessageId])
            VALUES ({business}, {prospect}, {campaign}, {message}, 6, 1, 1, {inbound});
            SELECT 1;");

        // An outcome cannot point at an inbound message that does not exist.
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[OutcomeRecord] ([BusinessId], [ProspectId], [ProspectCampaignId], [OutcomeTypeId], [InboundMessageId])
            VALUES ({business}, {prospect}, {campaign}, 6, 999999999);
            SELECT 1;"));
    }

    // ------------------------------------------------------------------ setup

    private async Task<int> AddMailboxAsync(int business, int sender) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[ReplyMailbox] ([BusinessId], [SenderAccountId], [ReplyMailboxModeTypeId], [ImapHost], [ImapPort], [SmtpSecurityModeTypeId])
            VALUES ({business}, {sender}, 1, N'mail.pro.example', 993, 1);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

    /// <summary>A business with a sender, a campaign, a prospect and one email.</summary>
    private async Task<(int Business, int Sender, int Message)> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Inbox test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var context = _fixture.CreateContext();
        var profileId = await new OutreachProfileRepository(context).InsertAsync(new OutreachProfile
        {
            BusinessId = business,
            ProfileName = "Inbox " + suffix,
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
        var campaign = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [OutreachProfileId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Inbox {suffix}', 2, 2, {senderId}, {profileId}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var prospect = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [Status])
            VALUES ({business}, {campaign}, N'Inbox prospect', N'p{suffix}@inbox.example', N'p{suffix}@inbox.example', 3);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        var message = await new OutreachMessageRepository(context).InsertAsync(new OutreachMessage
        {
            BusinessId = business,
            ProspectCampaignId = campaign,
            ProspectId = prospect,
            MessageSequence = 1,
            SenderAccountId = senderId,
            OutreachProfileId = profileId,
            RecipientAddress = $"p{suffix}@inbox.example",
            Subject = "Quick idea",
            Body = "Hello,\n\nA short note.",
            OptOutToken = OptOutTokenGenerator.NewToken()
        });
        return (business, senderId, message);
    }
}
