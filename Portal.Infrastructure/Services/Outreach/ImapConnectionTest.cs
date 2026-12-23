using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// Connects to an IMAP mailbox, validates the certificate, authenticates and opens the folder READ-ONLY
/// (R34.6). Nothing is fetched, moved, flagged or deleted. Implemented in Portal.Web with MailKit.
/// The result type is the one of the SMTP test, so the failure categories and the redaction are shared.
/// </summary>
public interface IImapConnectionTester
{
    Task<SmtpConnectionTestResult> TestAsync(string host, int port, SmtpSecurityMode securityMode, string username,
        string password, string folderName, CancellationToken cancellationToken);
}
