using Microsoft.AspNetCore.DataProtection;
using Moq;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 26.3 against real SQL Server: the reply mailbox rules (R34.1 to R34.8). Any save returns the
/// mailbox to Pending approval; approval needs a Super Admin and a passing read-only test that ran after
/// the last change; the separate password is encrypted under its own purpose and never returned; a
/// password that cannot be decrypted sets the mailbox Failing and alerts. The IMAP client is a fake.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class ReplyMailboxServiceIntegrationTests
{
    private const string SenderPassword = "sender-password-123";
    private const string ReplyPassword = "reply-password-456";

    private readonly OutreachSqlFixture _fixture;

    public ReplyMailboxServiceIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task SavingASeparateMailbox_CreatesItPending_AndStoresTheEncryptedPasswordOnlyUnderItsOwnPurpose()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var harness = await HarnessAsync();

        var result = await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(), "operator-1");

        Assert.True(result.Success, result.Message);
        var stored = await harness.Repository.GetBySenderAsync(harness.Business, harness.Sender);
        Assert.NotNull(stored);
        Assert.Equal(ReplyMailboxStatus.PendingApproval, stored!.Status);
        Assert.Equal("replies@pro.example", stored.ReplyAddress);
        Assert.NotEqual(ReplyPassword, stored.PasswordCipher);
        Assert.True(harness.ReplyProtector.TryUnprotect(stored.PasswordCipher, out var plain));
        Assert.Equal(ReplyPassword, plain);
        Assert.False(harness.SenderProtector.TryUnprotect(stored.PasswordCipher, out _));
        Assert.False(ReplyMailboxService.IsReplyAddressActive(stored));
    }

    [SkippableFact]
    public async Task ASeparateMailbox_NeedsAPasswordTheFirstTime_ButNotWhenOneIsAlreadyStored()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var harness = await HarnessAsync();

        var withoutPassword = await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(password: null), "operator-1");
        Assert.False(withoutPassword.Success);
        Assert.Contains("password", withoutPassword.Message, StringComparison.OrdinalIgnoreCase);

        Assert.True((await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(), "operator-1")).Success);
        var keepPassword = await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(password: null, host: "imap2.pro.example"), "operator-1");

        Assert.True(keepPassword.Success, keepPassword.Message);
        var stored = await harness.Repository.GetBySenderAsync(harness.Business, harness.Sender);
        Assert.True(harness.ReplyProtector.TryUnprotect(stored!.PasswordCipher, out var plain));
        Assert.Equal(ReplyPassword, plain);
        Assert.Equal("imap2.pro.example", stored.ImapHost);
    }

    [SkippableTheory]
    [InlineData("host", "")]
    [InlineData("port", "0")]
    [InlineData("folder", "")]
    [InlineData("replyAddress", "not-an-address")]
    public async Task InvalidInput_IsRefused_AndNothingIsStored(string field, string value)
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var harness = await HarnessAsync();

        var input = field switch
        {
            "host" => Separate(host: value),
            "port" => Separate() with { ImapPort = int.Parse(value) },
            "folder" => Separate() with { FolderName = value },
            _ => Separate() with { ReplyAddress = value }
        };

        var result = await harness.Service.SaveAsync(harness.Business, harness.Sender, input, "operator-1");

        Assert.False(result.Success);
        Assert.Null(await harness.Repository.GetBySenderAsync(harness.Business, harness.Sender));
    }

    [SkippableFact]
    public async Task Approval_NeedsASuperAdmin_AndAPassingTestAfterTheLastChange()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var harness = await HarnessAsync();
        Assert.True((await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(), "operator-1")).Success);

        // Not tested yet.
        var untested = await harness.Service.ApproveAsync(harness.Business, harness.Sender, "admin-1", isSuperAdmin: true);
        Assert.False(untested.Success);
        Assert.Contains("Test connection", untested.Message);

        // A failing test does not count.
        harness.NextTest = new SmtpConnectionTestResult(false, SmtpTestFailureKind.Authentication, "The mail server refused the username or password.");
        Assert.False((await harness.Service.TestConnectionAsync(harness.Business, harness.Sender)).Success);
        Assert.False((await harness.Service.ApproveAsync(harness.Business, harness.Sender, "admin-1", true)).Success);

        // A passing test does, but only a Super Admin can approve.
        harness.NextTest = new SmtpConnectionTestResult(true, SmtpTestFailureKind.None, "Connected.");
        Assert.True((await harness.Service.TestConnectionAsync(harness.Business, harness.Sender)).Success);
        var byOperator = await harness.Service.ApproveAsync(harness.Business, harness.Sender, "operator-1", isSuperAdmin: false);
        Assert.False(byOperator.Success);

        var approved = await harness.Service.ApproveAsync(harness.Business, harness.Sender, "admin-1", isSuperAdmin: true);
        Assert.True(approved.Success, approved.Message);
        var stored = await harness.Repository.GetBySenderAsync(harness.Business, harness.Sender);
        Assert.Equal(ReplyMailboxStatus.Approved, stored!.Status);
        Assert.Equal("admin-1", stored.ApprovedByUserId);
        Assert.True(ReplyMailboxService.IsReplyAddressActive(stored));
    }

    [SkippableFact]
    public async Task AnyChange_ReturnsTheMailboxToPending_ClearsTheCursor_AndNeedsANewTest()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var harness = await HarnessAsync();
        Assert.True((await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(), "operator-1")).Success);
        harness.NextTest = new SmtpConnectionTestResult(true, SmtpTestFailureKind.None, "Connected.");
        await harness.Service.TestConnectionAsync(harness.Business, harness.Sender);
        Assert.True((await harness.Service.ApproveAsync(harness.Business, harness.Sender, "admin-1", true)).Success);
        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[ReplyMailbox] SET [LastUidValidity] = 7, [LastProcessedUid] = 99
            WHERE [SenderAccountId] = {harness.Sender}; SELECT 1;");

        await Task.Delay(100); // the test result and the edit must not share a clock tick
        Assert.True((await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(folder: "Replies"), "operator-1")).Success);

        var stored = await harness.Repository.GetBySenderAsync(harness.Business, harness.Sender);
        Assert.Equal(ReplyMailboxStatus.PendingApproval, stored!.Status);
        Assert.Null(stored.ApprovedByUserId);
        Assert.Null(stored.LastUidValidity);
        Assert.Null(stored.LastProcessedUid);
        Assert.False(ReplyMailboxService.IsReplyAddressActive(stored));
        Assert.False(ReplyMailboxService.IsTestPassedAfterLastChange(stored));
        Assert.False((await harness.Service.ApproveAsync(harness.Business, harness.Sender, "admin-1", true)).Success);
    }

    [SkippableFact]
    public async Task LeavingTheSeparateMode_RemovesTheStoredPassword_AndComingBackNeedsItAgain()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var harness = await HarnessAsync();
        Assert.True((await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(), "operator-1")).Success);

        var same = new ReplyMailboxInput
        {
            Mode = ReplyMailboxMode.SameAsSender,
            ImapHost = "imap.pro.example",
            ImapPort = 993,
            SecurityMode = SmtpSecurityMode.SslOnConnect,
            FolderName = "INBOX"
        };
        Assert.True((await harness.Service.SaveAsync(harness.Business, harness.Sender, same, "operator-1")).Success);

        var stored = await harness.Repository.GetBySenderAsync(harness.Business, harness.Sender);
        Assert.Null(stored!.PasswordCipher);
        Assert.Null(stored.Username);
        Assert.Null(stored.ReplyAddress);

        var backWithoutPassword = await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(password: null), "operator-1");
        Assert.False(backWithoutPassword.Success);
        Assert.Contains("password", backWithoutPassword.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task SameAsSender_TestsWithTheSendersOwnUsernameAndPassword()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var harness = await HarnessAsync();
        var input = new ReplyMailboxInput
        {
            Mode = ReplyMailboxMode.SameAsSender,
            ImapHost = "imap.pro.example",
            ImapPort = 993,
            SecurityMode = SmtpSecurityMode.SslOnConnect,
            FolderName = "INBOX"
        };
        Assert.True((await harness.Service.SaveAsync(harness.Business, harness.Sender, input, "operator-1")).Success);

        var result = await harness.Service.TestConnectionAsync(harness.Business, harness.Sender);

        Assert.True(result.Success, result.Message);
        Assert.Equal(harness.SenderUsername, harness.LastUsername);
        Assert.Equal(SenderPassword, harness.LastPassword);
        Assert.Equal("imap.pro.example", harness.LastHost);
        Assert.Equal("INBOX", harness.LastFolder);
    }

    [SkippableFact]
    public async Task APasswordThatCannotBeDecrypted_SetsTheMailboxFailing_AndRaisesAnAlert()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var harness = await HarnessAsync();
        Assert.True((await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(), "operator-1")).Success);
        harness.NextTest = new SmtpConnectionTestResult(true, SmtpTestFailureKind.None, "Connected.");
        await harness.Service.TestConnectionAsync(harness.Business, harness.Sender);
        Assert.True((await harness.Service.ApproveAsync(harness.Business, harness.Sender, "admin-1", true)).Success);
        await _fixture.ScalarAsync($@"
            UPDATE [outreach].[ReplyMailbox] SET [PasswordCipher] = N'not-a-valid-ciphertext' WHERE [SenderAccountId] = {harness.Sender}; SELECT 1;");

        var result = await harness.Service.TestConnectionAsync(harness.Business, harness.Sender);

        Assert.False(result.Success);
        Assert.Contains("re-enter", result.Message, StringComparison.OrdinalIgnoreCase);
        var stored = await harness.Repository.GetBySenderAsync(harness.Business, harness.Sender);
        Assert.Equal(ReplyMailboxStatus.Failing, stored!.Status);
        Assert.False(ReplyMailboxService.IsReplyAddressActive(stored));
        harness.Alert.Verify(a => a.RaiseAsync(It.Is<string>(key => key.StartsWith("replymailbox-decrypt:")), It.IsAny<string>(), harness.Business), Times.Once);
    }

    [SkippableFact]
    public async Task TheAuditTrail_RecordsTheChanges_WithoutAnyPassword()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        using var harness = await HarnessAsync();
        Assert.True((await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(), "operator-1")).Success);
        Assert.True((await harness.Service.SaveAsync(harness.Business, harness.Sender, Separate(folder: "Replies"), "operator-1")).Success);

        var details = Convert.ToString(await _fixture.ScalarAsync($@"
            SELECT STRING_AGG(CAST([Detail] AS NVARCHAR(MAX)), N' | ') FROM [outreach].[AuditEntry]
            WHERE [BusinessId] = {harness.Business} AND [EntityType] = N'ReplyMailbox'"));

        Assert.Contains("Reply mailbox configured", details);
        Assert.Contains("Reply mailbox changed", details);
        Assert.DoesNotContain(ReplyPassword, details);
    }

    // ------------------------------------------------------------------ setup

    private static ReplyMailboxInput Separate(string? password = ReplyPassword, string host = "imap.replies.example", string folder = "INBOX") => new()
    {
        Mode = ReplyMailboxMode.Separate,
        ImapHost = host,
        ImapPort = 993,
        SecurityMode = SmtpSecurityMode.SslOnConnect,
        FolderName = folder,
        Username = "replies@pro.example",
        Password = password,
        ReplyAddress = "replies@pro.example",
        IsBounceAddress = false
    };

    private async Task<Harness> HarnessAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Reply mailbox test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var context = _fixture.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var senderProtector = new SenderPasswordProtector(provider);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var senderUsername = $"sender{suffix}@pro.example";

        var senderRepository = new SenderAccountRepository(context);
        var sender = await senderRepository.InsertAsync(new SenderAccount
        {
            BusinessId = business,
            Host = "mail.pro.example",
            Port = 465,
            SecurityMode = SmtpSecurityMode.SslOnConnect,
            Username = senderUsername,
            PasswordCipher = senderProtector.Protect(SenderPassword),
            FromAddress = senderUsername,
            DisplayName = "John Smith",
            DailyCap = 10,
            SendDaysMask = 127,
            SendWindowStartLocal = new TimeOnly(0, 0),
            SendWindowEndLocal = new TimeOnly(23, 59, 59),
            TimeZoneId = "Europe/London",
            Signature = "John Smith"
        });

        var harness = new Harness(context, business, sender, senderUsername, provider, senderProtector);
        harness.Build(senderRepository);
        return harness;
    }

    private sealed class Harness : IDisposable
    {
        private readonly PortalDbContext _context;

        public Harness(PortalDbContext context, int business, int sender, string senderUsername,
            IDataProtectionProvider provider, SenderPasswordProtector senderProtector)
        {
            _context = context;
            Business = business;
            Sender = sender;
            SenderUsername = senderUsername;
            ReplyProtector = new ReplyMailboxPasswordProtector(provider);
            SenderProtector = senderProtector;
        }

        public int Business { get; }
        public int Sender { get; }
        public string SenderUsername { get; }
        public ReplyMailboxPasswordProtector ReplyProtector { get; }
        public SenderPasswordProtector SenderProtector { get; }
        public ReplyMailboxRepository Repository { get; private set; } = null!;
        public ReplyMailboxService Service { get; private set; } = null!;
        public Mock<IOutreachAdminAlert> Alert { get; } = new();

        public SmtpConnectionTestResult NextTest { get; set; } = new(true, SmtpTestFailureKind.None, "Connected.");
        public string? LastHost { get; private set; }
        public string? LastUsername { get; private set; }
        public string? LastPassword { get; private set; }
        public string? LastFolder { get; private set; }

        public void Build(SenderAccountRepository senderRepository)
        {
            Repository = new ReplyMailboxRepository(_context);

            var tester = new Mock<IImapConnectionTester>();
            tester.Setup(t => t.TestAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<SmtpSecurityMode>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string host, int port, SmtpSecurityMode mode, string username, string password, string folder, CancellationToken token) =>
                {
                    LastHost = host;
                    LastUsername = username;
                    LastPassword = password;
                    LastFolder = folder;
                    return Task.FromResult(NextTest);
                });

            Service = new ReplyMailboxService(Repository, senderRepository, new AuditEntryRepository(_context),
                ReplyProtector, SenderProtector, tester.Object, Alert.Object);
        }

        public void Dispose() => _context.Dispose();
    }
}
