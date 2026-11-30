using System.Text.RegularExpressions;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Which criterion a matched rule was selected on (R33.3).</summary>
public enum RuleMatchLevel
{
    None = 0,
    EnhancedStatusCode = 1,
    SmtpReplyCode = 2,
    ResponseText = 3
}

/// <summary>Result of classifying one definite SMTP failure.</summary>
/// <param name="Rule">The matched rule, or null when nothing matched.</param>
/// <param name="EnhancedStatusCode">The enhanced code parsed from the reply text, if any.</param>
public record DeliveryFailureClassification(DeliveryFailureRule? Rule, RuleMatchLevel MatchLevel, string? EnhancedStatusCode)
{
    /// <summary>No active rule matched: the message fails without retry and is shown first in Delivery problems (R33.4).</summary>
    public bool IsUnclassified => Rule == null;

    public bool IsPermanent => Rule?.FailureClass is DeliveryFailureClass.PermanentRecipient or DeliveryFailureClass.PermanentPolicy;

    public DeliveryFailureAction Action => Rule?.Action ?? DeliveryFailureAction.None;

    public bool IsHardBounce => Rule?.IsHardBounce ?? false;
}

/// <summary>Whether to retry after a classified failure, and when.</summary>
public record RetryDecision(bool IsRetry, TimeSpan Delay)
{
    public static readonly RetryDecision NoRetry = new(false, TimeSpan.Zero);
}

/// <summary>
/// Pure rule matching and validation for Delivery_Failure_Rules (R33). No I/O: the caller loads
/// the active rules once per dispatcher cycle and passes them in, so edits apply from the next
/// cycle without a restart (R33.10). Applying a rule's action is DeliveryFailureActionService.
/// Ambiguous outcomes (after message data started) never reach this class (R33.6).
/// </summary>
public static class DeliveryFailureService
{
    public const int MaxReasonNameLength = 100;
    public const int MaxResponseTextPatternLength = 200;

    // RFC 3463 class.subject.detail, for example 5.1.1 or 4.2.2.
    private static readonly Regex EnhancedCodePattern = new(
        @"(?<![\d.])([245])\.(\d{1,3})\.(\d{1,3})(?![\d.])", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex EnhancedCodeFormat = new(@"^[245]\.\d{1,3}\.\d{1,3}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The first enhanced status code in the reply text, or null.</summary>
    public static string? ParseEnhancedStatusCode(string? responseText)
    {
        if (string.IsNullOrEmpty(responseText))
            return null;

        var match = EnhancedCodePattern.Match(responseText);
        return match.Success ? match.Value : null;
    }

    /// <summary>
    /// Picks the rule for a definite failure. A rule matches when every criterion it defines
    /// matches; it belongs to the level of its highest-precedence criterion. The enhanced status
    /// code level is tried first, then the reply code, then the text pattern, and within the first
    /// level that matches the highest priority wins (lowest id on a tie). Inactive rules are ignored.
    /// </summary>
    public static DeliveryFailureClassification Classify(IReadOnlyCollection<DeliveryFailureRule> rules, int? smtpReplyCode, string? responseText)
    {
        var enhanced = ParseEnhancedStatusCode(responseText);
        var text = responseText ?? string.Empty;

        var candidates = rules.Where(rule => rule.IsActive && Matches(rule, smtpReplyCode, enhanced, text)).ToList();

        foreach (var level in new[] { RuleMatchLevel.EnhancedStatusCode, RuleMatchLevel.SmtpReplyCode, RuleMatchLevel.ResponseText })
        {
            var best = candidates
                .Where(rule => LevelOf(rule) == level)
                .OrderByDescending(rule => rule.Priority)
                .ThenBy(rule => rule.Id)
                .FirstOrDefault();
            if (best != null)
                return new DeliveryFailureClassification(best, level, enhanced);
        }

        return new DeliveryFailureClassification(null, RuleMatchLevel.None, enhanced);
    }

    /// <summary>
    /// Retry decision for a classified, demonstrably unaccepted failure. <paramref name="attemptsMade"/>
    /// includes the attempt that just failed. Permanent and unclassified failures never retry; others
    /// retry at most the rule's count and never beyond <paramref name="maxSmtpAttempts"/> attempts in
    /// total, waiting the rule's backoff doubled on each further retry (R16.4, R33.9).
    /// </summary>
    public static RetryDecision DecideRetry(DeliveryFailureClassification classification, int attemptsMade, int maxSmtpAttempts)
    {
        var rule = classification.Rule;
        if (rule == null || classification.IsPermanent)
            return RetryDecision.NoRetry;

        var allowedRetries = Math.Min(Math.Max(rule.RetryCount, 0), Math.Max(maxSmtpAttempts - 1, 0));
        var retriesUsed = Math.Max(attemptsMade - 1, 0);
        if (retriesUsed >= allowedRetries)
            return RetryDecision.NoRetry;

        var delay = OutreachSchedule.Backoff(TimeSpan.FromSeconds(Math.Max(rule.InitialBackoffSeconds, 0)), retriesUsed + 1, cap: null);
        return new RetryDecision(true, delay);
    }

    /// <summary>
    /// Validation of a rule before it is saved (R33.2, R33.5). Returns one message per problem;
    /// an empty list means the rule can be saved.
    /// </summary>
    public static IReadOnlyList<string> Validate(DeliveryFailureRule rule, int maxSmtpAttempts)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(rule.ReasonName))
            errors.Add("The reason name is required.");
        else if (rule.ReasonName.Trim().Length > MaxReasonNameLength)
            errors.Add($"The reason name must be at most {MaxReasonNameLength} characters.");

        var hasEnhanced = !string.IsNullOrWhiteSpace(rule.EnhancedStatusCode);
        var hasPattern = !string.IsNullOrWhiteSpace(rule.ResponseTextPattern);
        if (!hasEnhanced && rule.SmtpReplyCode == null && !hasPattern)
            errors.Add("Enter an enhanced status code, an SMTP reply code or a response text pattern.");

        if (hasEnhanced && !EnhancedCodeFormat.IsMatch(rule.EnhancedStatusCode!.Trim()))
            errors.Add("The enhanced status code must look like 5.1.1.");

        if (rule.SmtpReplyCode is < 200 or > 599)
            errors.Add("The SMTP reply code must be between 200 and 599.");

        if (hasPattern && rule.ResponseTextPattern!.Length > MaxResponseTextPatternLength)
            errors.Add($"The response text pattern must be at most {MaxResponseTextPatternLength} characters.");

        if (!Enum.IsDefined(rule.FailureClass))
            errors.Add("Select a failure class.");

        if (!Enum.IsDefined(rule.Action))
            errors.Add("Select an action.");

        if (rule.RetryCount < 0)
            errors.Add("The retry count cannot be negative.");
        else if (rule.FailureClass is DeliveryFailureClass.PermanentRecipient or DeliveryFailureClass.PermanentPolicy && rule.RetryCount > 0)
            errors.Add("Permanent failures cannot be retried: the retry count must be 0.");
        else if (rule.RetryCount > maxSmtpAttempts)
            errors.Add($"The retry count cannot be above the platform maximum of {maxSmtpAttempts} attempts.");

        if (rule.InitialBackoffSeconds < 0)
            errors.Add("The initial backoff cannot be negative.");

        return errors;
    }

    private static RuleMatchLevel LevelOf(DeliveryFailureRule rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.EnhancedStatusCode))
            return RuleMatchLevel.EnhancedStatusCode;
        if (rule.SmtpReplyCode != null)
            return RuleMatchLevel.SmtpReplyCode;
        return RuleMatchLevel.ResponseText;
    }

    private static bool Matches(DeliveryFailureRule rule, int? replyCode, string? enhanced, string text)
    {
        var hasEnhanced = !string.IsNullOrWhiteSpace(rule.EnhancedStatusCode);
        var hasPattern = !string.IsNullOrWhiteSpace(rule.ResponseTextPattern);
        if (!hasEnhanced && rule.SmtpReplyCode == null && !hasPattern)
            return false;

        if (hasEnhanced && !string.Equals(rule.EnhancedStatusCode!.Trim(), enhanced, StringComparison.Ordinal))
            return false;

        if (rule.SmtpReplyCode != null && rule.SmtpReplyCode != replyCode)
            return false;

        if (hasPattern && text.IndexOf(rule.ResponseTextPattern!.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        return true;
    }
}