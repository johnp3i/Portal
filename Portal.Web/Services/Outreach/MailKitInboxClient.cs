using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using MimeKit.Utils;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Services.Outreach;

/// <summary>
/// Reads a reply mailbox folder with MailKit (R34.8, R34.9). Standard certificate validation, the configured security
/// mode with no fallback, the folder opened READ-ONLY, headers fetched with PEEK. Only a delivery status report is
/// downloaded in full, to read its status fields and the Message-ID of the returned original; its text is not kept.
/// Nothing is flagged, moved, copied or deleted. Error text never contains the password or message content.
/// </summary>
public class MailKitInboxClient : IInboxClient
{
    private const int TimeoutMilliseconds = 30_000;
    private static readonly Regex ReturnedMessageIdPattern = new(@"(?im)^Message-ID:\s*(<[^<>\s]+>)", RegexOptions.Compiled);

    public async Task<InboxReadResult> ReadAsync(InboxReadRequest request, CancellationToken cancellationToken)
    {
        using var client = new ImapClient
        {
            Timeout = TimeoutMilliseconds,
            CheckCertificateRevocation = true
        };

        var options = request.SecurityMode == SmtpSecurityMode.SslOnConnect ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;

        try
        {
            await client.ConnectAsync(request.Host, request.Port, options, cancellationToken);
            if (request.SecurityMode == SmtpSecurityMode.StartTls && !client.IsSecure)
            {
                await SafeDisconnectAsync(client);
                return InboxReadResult.Failed(SmtpTestFailureKind.SecurityMode, "The server did not upgrade the connection with STARTTLS.");
            }

            await client.AuthenticateAsync(request.Username, request.Password, cancellationToken);
        }
        catch (SslHandshakeException ex)
        {
            return InboxReadResult.Failed(SmtpTestFailureKind.Certificate, "The server certificate is not valid for this host.");
        }
        catch (AuthenticationException ex)
        {
            await SafeDisconnectAsync(client);
            return InboxReadResult.Failed(SmtpTestFailureKind.Authentication, "The mail server refused the username or password.");
        }
        catch (NotSupportedException ex)
        {
            return InboxReadResult.Failed(SmtpTestFailureKind.SecurityMode, "The server does not offer the configured security mode.");
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return InboxReadResult.Failed(SmtpTestFailureKind.Timeout, "The mail server did not answer in time.");
        }
        catch (Exception ex) when (ex is TimeoutException or System.IO.IOException or System.Net.Sockets.SocketException
                                       or ProtocolException or ImapProtocolException or ImapCommandException)
        {
            await SafeDisconnectAsync(client);
            return InboxReadResult.Failed(SmtpTestFailureKind.Connectivity, "The mail server could not be reached.");
        }

        try
        {
            var folder = string.Equals(request.FolderName, "INBOX", StringComparison.OrdinalIgnoreCase)
                ? client.Inbox
                : await client.GetFolderAsync(request.FolderName, cancellationToken);
            await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

            var uidValidity = (long)folder.UidValidity;
            long highest;
            if (folder.UidNext.HasValue)
            {
                highest = (long)folder.UidNext.Value.Id - 1;
            }
            else
            {
                // Some servers do not report UIDNEXT on open; then the highest UID in the folder is the position.
                var all = await folder.SearchAsync(SearchQuery.All, cancellationToken);
                highest = all.Count == 0 ? 0 : all.Max(id => (long)id.Id);
            }

            // First read, or the folder was renumbered: start from the end; never process old mail in bulk.
            if (request.AfterUid == null || request.ExpectedUidValidity != uidValidity)
            {
                await folder.CloseAsync(false, cancellationToken);
                await SafeDisconnectAsync(client);
                return new InboxReadResult(true, SmtpTestFailureKind.None, null, uidValidity, highest, true, Array.Empty<InboxFetchedMessage>());
            }

            var messages = new List<InboxFetchedMessage>();
            var after = request.AfterUid.Value;
            if (highest > after)
            {
                var range = new UniqueIdRange(new UniqueId((uint)(after + 1)), new UniqueId((uint)highest));
                var found = await folder.SearchAsync(SearchQuery.Uids(range), cancellationToken);
                foreach (var uid in found.Where(id => id.Id > after).OrderBy(id => id.Id).Take(request.MaxMessages))
                    messages.Add(new InboxFetchedMessage(uid.Id, await ReadFactsAsync(folder, uid, cancellationToken)));
            }

            await folder.CloseAsync(false, cancellationToken);
            await SafeDisconnectAsync(client);
            return new InboxReadResult(true, SmtpTestFailureKind.None, null, uidValidity, highest, false, messages);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return InboxReadResult.Failed(SmtpTestFailureKind.Timeout, "The mail server did not answer in time.");
        }
        catch (Exception ex) when (ex is TimeoutException or System.IO.IOException or ProtocolException or ImapProtocolException
                                       or ImapCommandException or FolderNotFoundException)
        {
            return InboxReadResult.Failed(SmtpTestFailureKind.Connectivity, "The folder could not be read.");
        }
    }

    private static async Task<InboundMessageFacts> ReadFactsAsync(IMailFolder folder, UniqueId uid, CancellationToken cancellationToken)
    {
        HeaderList headers;
        try
        {
            headers = await folder.GetHeadersAsync(uid, cancellationToken); // BODY.PEEK[HEADER]: no flag changes
        }
        catch (Exception ex) when (ex is ImapCommandException or MessageNotFoundException)
        {
            // Deleted meanwhile or unreadable: seen without facts, so the folder is never blocked by it.
            return new InboundMessageFacts { ReceivedAtUtc = DateTime.UtcNow };
        }

        DateTime receivedUtc = DateTime.UtcNow;
        if (headers[HeaderId.Date] is { } dateText && DateUtils.TryParse(dateText, out var date))
            receivedUtc = date.UtcDateTime;

        string? from = null;
        if (headers[HeaderId.From] is { } fromText && InternetAddressList.TryParse(fromText, out var addresses))
            from = addresses.Mailboxes.FirstOrDefault()?.Address;

        var facts = new InboundMessageFacts
        {
            MessageId = headers[HeaderId.MessageId],
            InReplyTo = headers[HeaderId.InReplyTo],
            References = InboundClassifier.ExtractMessageIds(headers[HeaderId.References]),
            FromAddress = from,
            AutoSubmitted = headers["Auto-Submitted"],
            Precedence = headers[HeaderId.Precedence],
            HasAutoReplyHeader = headers.Contains("X-Autoreply") || headers.Contains("X-Autorespond"),
            ReceivedAtUtc = receivedUtc
        };

        if (!IsDeliveryStatusReport(headers[HeaderId.ContentType]))
            return facts;

        try
        {
            var message = await folder.GetMessageAsync(uid, cancellationToken); // BODY.PEEK[]: no flag changes
            return facts with { DeliveryStatus = ReadDeliveryStatus(message, out var returnedIds), ReturnedMessageIds = returnedIds };
        }
        catch (Exception ex) when (ex is ImapCommandException or MessageNotFoundException or FormatException)
        {
            return facts;
        }
    }

    private static bool IsDeliveryStatusReport(string? contentTypeHeader) =>
        contentTypeHeader != null
        && ContentType.TryParse(contentTypeHeader, out var type)
        && type.IsMimeType("multipart", "report")
        && string.Equals(type.Parameters["report-type"], "delivery-status", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads Action, Status and Diagnostic-Code and the Message-IDs of the returned original; nothing else is kept.</summary>
    private static InboundDeliveryStatus ReadDeliveryStatus(MimeMessage message, out IReadOnlyList<string> returnedIds)
    {
        string? action = null, status = null, diagnostic = null;
        var ids = new List<string>();

        foreach (var part in message.BodyParts)
        {
            if (part is MessageDeliveryStatus report)
            {
                foreach (var group in report.StatusGroups)
                {
                    if (action == null && group.Contains("Action")) action = group["Action"];
                    if (status == null && group.Contains("Status")) status = group["Status"];
                    if (diagnostic == null && group.Contains("Diagnostic-Code")) diagnostic = group["Diagnostic-Code"];
                }
            }
            else if (part is MessagePart original)
            {
                if (original.Message?.MessageId is { Length: > 0 } id)
                    ids.Add(id.Trim('<', '>'));
            }
            else if (part is TextPart text && text.ContentType.IsMimeType("text", "rfc822-headers"))
            {
                foreach (Match match in ReturnedMessageIdPattern.Matches(text.Text ?? string.Empty))
                    ids.Add(match.Groups[1].Value.Trim('<', '>'));
            }
        }

        returnedIds = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new InboundDeliveryStatus(action, status, diagnostic);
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
            // The result is already decided; a failed LOGOUT changes nothing.
        }
    }
}
