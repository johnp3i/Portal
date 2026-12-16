using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Services.Outreach;

/// <summary>
/// Sender_Account connection test with MailKit (R3.4 to R3.9): standard certificate validation
/// (no callback override), revocation checking, exactly the configured security mode with no
/// fallback, authenticate, disconnect, nothing sent. Error text never contains the password.
/// </summary>
public class MailKitSmtpConnectionTester : ISmtpConnectionTester
{
    private const int TimeoutMilliseconds = 30_000;

    public async Task<SmtpConnectionTestResult> TestAsync(string host, int port, SmtpSecurityMode securityMode,
        string username, string password, CancellationToken cancellationToken)
    {
        using var client = new SmtpClient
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
                "The mail server did not answer within 30 seconds. The port may not offer the selected security mode; for example try port 465 with SSL on connect, or 587 with STARTTLS.");
        }
        catch (Exception ex) when (ex is TimeoutException or System.IO.IOException or System.Net.Sockets.SocketException or ProtocolException or SmtpProtocolException)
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
        catch (SmtpCommandException ex)
        {
            await SafeDisconnectAsync(client);
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Authentication,
                $"Authentication failed (SMTP {(int)ex.StatusCode}).");
        }
        catch (OperationCanceledException ex)
        {
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Timeout, "The test did not complete within 30 seconds.");
        }
        catch (Exception ex) when (ex is TimeoutException or System.IO.IOException or ProtocolException or SmtpProtocolException)
        {
            return new SmtpConnectionTestResult(false, SmtpTestFailureKind.Connectivity, "The connection was lost during authentication.");
        }

        await SafeDisconnectAsync(client);
        return SmtpConnectionTestResult.Passed();
    }

    private static async Task SafeDisconnectAsync(SmtpClient client)
    {
        try
        {
            if (client.IsConnected)
                await client.DisconnectAsync(true);
        }
        catch (Exception ex)
        {
            // The test result is already decided; a failed QUIT changes nothing.
        }
    }
}
