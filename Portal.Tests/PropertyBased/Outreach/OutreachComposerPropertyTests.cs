using System.Text.RegularExpressions;
using FsCheck;
using FsCheck.Xunit;
using Portal.Infrastructure.Services.Outreach;
using Xunit;
using Random = System.Random;

namespace Portal.Tests.PropertyBased.Outreach;

/// <summary>
/// Task 7.1: the composer, Content_Hash, text checks and address helpers.
/// Validates: Requirements 7.6, 8.9, 8.10, 18.4, 18.6, 18.8, 18.9.
/// </summary>
public class OutreachComposerPropertyTests
{
    private static readonly string[] Words =
    {
        "event", "planning", "venue", "guests", "schedule", "team", "spring", "launch", "simple", "your",
        "conference", "we", "noticed", "help", "teams", "coordinate", "speakers", "sponsors", "quickly", "today"
    };

    /// <summary>Prose built only from plain words, sentences and paragraphs (no links or addresses).</summary>
    private static string Prose(int seed, int sentences)
    {
        var random = new Random(seed);
        var paragraphs = new List<string>();
        var current = new List<string>();
        for (var i = 0; i < Math.Max(sentences, 1); i++)
        {
            var count = random.Next(3, 10);
            var sentence = string.Join(' ', Enumerable.Range(0, count).Select(_ => Words[random.Next(Words.Length)]));
            current.Add(char.ToUpperInvariant(sentence[0]) + sentence[1..] + ".");
            if (random.Next(4) == 0)
            {
                paragraphs.Add(string.Join(' ', current));
                current.Clear();
            }
        }
        if (current.Count > 0)
            paragraphs.Add(string.Join(' ', current));
        return string.Join(random.Next(2) == 0 ? "\n\n" : "\r\n\r\n", paragraphs);
    }

    private static OutreachComposeInput CompleteInput(string subject, string body, string signature, string? registrationNumber) => new()
    {
        Subject = subject,
        Body = body,
        PlatformName = "Chaplin Pro",
        ProductUrl = "https://pro.chaplin.events/trial",
        Signature = signature,
        LegalEntityName = "3 Inventors Limited",
        RegistrationJurisdiction = "Republic of Cyprus",
        RegisteredOfficeAddress = "18 Michael Karaoli, 2108 Aglantzia, Nicosia, Cyprus",
        CompanyRegistrationNumber = registrationNumber,
        ResearchSourceUrl = "https://example-prospect.co.uk/contact",
        PrivacyNoticeUrl = "https://pro.chaplin.events/privacy/prospecting",
        ContactEmail = "privacy@pro.chaplin.events",
        OptOutUrl = "https://portal.3inventors.com/o/AbCdEf0123456789"
    };

    private static int CountOccurrences(string text, string value) =>
        Regex.Matches(text, Regex.Escape(value)).Count;

    // ------------------------------------------------------------------ composer

    [Property(MaxTest = 200)]
    public bool Composed_ContainsEveryFooterElement_OneProductLink_OneOptOutLink_InOrder(int seed, bool hasNumber)
    {
        var body = Prose(seed, 1 + Math.Abs(seed % 8));
        var signature = "John Chaplin\nFounder";
        var input = CompleteInput("A short note about your events", body, signature, hasNumber ? "HE 123456" : "  ");
        var composed = OutreachMessageComposer.Compose(input);
        var plain = composed.PlainTextBody;

        var footerElements = new[]
        {
            "3 Inventors Limited", "Republic of Cyprus", "18 Michael Karaoli, 2108 Aglantzia, Nicosia, Cyprus",
            "commercial introduction to Chaplin Pro", "https://example-prospect.co.uk/contact",
            "https://portal.3inventors.com/o/AbCdEf0123456789", "reply to this email", "honoured immediately",
            "https://pro.chaplin.events/privacy/prospecting", "privacy@pro.chaplin.events"
        };

        var everyElement = footerElements.All(element => plain.Contains(element));
        var numberRule = hasNumber ? plain.Contains("company number HE 123456") : !plain.Contains("company number");
        var oneProductLink = CountOccurrences(plain, "https://pro.chaplin.events/trial") == 1;
        var oneOptOut = CountOccurrences(plain, "https://portal.3inventors.com/o/") == 1;

        var bodyEnd = plain.IndexOf(OutreachTextRules.NormalizeLineEndings(body).Trim('\n'), StringComparison.Ordinal);
        var productAt = plain.IndexOf("https://pro.chaplin.events/trial", StringComparison.Ordinal);
        var signatureAt = plain.IndexOf("John Chaplin", StringComparison.Ordinal);
        var footerAt = plain.IndexOf("3 Inventors Limited", StringComparison.Ordinal);
        var ordered = bodyEnd == 0 && productAt > bodyEnd && signatureAt > productAt && footerAt > signatureAt;

        return everyElement && numberRule && oneProductLink && oneOptOut && ordered && !plain.Contains('\r');
    }

    [Property(MaxTest = 200)]
    public bool HtmlAndPlainText_CarryTheSameLinks_AndOnlyAllowedTags(int seed)
    {
        var body = Prose(seed, 1 + Math.Abs(seed % 6)) + "\nA <b>bold</b> & \"quoted\" claim.";
        var composed = OutreachMessageComposer.Compose(CompleteInput("Subject", body, "John", null));
        var html = composed.HtmlBody;

        var links = new[]
        {
            "https://pro.chaplin.events/trial", "https://portal.3inventors.com/o/AbCdEf0123456789",
            "https://pro.chaplin.events/privacy/prospecting", "https://example-prospect.co.uk/contact"
        };
        var sameLinks = links.All(link => composed.PlainTextBody.Contains(link) && html.Contains($"href=\"{link}\""));
        var oneOptOutAnchor = CountOccurrences(html, "href=\"https://portal.3inventors.com/o/") == 1;

        var tags = Regex.Matches(html, @"</?([a-zA-Z0-9]+)").Select(match => match.Groups[1].Value.ToLowerInvariant()).Distinct();
        var onlyAllowedTags = tags.All(tag => tag is "p" or "br" or "a");
        var encoded = html.Contains("&lt;b&gt;bold&lt;/b&gt;") && html.Contains("&amp;");
        var sameFooterText = html.Contains("This email is a commercial introduction to Chaplin Pro.")
                             && html.Contains("privacy@pro.chaplin.events");

        return sameLinks && oneOptOutAnchor && onlyAllowedTags && encoded && sameFooterText;
    }

    [Fact]
    public void MissingElements_AreListed_AndComposeRefuses()
    {
        var input = CompleteInput("Subject", "Body", "", null) with
        {
            PrivacyNoticeUrl = null,
            ResearchSourceUrl = "not a url",
            ContactEmail = "nobody",
            OptOutUrl = null
        };

        var missing = OutreachMessageComposer.FindMissingElements(input);

        Assert.Contains("Signature", missing);
        Assert.Contains("Privacy notice URL", missing);
        Assert.Contains("Research source", missing);
        Assert.Contains("Contact email", missing);
        Assert.Contains("Opt-out link", missing);
        Assert.DoesNotContain("Legal entity name", missing);
        Assert.Throws<InvalidOperationException>(() => OutreachMessageComposer.Compose(input));
    }

    [Fact]
    public void CompleteInput_HasNoMissingElements_RegistrationNumberOptional()
    {
        Assert.Empty(OutreachMessageComposer.FindMissingElements(CompleteInput("S", "B", "John", null)));
    }

    // ------------------------------------------------------------------ Content_Hash

    [Property(MaxTest = 200)]
    public bool ContentHash_IgnoresLineEndingStyle(int seed)
    {
        var lf = Prose(seed, 6).Replace("\r\n", "\n");
        var crlf = lf.Replace("\n", "\r\n");
        return OutreachTextRules.ComputeContentHash("Subject", lf) == OutreachTextRules.ComputeContentHash("Subject", crlf);
    }

    [Property(MaxTest = 200)]
    public bool ContentHash_ChangesWhenOneCharacterChanges(int seed, NonNegativeInt position, bool inSubject)
    {
        var subject = "Planning your spring launch";
        var body = Prose(seed, 4);
        var original = OutreachTextRules.ComputeContentHash(subject, body);

        string Mutate(string text)
        {
            var index = position.Get % text.Length;
            var replacement = text[index] == 'x' ? 'y' : 'x';
            return text[..index] + replacement + text[(index + 1)..];
        }

        var changed = inSubject
            ? OutreachTextRules.ComputeContentHash(Mutate(subject), body)
            : OutreachTextRules.ComputeContentHash(subject, Mutate(body));
        return changed != original && original.Length == 64;
    }

    [Fact]
    public void ContentHash_SeparatesSubjectFromBody()
    {
        Assert.NotEqual(OutreachTextRules.ComputeContentHash("ab", "c"), OutreachTextRules.ComputeContentHash("a", "bc"));
    }

    // ------------------------------------------------------------------ text checks

    [Property(MaxTest = 300)]
    public bool PlainProse_IsAccepted(int seed) =>
        OutreachTextRules.FindForbiddenText("Planning your spring launch", Prose(seed, 1 + Math.Abs(seed % 10))).Count == 0;

    [Theory]
    [InlineData("See https://example.com/page for details.", "link")]
    [InlineData("Visit http://example.org today.", "link")]
    [InlineData("Our site www.example.net has more.", "link")]
    [InlineData("Write to info@example.co.uk if useful.", "email address")]
    [InlineData("Have a look at example.co.uk when you can.", "web address")]
    [InlineData("Try chaplin.events this week.", "web address")]
    [InlineData("Details on pro.chaplin.events/trial now.", "web address")]
    public void TextWithLinkOrAddress_IsRejected_AndReported(string body, string kind)
    {
        var matches = OutreachTextRules.FindForbiddenText("Subject", body);

        var match = Assert.Single(matches);
        Assert.Equal("Body", match.Field);
        Assert.Equal(kind, match.Kind);
        Assert.Contains(match.Text, body);
    }

    [Property(MaxTest = 200)]
    public bool AnyInsertedAddress_IsFound(int seed, NonNegativeInt pick)
    {
        var forbidden = new[] { "https://a-site.com/x", "www.venue.co.uk", "hello@studio.events", "bookings.example.com", "example.co.uk" };
        var value = forbidden[pick.Get % forbidden.Length];
        var body = Prose(seed, 3) + " " + value + " " + Prose(seed + 1, 2);
        return OutreachTextRules.FindForbiddenText("Subject", body).Count >= 1;
    }

    [Theory]
    [InlineData("We ended early.Next week works.")]
    [InlineData("Version 1.2 is out, e.g. for venues.")]
    [InlineData("It is 9.30 in the morning.")]
    public void CommonProseWithDots_IsNotFlagged(string body)
    {
        Assert.Empty(OutreachTextRules.FindForbiddenText("Subject", body));
    }

    [Fact]
    public void SubjectWithAddress_IsReportedAgainstSubject()
    {
        var match = Assert.Single(OutreachTextRules.FindForbiddenText("Reply to sales@example.com", "Plain body."));
        Assert.Equal("Subject", match.Field);
    }

    [Fact]
    public void Lengths_RejectEmptyOverLongAndMultilineSubject()
    {
        Assert.Empty(OutreachTextRules.ValidateLengths("Subject", "Body"));
        Assert.Equal(2, OutreachTextRules.ValidateLengths(" ", "").Count);
        Assert.Single(OutreachTextRules.ValidateLengths(new string('s', 201), "Body"));
        Assert.Empty(OutreachTextRules.ValidateLengths(new string('s', 200), new string('b', 10_000)));
        Assert.Single(OutreachTextRules.ValidateLengths("Subject", new string('b', 10_001)));
        Assert.Single(OutreachTextRules.ValidateLengths("Line one\nLine two", "Body"));
    }

    // ------------------------------------------------------------------ addresses

    [Property(MaxTest = 300)]
    public bool Normalize_IsIdempotent(string? value)
    {
        var once = EmailAddressHelper.Normalize(value);
        return EmailAddressHelper.Normalize(once) == once;
    }

    [Theory]
    [InlineData("info@example.co.uk", true)]
    [InlineData("  Sales@Example.COM ", true)]
    [InlineData("first.last+tag@sub.example.events", true)]
    [InlineData("no-at-sign.example.com", false)]
    [InlineData("two@@example.com", false)]
    [InlineData(".lead@example.com", false)]
    [InlineData("a..b@example.com", false)]
    [InlineData("user@localhost", false)]
    [InlineData("user name@example.com", false)]
    [InlineData("", false)]
    public void Format_IsValidated(string email, bool expected)
    {
        Assert.Equal(expected, EmailAddressHelper.IsValidFormat(email));
    }

    [Fact]
    public void Format_RejectsAddressesOver254Characters()
    {
        var domain = string.Join('.', Enumerable.Repeat(new string('d', 60), 5)) + ".com";
        Assert.False(EmailAddressHelper.IsValidFormat("info@" + domain));
    }

    [Theory]
    [InlineData("someone@gmail.com", true)]
    [InlineData("Someone@Outlook.com", true)]
    [InlineData("someone@hotmail.co.uk", true)]
    [InlineData("someone@company.co.uk", false)]
    [InlineData("someone@mail.gmail.com.example", false)]
    public void FreeMailDomains_AreBlocked(string email, bool expected)
    {
        var options = new OutreachOptions();
        Assert.Equal(expected, EmailAddressHelper.IsFreeMailDomain(email, options.GetFreeMailDomains().ToList()));
    }

    [Theory]
    [InlineData("info@venue.co.uk", LocalPartKind.RoleBased)]
    [InlineData("Sales@venue.co.uk", LocalPartKind.RoleBased)]
    [InlineData("hello+events@venue.co.uk", LocalPartKind.RoleBased)]
    [InlineData("maria.georgiou@venue.co.uk", LocalPartKind.Named)]
    [InlineData("john@venue.co.uk", LocalPartKind.Named)]
    public void LocalPart_IsClassified(string email, LocalPartKind expected)
    {
        var options = new OutreachOptions();
        Assert.Equal(expected, EmailAddressHelper.ClassifyLocalPart(email, options.GetRoleBasedLocalParts().ToList()));
    }
}
