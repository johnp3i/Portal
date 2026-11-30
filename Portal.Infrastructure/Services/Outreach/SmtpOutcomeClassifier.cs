using System.Text.RegularExpressions;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>What happened in one SMTP attempt, described without MailKit types.</summary>
/// <param name="StepReached">The last step started; Data means the DATA command (message content) began.</param>
/// <param name="IsSuccess">The server accepted the message.</param>
/// <param name="SmtpReplyCode">The SMTP reply code when the server answered with one.</param>
/// <param name="ResponseText">Server response or error text (redacted before storing).</param>
/// <param name="IsAuthenticationFailure">Authentication was refused (with or without a reply code).</param>
public record SmtpAttemptResult(
    SendStep StepReached,
    bool IsSuccess,
    int? SmtpReplyCode = null,
    string? ResponseText = null,
    bool IsAuthenticationFailure = false);

public enum SmtpOutcomeKind
{
    /// <summary>Server accepted the message.</summary>
    Accepted,

    /// <summary>Before data, no SMTP reply (connect, TLS, timeout): provably not sent, default transient retry.</summary>
    Unaccepted,

    /// <summary>The server answered with a definite refusal; the Delivery_Failure_Rules decide.</summary>
    Rejected,

    /// <summary>After message data started without a definite reply: may have been sent. Unknown, never retried.</summary>
    Ambiguous
}

/// <param name="IsRetryPermitted">
/// Whether any automatic retry may be considered. Only before message data started (R33.6);
/// a definite refusal after data is final and never retried automatically.
/// </param>
public record SmtpOutcome(SmtpOutcomeKind Kind, bool IsRetryPermitted, int? SmtpReplyCode, string? RedactedResponse);

/// <summary>
/// Pure mapping from how far an SMTP attempt got to its outcome (R16.3 to R16.7, R33.6). Anything
/// after message data started without a definite server reply is ambiguous and becomes
/// Unknown_Status; nothing ambiguous is ever retried.
/// </summary>
public static class SmtpOutcomeClassifier
{
    public const int MaxResponseLength = 500;

    // "password=...", "pwd: ...", "token ...", "AUTH PLAIN <base64>" and long base64-like runs.
    private static readonly Regex SecretAfterKeyword = new(
        @"(?i)\b(pass(?:word)?|pwd|secret|token|apikey|api[_-]?key|auth(?:orization)?(?:\s+(?:plain|login|xoauth2|cram-md5))?)\b(\s*[:=]?\s*)(\S+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LongOpaqueToken = new(@"[A-Za-z0-9+/_\-]{32,}={0,2}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static SmtpOutcome Classify(SmtpAttemptResult attempt)
    {
        var redacted = Redact(attempt.ResponseText);

        if (attempt.IsSuccess)
            return new SmtpOutcome(SmtpOutcomeKind.Accepted, false, attempt.SmtpReplyCode, redacted);

        var dataStarted = attempt.StepReached >= SendStep.Data;
        var hasDefiniteReply = attempt.SmtpReplyCode is >= 400 and <= 599;

        if (dataStarted)
        {
            // A 4xx/5xx reply to the message itself is a definite refusal, but it is never retried
            // automatically (conservative reading of R16.4). Anything else after data is ambiguous.
            return hasDefiniteReply
                ? new SmtpOutcome(SmtpOutcomeKind.Rejected, false, attempt.SmtpReplyCode, redacted)
                : new SmtpOutcome(SmtpOutcomeKind.Ambiguous, false, attempt.SmtpReplyCode, redacted);
        }

        if (hasDefiniteReply)
            return new SmtpOutcome(SmtpOutcomeKind.Rejected, true, attempt.SmtpReplyCode, redacted);

        if (attempt.IsAuthenticationFailure)
        {
            // Refused credentials without a reply code: treat as the standard 535 so the
            // authentication rule (Pause sender, no retry) applies (R16.5).
            return new SmtpOutcome(SmtpOutcomeKind.Rejected, true, 535, redacted);
        }

        return new SmtpOutcome(SmtpOutcomeKind.Unaccepted, true, null, redacted);
    }

    /// <summary>
    /// Removes credential-like values and opaque tokens from provider text and truncates it to
    /// 500 characters (R16.1, R16.10). Returns null for null or blank input.
    /// </summary>
    public static string? Redact(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var result = SecretAfterKeyword.Replace(text, match => match.Groups[1].Value + match.Groups[2].Value + "[redacted]");
        result = LongOpaqueToken.Replace(result, "[redacted]");
        result = result.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return result.Length > MaxResponseLength ? result[..MaxResponseLength] : result;
    }
}