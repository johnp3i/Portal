using MimeKit;
using MimeKit.Utils;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Services.Outreach;

/// <summary>Everything the builder needs for one message; nothing comes from the import or the AI except subject and body.</summary>
public record OutreachBuildInput
{
    public required OutreachMessage Message { get; init; }
    public required SenderAccount Sender { get; init; }

    /// <summary>Plain text and HTML bodies from <see cref="OutreachMessageComposer.Compose"/>, the same text the Operator approved.</summary>
    public required ComposedOutreachMessage Composed { get; init; }

    /// <summary>The Opt_Out_Token URL of this message (also the footer link). Must be https.</summary>
    public required string OptOutUrl { get; init; }

    /// <summary>Outreach_Profile.ContactEmail, used for the List-Unsubscribe mailto.</summary>
    public string? ContactEmail { get; init; }

    /// <summary>For a follow-up: the initial message of the same Dispatch_Key, if any (R19.3, R19.4).</summary>
    public OutreachMessage? InitialMessage { get; init; }

    /// <summary>For a dry-run message: the campaign's test mailboxes, the only recipients (R23.1).</summary>
    public IReadOnlyList<string> TestMailboxes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The reply mailbox of the sender (R34.4, R34.5). Only a Separate mailbox a Super Admin approved changes
    /// the message: its address becomes the Reply-To, and with the bounce flag also the envelope sender.
    /// </summary>
    public ReplyMailbox? ReplyMailbox { get; init; }
}

/// <summary>
/// The MIME message ready for SMTP, with the Message-ID to store against the row (R19.2).
/// <paramref name="EnvelopeSender"/> is set only when bounces must return to the reply mailbox (R34.5).
/// </summary>
public record BuiltOutreachMessage(MimeMessage Mime, string MessageId, IReadOnlyList<string> Recipients, string? EnvelopeSender = null);

/// <summary>A message that must not be submitted; the dispatcher sets it Failed with this reason (R19.6, R30.6).</summary>
public class OutreachBuildException : Exception
{
    public OutreachBuildException(string message) : base(message) { }
}

/// <summary>
/// Wraps the composer's bodies into a MimeKit message and adds the headers (R18, R19, R23):
/// multipart/alternative with one text/plain and one minimal text/html part; From, display name
/// and Reply-To from the Sender_Account; a Message-ID whose domain is the sender's from-address
/// domain (never the machine name), reused when one is already stored; follow-up threading only
/// when the initial message has a stored Message-ID; List-Unsubscribe with exactly one https URL
/// and one mailto plus List-Unsubscribe-Post One-Click. Dry-run messages go only to the test
/// mailboxes, with the same footer, headers and Message-ID rules. Pure: no I/O.
/// </summary>
public static class OutreachMessageBuilder
{
    public const string ListUnsubscribePostValue = "List-Unsubscribe=One-Click";

    public static BuiltOutreachMessage Build(OutreachBuildInput input)
    {
        var message = input.Message;
        var sender = input.Sender;

        var fromAddress = EmailAddressHelper.Normalize(sender.FromAddress);
        var senderDomain = EmailAddressHelper.GetDomain(fromAddress);
        if (fromAddress == null || !EmailAddressHelper.IsValidFormat(fromAddress) || string.IsNullOrEmpty(senderDomain))
            throw new OutreachBuildException("The sender account has no valid from address.");

        var listUnsubscribe = BuildListUnsubscribe(input.OptOutUrl, input.ContactEmail);
        var recipients = ResolveRecipients(input);

        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(sender.DisplayName?.Trim() ?? string.Empty, fromAddress));
        var replyTo = EmailAddressHelper.Normalize(sender.ReplyToAddress);

        // R34.4: an approved Separate reply mailbox decides where replies go; a pending one changes nothing.
        string? envelopeSender = null;
        if (ReplyMailboxService.IsReplyAddressActive(input.ReplyMailbox))
        {
            var replyAddress = EmailAddressHelper.Normalize(input.ReplyMailbox!.ReplyAddress);
            if (replyAddress != null && EmailAddressHelper.IsValidFormat(replyAddress))
            {
                replyTo = replyAddress;
                if (input.ReplyMailbox.IsBounceAddress)
                    envelopeSender = replyAddress;
            }
        }

        if (replyTo != null && EmailAddressHelper.IsValidFormat(replyTo))
            mime.ReplyTo.Add(MailboxAddress.Parse(replyTo));
        foreach (var recipient in recipients)
            mime.To.Add(MailboxAddress.Parse(recipient));

        // R19.1, R19.2: the domain is the sender's; a stored value is reused so the row and the header always match.
        var messageId = string.IsNullOrWhiteSpace(message.MessageIdHeader)
            ? MimeUtils.GenerateMessageId(senderDomain)
            : message.MessageIdHeader.Trim().Trim('<', '>');
        mime.MessageId = messageId;
        mime.Date = DateTimeOffset.UtcNow;

        // R19.3, R19.4: thread only on a real stored Message-ID; never invent one.
        var initialId = message.MessageSequence == 2 ? input.InitialMessage?.MessageIdHeader?.Trim().Trim('<', '>') : null;
        if (!string.IsNullOrEmpty(initialId))
        {
            mime.InReplyTo = initialId;
            mime.References.Add(initialId);
            mime.Subject = input.InitialMessage!.Subject;
        }
        else
        {
            mime.Subject = input.Composed.Subject;
        }

        mime.Headers.Add("List-Unsubscribe", listUnsubscribe);
        mime.Headers.Add("List-Unsubscribe-Post", ListUnsubscribePostValue);

        var body = new BodyBuilder
        {
            TextBody = input.Composed.PlainTextBody,
            HtmlBody = string.IsNullOrWhiteSpace(input.Composed.HtmlBody) ? null : input.Composed.HtmlBody
        };
        mime.Body = body.ToMessageBody();

        return new BuiltOutreachMessage(mime, messageId, recipients, envelopeSender);
    }

    /// <summary>"&lt;https://...&gt;, &lt;mailto:...?subject=unsubscribe&gt;"; throws when either part cannot be built (R19.5, R19.6).</summary>
    public static string BuildListUnsubscribe(string? optOutUrl, string? contactEmail)
    {
        if (string.IsNullOrWhiteSpace(optOutUrl)
            || !Uri.TryCreate(optOutUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
            throw new OutreachBuildException("The opt-out link is missing or is not an https URL, so List-Unsubscribe cannot be built.");

        var contact = EmailAddressHelper.Normalize(contactEmail);
        if (contact == null || !EmailAddressHelper.IsValidFormat(contact))
            throw new OutreachBuildException("The outreach profile has no valid contact email, so the List-Unsubscribe mailto cannot be built.");

        return $"<{uri.AbsoluteUri}>, <mailto:{contact}?subject=unsubscribe>";
    }

    private static IReadOnlyList<string> ResolveRecipients(OutreachBuildInput input)
    {
        if (input.Message.IsDryRun)
        {
            // R23.1: a dry-run message never goes to the prospect, whatever its recipient snapshot says.
            var mailboxes = input.TestMailboxes
                .Select(EmailAddressHelper.Normalize)
                .Where(address => address != null && EmailAddressHelper.IsValidFormat(address))
                .Select(address => address!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (mailboxes.Count == 0)
                throw new OutreachBuildException("The dry-run campaign has no test mailbox.");
            return mailboxes;
        }

        var recipient = EmailAddressHelper.Normalize(input.Message.RecipientAddress);
        if (recipient == null || !EmailAddressHelper.IsValidFormat(recipient))
            throw new OutreachBuildException("The recipient address is not valid.");
        return new[] { recipient };
    }
}
