using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>A piece of subject or body text that blocks approval (R18.8).</summary>
/// <param name="Field">"Subject" or "Body".</param>
/// <param name="Kind">"link", "web address" or "email address".</param>
/// <param name="Text">The offending text as it appears.</param>
public record ForbiddenTextMatch(string Field, string Kind, string Text);

/// <summary>
/// Pure text rules for outreach content (no I/O): the Content_Hash bound to an approval, the
/// subject and body limits (R10.4) and the detection of links, web addresses and email addresses
/// that the research text must not contain (R18.8).
/// </summary>
public static class OutreachTextRules
{
    public const int MaxSubjectLength = 200;
    public const int MaxBodyLength = 10_000;

    private const RegexOptions Options = RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private static readonly Regex SchemeLink = new(@"\b(?:https?|ftp)://\S+|\bwww\.\S+", Options);

    private static readonly Regex EmailAddress = new(@"[a-z0-9._%+\-]+@[a-z0-9\-]+(?:\.[a-z0-9\-]+)+", Options);

    // Bare domains such as example.co.uk or chaplin.events. A fixed top-level domain list keeps
    // ordinary prose ("end.Next", "v1.2", "e.g.") from being flagged; TLDs that are common English words
    // (it, in, at, no, to, me, be) are left out because a missing space after a full stop would match them.
    private static readonly Regex BareDomain = new(
        @"\b[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?)*\." +
        @"(?:com|net|org|info|biz|io|co|uk|eu|cy|fr|us|de|es|nl|ie|gr|ch|pt|se|dk|fi|pl|ca|au|nz|" +
        @"app|dev|ai|tv|events|event|online|site|website|store|shop|tech|cloud|agency|studio|design|digital|" +
        @"email|link|ly|gl|xyz|global|world|london|wedding|services|solutions|company|business|pro|ltd|plc)\b(?:/\S*)?",
        Options);

    /// <summary>
    /// SHA-256 (lower-case hex) of UTF-8(subject + "\n" + body) with CRLF and CR normalised to LF.
    /// The product link, signature and footer are not part of the hash.
    /// </summary>
    public static string ComputeContentHash(string subject, string body)
    {
        var text = NormalizeLineEndings(subject) + "\n" + NormalizeLineEndings(body);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string NormalizeLineEndings(string? text) =>
        (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>
    /// Limit violations of an edited or imported draft (R10.4): empty or over-long subject and body,
    /// and line breaks in the subject (they would break the mail header). Empty list means valid.
    /// </summary>
    public static IReadOnlyList<string> ValidateLengths(string? subject, string? body)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(subject))
            errors.Add("The subject is empty.");
        else if (subject.Length > MaxSubjectLength)
            errors.Add($"The subject is longer than {MaxSubjectLength} characters ({subject.Length}).");
        else if (subject.Contains('\n') || subject.Contains('\r'))
            errors.Add("The subject must be a single line.");

        if (string.IsNullOrWhiteSpace(body))
            errors.Add("The body is empty.");
        else if (body.Length > MaxBodyLength)
            errors.Add($"The body is longer than {MaxBodyLength:N0} characters ({body.Length:N0}).");

        return errors;
    }

    /// <summary>Every link, web address and email address in the subject and body, in order of appearance.</summary>
    public static IReadOnlyList<ForbiddenTextMatch> FindForbiddenText(string? subject, string? body)
    {
        var matches = new List<ForbiddenTextMatch>();
        Scan("Subject", subject, matches);
        Scan("Body", body, matches);
        return matches;
    }

    private static void Scan(string field, string? text, List<ForbiddenTextMatch> matches)
    {
        if (string.IsNullOrEmpty(text))
            return;

        // Track covered ranges so "https://www.example.com" is reported once, not three times.
        var covered = new List<(int Start, int End)>();

        void Add(Regex pattern, string kind)
        {
            foreach (Match match in pattern.Matches(text))
            {
                var start = match.Index;
                var end = match.Index + match.Length;
                if (covered.Any(range => start < range.End && end > range.Start))
                    continue;
                covered.Add((start, end));
                matches.Add(new ForbiddenTextMatch(field, kind, match.Value.TrimEnd('.', ',', ';', ':', ')', '!', '?')));
            }
        }

        Add(SchemeLink, "link");
        Add(EmailAddress, "email address");
        Add(BareDomain, "web address");
    }
}