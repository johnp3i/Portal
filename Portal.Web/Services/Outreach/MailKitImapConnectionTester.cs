using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Services.Outreach;

/// <summary>
/// Reply mailbox connection test with MailKit (R34.6): standard certificate validation (no callback
/// override), revocation checking, exactly the configured security mode with no fallback, authenticate,
/// open the folder READ-ONLY, disconnect. Nothing is fetched or changed. Error text never contains the
/// password.
/// </summary>
public class MailKitImapConnectionTester : IImapConnectionTester
{
    private const int TimeoutMilliseconds = 30_000;

    public async Task<SmtpConnectionTestResult> TestAsync(string host, int port, SmtpSecurityMode securityMode,
        string username, string password, string folderName, CancellationToken cancellationToken)
    {
        using var client = new ImapClient
        {
            Timeout = TimeoutMilliseconds,
            CheckCertificateRevocation = true
        };

        var options = securityMode == SmtpSecurityMode.SslOnConnect
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls;

        try
        {
            await client.ConnectAsync(host, port, options, cancellationToken);
        }
        catch (SslHandshakeException ex)
        {
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Certificate,
                "The server certificate is not valid for this host. Use the host name on the mail server's certificate.");
        }
        catch (NotSupportedException ex)
        {
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.SecurityMode,
                "The server does not offer the configured security mode.");
        }
        catch (OperationCanceledException ex)
        {
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Timeout,
                "The mail server did not answer within 30 seconds. The port may not offer the selected security mode; for example try port 993 with SSL on connect, or 143 with STARTTLS.");
        }
        catch (Exception ex) when (ex is TimeoutException or System.IO.IOException or System.Net.Sockets.SocketException or ProtocolException or ImapProtocolException)
        {
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Connectivity, "The mail server could not be reached.");
        }

        if (securityMode == SmtpSecurityMode.StartTls && !client.IsSecure)
        {
            await SafeDisconnectAsync(client);
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.SecurityMode,
                "The server did not upgrade the connection with STARTTLS.");
        }

        try
        {
            await client.AuthenticateAsync(username, password, cancellationToken);
        }
        catch (AuthenticationException ex)
        {
            await SafeDisconnectAsync(client);
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Authentication,
                "The mail server refused the username or password.");
        }
        catch (ImapCommandException ex)
        {
            await SafeDisconnectAsync(client);
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Authentication, "Authentication failed.");
        }
        catch (OperationCanceledException ex)
        {
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Timeout, "The test did not complete within 30 seconds.");
        }
        catch (Exception ex) when (ex is TimeoutException or System.IO.IOException or ProtocolException or ImapProtocolException)
        {
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Connectivity, "The connection was lost during authentication.");
        }

        try
        {
            var folder = await client.GetFolderAsync(folderName, cancellationToken);
            await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
            await folder.CloseAsync(false, cancellationToken);
        }
        catch (FolderNotFoundException ex)
        {
            await SafeDisconnectAsync(client);
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Connectivity,
                "Signed in, but the folder was not found. Check the folder name.");
        }
        catch (ImapCommandException ex)
        {
            await SafeDisconnectAsync(client);
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Connectivity,
                "Signed in, but the folder could not be opened read-only.");
        }
        catch (OperationCanceledException ex)
        {
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Timeout, "The test did not complete within 30 seconds.");
        }
        catch (Exception ex) when (ex is TimeoutException or System.IO.IOException or ProtocolException or ImapProtocolException)
        {
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Connectivity, "The connection was lost while opening the folder.");
        }

        await SafeDisconnectAsync(client);
        return new SmtpConnectionTestResult(true, SmtpTestFailureKind.None, "Connected, certificate valid, authenticated and the folder opened read-only.");
    }

    private static async Task SafeDisconnectAsync(ImapClient client)
    {
        try
        {
            if (client.IsConnected)
                await client.DisconnectAsync(true);
        }
        catch (Exception ex)
        {
            // The test result is already decided; a failed LOGOUT changes nothing.
        }
    }
}
