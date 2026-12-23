using MimeKit;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Portal.Web.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 9.3: headers and threading of outreach messages (R19.1 to R19.6, R23.1, R23.2).
/// </summary>
public class OutreachMessageBuilderTests
{
    private const string OptOutUrl = "https://portal.example/o/abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG";

    [Fact]
    public void MessageId_UsesTheSenderDomain_NeverTheMachineName_AndMatchesTheReturnedValue()
    {
        var built = OutreachMessageBuilder.Build(Input());

        Assert.EndsWith("@pro.example", built.MessageId);
        // The domain part must never be the machine name. The random left part is not checked: a
        // short machine name such as "PC" can appear in it by chance.
        var domain = built.MessageId[(built.MessageId.LastIndexOf('@') + 1)..];
        Assert.False(domain.StartsWith(Environment.MachineName + ".", StringComparison.OrdinalIgnoreCase)
                     || domain.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase), domain);
        Assert.Equal(built.MessageId, built.Mime.MessageId);
        Assert.Equal("<" + built.MessageId + ">", built.Mime.Headers[HeaderId.MessageId]);
    }

    [Fact]
    public void MessageId_IsUniquePerBuild_AndAStoredValueIsReused()
    {
        var first = OutreachMessageBuilder.Build(Input()).MessageId;
        var second = OutreachMessageBuilder.Build(Input()).MessageId;
        Assert.NotEqual(first, second);

        var stored = Input(message => message.MessageIdHeader = "<stored.1@pro.example>");
        var built = OutreachMessageBuilder.Build(stored);
        Assert.Equal("stored.1@pro.example", built.MessageId);
        Assert.Equal("stored.1@pro.example", built.Mime.MessageId);
    }

    [Fact]
    public void FollowUp_ThreadsOnTheInitialMessageId_AndReusesItsSubjectUnchanged()
    {
        var initial = Message(sequence: 1);
        initial.Subject = "Speaker coordination at Acme";
        initial.MessageIdHeader = "initial.42@pro.example";

        var input = Input(message => message.MessageSequence = 2, composedSubject: "Following up") with { InitialMessage = initial };
        var built = OutreachMessageBuilder.Build(input);

        Assert.Equal("initial.42@pro.example", built.Mime.InReplyTo);
        Assert.Equal(new[] { "initial.42@pro.example" }, built.Mime.References.ToArray());
        Assert.Equal("Speaker coordination at Acme", built.Mime.Subject);
        Assert.NotEqual(initial.MessageIdHeader, built.MessageId);
    }

    [Fact]
    public void FollowUp_WithoutStoredInitialMessageId_HasNoThreadingHeaders_AndItsOwnSubject()
    {
        var initial = Message(sequence: 1);
        initial.Subject = "Speaker coordination at Acme";
        initial.MessageIdHeader = null;

        var input = Input(message => message.MessageSequence = 2, composedSubject: "Following up") with { InitialMessage = initial };
        var built = OutreachMessageBuilder.Build(input);

        Assert.Null(built.Mime.InReplyTo);
        Assert.Empty(built.Mime.References);
        Assert.False(built.Mime.Headers.Contains(HeaderId.InReplyTo));
        Assert.False(built.Mime.Headers.Contains(HeaderId.References));
        Assert.Equal("Following up", built.Mime.Subject);
    }

    [Fact]
    public void InitialMessage_HasNoThreadingHeaders()
    {
        var built = OutreachMessageBuilder.Build(Input());

        Assert.Null(built.Mime.InReplyTo);
        Assert.Empty(built.Mime.References);
    }

    [Fact]
    public void ListUnsubscribe_HasExactlyOneHttpsUrlAndOneMailto_AndOneClickPost()
    {
        var built = OutreachMessageBuilder.Build(Input());

        var value = built.Mime.Headers["List-Unsubscribe"];
        var parts = value.Split(',').Select(part => part.Trim()).ToList();
        Assert.Equal(2, parts.Count);
        Assert.Single(parts, part => part.StartsWith("<https://") && part.EndsWith(">"));
        Assert.Single(parts, part => part.StartsWith("<mailto:") && part.EndsWith(">"));
        Assert.Contains("<" + OptOutUrl + ">", parts);
        Assert.Contains("<mailto:privacy@3inventors.example?subject=unsubscribe>", parts);
        Assert.Equal("List-Unsubscribe=One-Click", built.Mime.Headers["List-Unsubscribe-Post"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://portal.example/o/token")]
    [InlineData("not a url")]
    public void MissingOrNonHttpsOptOutUrl_BlocksTheBuild(string? optOutUrl)
    {
        var input = Input() with { OptOutUrl = optOutUrl! };

        var error = Assert.Throws<OutreachBuildException>(() => OutreachMessageBuilder.Build(input));
        Assert.Contains("opt-out", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-address")]
    public void MissingContactEmail_BlocksTheBuild(string? contactEmail)
    {
        var input = Input() with { ContactEmail = contactEmail };

        var error = Assert.Throws<OutreachBuildException>(() => OutreachMessageBuilder.Build(input));
        Assert.Contains("mailto", error.Message);
    }

    [Fact]
    public void DryRunMessage_IsAddressedOnlyToTheTestMailboxes()
    {
        var input = Input(message => message.IsDryRun = true) with
        {
            TestMailboxes = new[] { "Tester@Internal.example", "second@internal.example", "tester@internal.example" }
        };

        var built = OutreachMessageBuilder.Build(input);

        var to = built.Mime.To.Mailboxes.Select(m => m.Address).ToList();
        Assert.Equal(new[] { "tester@internal.example", "second@internal.example" }, to);
        Assert.Equal(to, built.Recipients);
        Assert.DoesNotContain("jane.doe@acme.example", to);
        Assert.Empty(built.Mime.Cc);
        Assert.Empty(built.Mime.Bcc);

        // Same header rules as a real message (R23.2).
        Assert.EndsWith("@pro.example", built.MessageId);
        Assert.NotNull(built.Mime.Headers["List-Unsubscribe"]);
    }

    [Fact]
    public void DryRunMessage_WithoutTestMailboxes_BlocksTheBuild()
    {
        var input = Input(message => message.IsDryRun = true);

        Assert.Throws<OutreachBuildException>(() => OutreachMessageBuilder.Build(input));
    }

    [Fact]
    public void RealMessage_GoesOnlyToTheProspect_FromTheSender_WithReplyTo()
    {
        var built = OutreachMessageBuilder.Build(Input());

        Assert.Equal(new[] { "jane.doe@acme.example" }, built.Mime.To.Mailboxes.Select(m => m.Address));
        var from = Assert.Single(built.Mime.From.Mailboxes);
        Assert.Equal("sender@pro.example", from.Address);
        Assert.Equal("John Smith", from.Name);
        Assert.Equal("replies@pro.example", Assert.Single(built.Mime.ReplyTo.Mailboxes).Address);
    }

    private static ReplyMailbox SeparateMailbox(ReplyMailboxStatus status, bool isBounce) => new()
    {
        Mode = ReplyMailboxMode.Separate,
        Status = status,
        ReplyAddress = "Inbox@Replies.Example",
        IsBounceAddress = isBounce
    };

    [Fact]
    public void ApprovedSeparateReplyMailbox_BecomesTheReplyTo_WithoutAnEnvelopeSenderUnlessBounceIsOn()
    {
        var built = OutreachMessageBuilder.Build(Input() with { ReplyMailbox = SeparateMailbox(ReplyMailboxStatus.Approved, isBounce: false) });

        Assert.Equal("inbox@replies.example", Assert.Single(built.Mime.ReplyTo.Mailboxes).Address);
        Assert.Null(built.EnvelopeSender);
    }

    [Fact]
    public void ApprovedSeparateReplyMailbox_WithBounceOn_SetsTheEnvelopeSender_AndNoSenderHeader()
    {
        var built = OutreachMessageBuilder.Build(Input() with { ReplyMailbox = SeparateMailbox(ReplyMailboxStatus.Approved, isBounce: true) });

        Assert.Equal("inbox@replies.example", built.EnvelopeSender);
        Assert.Null(built.Mime.Sender);
        Assert.Equal("sender@pro.example", Assert.Single(built.Mime.From.Mailboxes).Address);
    }

    [Theory]
    [InlineData(ReplyMailboxStatus.PendingApproval)]
    [InlineData(ReplyMailboxStatus.Failing)]
    public void ASeparateReplyMailboxThatIsNotApproved_ChangesNothing(ReplyMailboxStatus status)
    {
        var built = OutreachMessageBuilder.Build(Input() with { ReplyMailbox = SeparateMailbox(status, isBounce: true) });

        Assert.Equal("replies@pro.example", Assert.Single(built.Mime.ReplyTo.Mailboxes).Address);
        Assert.Null(built.EnvelopeSender);
    }

    [Fact]
    public void ASameAsSenderReplyMailbox_ChangesNothing()
    {
        var mailbox = new ReplyMailbox { Mode = ReplyMailboxMode.SameAsSender, Status = ReplyMailboxStatus.Approved, IsBounceAddress = true };
        var built = OutreachMessageBuilder.Build(Input() with { ReplyMailbox = mailbox });

        Assert.Equal("replies@pro.example", Assert.Single(built.Mime.ReplyTo.Mailboxes).Address);
        Assert.Null(built.EnvelopeSender);
    }

    [Fact]
    public void Body_IsMultipartAlternative_WithThePlainTextAndHtmlFromTheComposer()
    {
        var input = Input();
        var built = OutreachMessageBuilder.Build(input);

        var alternative = Assert.IsType<MultipartAlternative>(built.Mime.Body);
        Assert.Equal(2, alternative.Count);
        // MimeKit stores text parts with CRLF line endings, as SMTP requires; the content is unchanged.
        Assert.Equal(input.Composed.PlainTextBody, built.Mime.TextBody.Replace("\r\n", "\n"));
        Assert.Equal(input.Composed.HtmlBody, built.Mime.HtmlBody.Replace("\r\n", "\n"));
        Assert.Empty(built.Mime.Attachments);
    }

    // ------------------------------------------------------------------ helpers

    private static OutreachBuildInput Input(Action<OutreachMessage>? change = null, string composedSubject = "Speaker coordination at Acme")
    {
        var message = Message(sequence: 1);
        change?.Invoke(message);

        return new OutreachBuildInput
        {
            Message = message,
            Sender = new SenderAccount
            {
                Id = 1,
                BusinessId = 1,
                Host = "mail.pro.example",
                Port = 465,
                SecurityMode = SmtpSecurityMode.SslOnConnect,
                Username = "sender@pro.example",
                FromAddress = "Sender@Pro.example",
                DisplayName = "John Smith",
                ReplyToAddress = "replies@pro.example",
                TimeZoneId = "Europe/London",
                Signature = "John Smith"
            },
            Composed = new ComposedOutreachMessage(composedSubject,
                "Hello Jane,\n\nShort note.\n\n--\nFooter\n",
                "<p>Hello Jane,</p><p>Short note.</p>"),
            OptOutUrl = OptOutUrl,
            ContactEmail = "privacy@3inventors.example"
        };
    }

    private static OutreachMessage Message(byte sequence) => new()
    {
        Id = sequence,
        BusinessId = 1,
        ProspectCampaignId = 1,
        ProspectId = 1,
        MessageSequence = sequence,
        Status = OutreachMessageStatus.Sending,
        RecipientAddress = "jane.doe@acme.example",
        Subject = "Speaker coordination at Acme",
        Body = "Hello Jane,\n\nShort note.",
        OptOutToken = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG"
    };
}
