using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Services.Outreach;

/// <summary>
/// The result of one submission attempt. <see cref="Attempt"/> and <see cref="Outcome"/> are what the
/// dispatcher needs to classify the outcome with the Delivery_Failure_Rules and to write the
/// SendAttempt row (task 10.2); no MailKit type and no secret leaves this class.
/// </summary>
public record OutreachSendResult(SmtpAttemptResult Attempt, SmtpOutcome Outcome, bool IsPasswordUnavailable = false)
{
    public static OutreachSendResult PasswordUnavailable() => new(
        new SmtpAttemptResult(SendStep.Connect, false, null, "The sender password could not be decrypted."),
        new SmtpOutcome(SmtpOutcomeKind.Unaccepted, false, null, "The sender password could not be decrypted."),
        IsPasswordUnavailable: true);
}

public interface IOutreachMailSender
{
    /// <summary>Submits one built message through the Sender_Account. Never throws for SMTP outcomes.</summary>
    Task<OutreachSendResult> SendAsync(SenderAccount sender, BuiltOutreachMessage message, CancellationToken cancellationToken);
}

/// <summary>
/// Submits outreach messages with MailKit (R16, R3.10): strict TLS with standard certificate
/// validation, revocation checking and exactly the configured security mode (no fallback),
/// 30 second timeouts, and two phases. Phase 1, connect and authenticate, can only fail with the
/// message provably not sent. Phase 2 tracks the last SMTP step the server confirmed (sender,
/// every recipient): the message content is transmitted only after all recipients are accepted
/// and the server invites the data, so any failure without a definite reply after that point is
/// ambiguous and becomes Unknown (never retried). Every outcome goes through
/// <see cref="SmtpOutcomeClassifier"/>, which also redacts the response text.
/// This is the only class that decrypts a sender password (design, Security).
/// </summary>
public class OutreachMailSender : IOutreachMailSender
{
    private const int TimeoutMilliseconds = 30_000;

    private readonly ISenderPasswordProtector _passwordProtector;
    private readonly ILogger<OutreachMailSender> _logger;

    public OutreachMailSender(ISenderPasswordProtector passwordProtector, ILogger<OutreachMailSender> logger)
    {
        _passwordProtector = passwordProtector;
        _logger = logger;
    }

    public async Task<OutreachSendResult> SendAsync(SenderAccount sender, BuiltOutreachMessage message, CancellationToken cancellationToken)
    {
        if (!_passwordProtector.TryUnprotect(sender.PasswordCipher, out var password))
            return OutreachSendResult.PasswordUnavailable();

        using var client = new TrackingSmtpClient(message.Recipients.Count)
        {
            Timeout = TimeoutMilliseconds,
            CheckCertificateRevocation = true,
            // EHLO names the sender's domain instead of the machine name.
            LocalDomain = EmailAddressHelper.GetDomain(EmailAddressHelper.Normalize(sender.FromAddress))
        };

        // ---- Phase 1: connect and authenticate. Nothing can have been sent.
        var phaseOne = await ConnectAndAuthenticateAsync(client, sender, password, cancellationToken);
        if (phaseOne != null)
            return Finish(phaseOne);

        // ---- Phase 2: submit.
        SmtpAttemptResult attempt;
        try
        {
            // R34.5: with a bounce address the envelope sender (MAIL FROM) is that address; no Sender header is added.
            var response = string.IsNullOrEmpty(message.EnvelopeSender)
                ? await client.SendAsync(message.Mime, cancellationToken)
                : await client.SendAsync(message.Mime, MailboxAddress.Parse(message.EnvelopeSender),
                    message.Recipients.Select(MailboxAddress.Parse).ToList(), cancellationToken);
            attempt = new SmtpAttemptResult(SendStep.Accepted, true, 250, response);
        }
        catch (SmtpCommandException ex)
        {
            // A definite reply. The step tells the classifier whether it came before or after the data.
            var step = ex.ErrorCode switch
            {
                SmtpErrorCode.SenderNotAccepted => SendStep.Sender,
                SmtpErrorCode.RecipientNotAccepted => SendStep.Recipient,
                SmtpErrorCode.MessageNotAccepted => SendStep.Data,
                _ => client.AreAllRecipientsAccepted ? SendStep.Data : client.StepReached
            };
            attempt = new SmtpAttemptResult(step, false, (int)ex.StatusCode, ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No definite reply. Before every recipient was accepted the content was never sent;
            // after that it may have been, so the classifier makes it ambiguous (Unknown).
            var step = client.AreAllRecipientsAccepted ? SendStep.Data : client.StepReached;
            attempt = new SmtpAttemptResult(step, false, null, Describe(ex, "during submission"));
            _logger.LogWarning("Outreach submission through sender account {SenderAccountId} ended without a reply at step {Step}: {Type}",
                sender.Id, step, ex.GetType().Name);
        }

        await SafeDisconnectAsync(client);
        return Finish(attempt);
    }

    /// <summary>Returns null when connected and authenticated; otherwise the attempt that ended phase 1.</summary>
    private static async Task<SmtpAttemptResult?> ConnectAndAuthenticateAsync(SmtpClient client, SenderAccount sender,
        string password, CancellationToken cancellationToken)
    {
        var options = sender.SecurityMode == SmtpSecurityMode.SslOnConnect
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls;

        try
        {
            await client.ConnectAsync(sender.Host, sender.Port, options, cancellationToken);
        }
        catch (SmtpCommandException ex)
        {
            return new SmtpAttemptResult(SendStep.Connect, false, (int)ex.StatusCode, ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new SmtpAttemptResult(SendStep.Connect, false, null, Describe(ex, "while connecting"));
        }

        if (sender.SecurityMode == SmtpSecurityMode.StartTls && !client.IsSecure)
        {
            await SafeDisconnectAsync(client);
            return new SmtpAttemptResult(SendStep.Connect, false, null, "The server did not upgrade the connection with STARTTLS.");
        }

        try
        {
            await client.AuthenticateAsync(sender.Username, password, cancellationToken);
            return null;
        }
        catch (AuthenticationException ex)
        {
            await SafeDisconnectAsync(client);
            return new SmtpAttemptResult(SendStep.Authenticate, false, null, "The mail server refused the username or password.",
                IsAuthenticationFailure: true);
        }
        catch (SmtpCommandException ex)
        {
            await SafeDisconnectAsync(client);
            return new SmtpAttemptResult(SendStep.Authenticate, false, (int)ex.StatusCode, ex.Message,
                IsAuthenticationFailure: (int)ex.StatusCode is 535 or 534 or 530);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await SafeDisconnectAsync(client);
            return new SmtpAttemptResult(SendStep.Authenticate, false, null, Describe(ex, "during authentication"));
        }
    }

    private static OutreachSendResult Finish(SmtpAttemptResult attempt) =>
        new(attempt with { ResponseText = SmtpOutcomeClassifier.Redact(attempt.ResponseText) }, SmtpOutcomeClassifier.Classify(attempt));

    /// <summary>A short, secret-free description of a non-SMTP failure (the exception text may name hosts or paths).</summary>
    private static string Describe(Exception ex, string where) => ex switch
    {
        SslHandshakeException => $"TLS handshake failed {where}: the certificate is not valid for this host.",
        OperationCanceledException => $"Timed out or cancelled {where}.",
        TimeoutException => $"Timed out {where}.",
        System.Net.Sockets.SocketException => $"The mail server could not be reached {where}.",
        System.IO.IOException => $"The connection was lost {where}.",
        NotSupportedException => $"The server does not offer the configured security mode {where}.",
        ServiceNotConnectedException => $"The connection was closed {where}.",
        ProtocolException or SmtpProtocolException => $"The server broke the SMTP protocol {where}.",
        _ => $"{ex.GetType().Name} {where}."
    };

    private static async Task SafeDisconnectAsync(SmtpClient client)
    {
        try
        {
            if (client.IsConnected)
                await client.DisconnectAsync(true);
        }
        catch (Exception ex)
        {
            // The outcome is already decided; a failed QUIT changes nothing.
        }
    }

    /// <summary>Records the last SMTP step the server confirmed, so a failure can be placed before or after the data.</summary>
    private sealed class TrackingSmtpClient : SmtpClient
    {
        private readonly int _recipientCount;
        private int _acceptedRecipients;

        public TrackingSmtpClient(int recipientCount)
        {
            _recipientCount = recipientCount;
        }

        public SendStep StepReached { get; private set; } = SendStep.Sender;

        /// <summary>True once the server accepted every recipient: from here the content may be transmitted.</summary>
        public bool AreAllRecipientsAccepted => _recipientCount > 0 && _acceptedRecipients >= _recipientCount;

        protected override void OnSenderAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
        {
            StepReached = SendStep.Recipient;
            base.OnSenderAccepted(message, mailbox, response);
        }

        protected override void OnRecipientAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
        {
            _acceptedRecipients++;
            if (AreAllRecipientsAccepted)
                StepReached = SendStep.Data;
            base.OnRecipientAccepted(message, mailbox, response);
        }
    }
}
