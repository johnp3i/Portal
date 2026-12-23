using System.Text.RegularExpressions;
using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>The delivery status report part of a bounce (RFC 3464), reduced to what the Portal uses.</summary>
public record InboundDeliveryStatus(string? Action, string? Status, string? DiagnosticCode);

/// <summary>
/// What the inbox reader takes from one message: headers and, for a delivery status report, the status
/// fields and the Message-IDs of the returned original. Never a body or an attachment (R34.17).
/// </summary>
public record InboundMessageFacts
{
    public string? MessageId { get; init; }
    public string? InReplyTo { get; init; }
    public IReadOnlyList<string> References { get; init; } = Array.Empty<string>();
    public string? FromAddress { get; init; }
    public string? AutoSubmitted { get; init; }
    public string? Precedence { get; init; }

    /// <summary>True when a header such as X-Autoreply or X-Autorespond is present.</summary>
    public bool HasAutoReplyHeader { get; init; }

    /// <summary>Set when the message is a delivery status report (multipart/report with report-type delivery-status).</summary>
    public InboundDeliveryStatus? DeliveryStatus { get; init; }

    /// <summary>Message-IDs found in the returned headers of a delivery status report.</summary>
    public IReadOnlyList<string> ReturnedMessageIds { get; init; } = Array.Empty<string>();

    public DateTime ReceivedAtUtc { get; init; }
}

/// <summary>
/// The automatic outcome a classified message leads to, when it leads to one (R34.12 to R34.14, R34.16).
/// </summary>
public enum InboundAutoOutcome
{
    None,
    HardBounce,
    TemporaryDeliveryFailure,
    OutOfOffice
}

/// <param name="Classification">Reply, FailedDsn, DelayedDsn or AutoReply. "Unmatched" is decided by the reader after matching.</param>
/// <param name="AutoOutcome">Only the three cases the requirements allow; never an opt-out or a sentiment.</param>
/// <param name="Evidence">A status code or a header name, at most 200 characters.</param>
/// <param name="IsDeliveryEvidence">True for a report that proves the mail server took the email (delivered, relayed, expanded, or any bounce).</param>
/// <param name="CandidateMessageIds">Message-IDs to look up, most specific first, without angle brackets.</param>
public record InboundClassificationResult(
    InboundClassification Classification,
    InboundAutoOutcome AutoOutcome,
    string? Evidence,
    bool IsDeliveryEvidence,
    IReadOnlyList<string> CandidateMessageIds);

/// <summary>
/// Classifies one inbound message from its headers and delivery status fields (R34.10 to R34.16).
/// Pure: no I/O. The text of a message is never read, so an opt-out, a positive reply or a question
/// is never inferred (R34.16); such a message is only a Reply the Operator records by hand.
/// </summary>
public static class InboundClassifier
{
    private static readonly Regex MessageIdPattern = new(@"<([^<>\s]+)>", RegexOptions.Compiled);

    /// <summary>The Message-IDs of a header value ("&lt;a@x&gt; &lt;b@y&gt;"), without angle brackets.</summary>
    public static IReadOnlyList<string> ExtractMessageIds(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
            return Array.Empty<string>();

        var found = MessageIdPattern.Matches(headerValue).Select(match => match.Groups[1].Value).ToList();
        if (found.Count > 0)
            return found;

        // A bare id without brackets, as some servers return it.
        var bare = headerValue.Trim();
        return bare.Contains('@') && !bare.Contains(' ') ? new[] { bare } : Array.Empty<string>();
    }

    public static InboundClassificationResult Classify(InboundMessageFacts facts)
    {
        // A delivery status report comes first: it carries Auto-Submitted too.
        if (facts.DeliveryStatus != null)
            return ClassifyDeliveryStatus(facts);

        var candidates = Candidates(facts.InReplyTo, facts.References);

        var autoMarker = AutoReplyMarker(facts);
        if (autoMarker != null)
            return new InboundClassificationResult(InboundClassification.AutoReply, InboundAutoOutcome.OutOfOffice,
                Limit(autoMarker), false, candidates);

        return new InboundClassificationResult(InboundClassification.Reply, InboundAutoOutcome.None, null, false, candidates);
    }

    private static InboundClassificationResult ClassifyDeliveryStatus(InboundMessageFacts facts)
    {
        var report = facts.DeliveryStatus!;
        var candidates = facts.ReturnedMessageIds.Count > 0
            ? facts.ReturnedMessageIds
            : Candidates(facts.InReplyTo, facts.References);

        var action = report.Action?.Trim().ToLowerInvariant();
        var status = report.Status?.Trim();
        var statusClass = StatusClass(status);
        var evidence = Limit(string.IsNullOrEmpty(status) ? "dsn:" + (action ?? "unknown") : status);

        if (action == "failed" && statusClass == 5)
            return new InboundClassificationResult(InboundClassification.FailedDsn, InboundAutoOutcome.HardBounce, evidence, true, candidates);

        // Delayed, a class 4 status, or a failure that carries no usable status: never suppress the address (R34.13).
        if (action == "delayed" || statusClass == 4 || action == "failed")
            return new InboundClassificationResult(InboundClassification.DelayedDsn, InboundAutoOutcome.TemporaryDeliveryFailure, evidence, true, candidates);

        // Delivered, relayed or expanded: evidence the server took the email, no outcome.
        var isEvidence = action is "delivered" or "relayed" or "expanded";
        return new InboundClassificationResult(InboundClassification.Unmatched, InboundAutoOutcome.None, evidence, isEvidence, candidates);
    }

    /// <summary>The header that marks an automatic reply, or null (R34.14).</summary>
    public static string? AutoReplyMarker(InboundMessageFacts facts)
    {
        var autoSubmitted = facts.AutoSubmitted?.Trim();
        if (!string.IsNullOrEmpty(autoSubmitted) && !autoSubmitted.StartsWith("no", StringComparison.OrdinalIgnoreCase))
            return "Auto-Submitted: " + autoSubmitted;

        var precedence = facts.Precedence?.Trim();
        if (precedence != null && (precedence.Equals("auto_reply", StringComparison.OrdinalIgnoreCase)
                                   || precedence.Equals("junk", StringComparison.OrdinalIgnoreCase)))
            return "Precedence: " + precedence;

        return facts.HasAutoReplyHeader ? "X-Autoreply" : null;
    }

    /// <summary>The first digit of an enhanced status code such as "5.1.1", or null.</summary>
    public static int? StatusClass(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return null;

        var first = status.Trim()[0];
        return first is '2' or '4' or '5' ? first - '0' : null;
    }

    private static IReadOnlyList<string> Candidates(string? inReplyTo, IReadOnlyList<string> references)
    {
        // In-Reply-To names the message replied to; References lists the thread, newest last.
        var ids = new List<string>();
        ids.AddRange(ExtractMessageIds(inReplyTo));
        ids.AddRange(references.Reverse());
        return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Limit(string value) => value.Length <= 200 ? value : value[..200];
}
