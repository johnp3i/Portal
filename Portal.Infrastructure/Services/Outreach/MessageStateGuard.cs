using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>How a status change is initiated. Explicit Operator actions unlock moves out of terminal states.</summary>
public enum MessageTransitionKind
{
    /// <summary>Approval, queueing, dispatch and cancellation.</summary>
    Normal,

    /// <summary>Operator reconciles an Unknown message (confirmed sent or not sent).</summary>
    Reconcile,

    /// <summary>Operator re-sends a Failed message: same row back to Draft, fresh approval needed.</summary>
    Resend,

    /// <summary>Operator retries a Failed message with a Temporary rule: back to Queued, approval kept (R33.13).</summary>
    Retry
}

/// <summary>
/// The allowed Outreach_Message status transitions (design, OutreachMessage state diagram).
/// Accepted, Failed, Unknown and Cancelled never return to Draft, Approved, Queued or Sending
/// through normal flows (R12.11). Pure, no I/O. The repository asserts every status UPDATE
/// against it and also puts the allowed source statuses in the SQL WHERE clause.
/// </summary>
public static class MessageStateGuard
{
    private static readonly Dictionary<OutreachMessageStatus, OutreachMessageStatus[]> NormalTransitions = new()
    {
        [OutreachMessageStatus.Draft] = new[] { OutreachMessageStatus.Approved, OutreachMessageStatus.Cancelled },
        [OutreachMessageStatus.Approved] = new[] { OutreachMessageStatus.Draft, OutreachMessageStatus.Queued, OutreachMessageStatus.Cancelled },
        // Queued -> Draft: approval revoked at claim time (hash mismatch, missing signature or footer, R11.10, R15.9).
        [OutreachMessageStatus.Queued] = new[] { OutreachMessageStatus.Sending, OutreachMessageStatus.Cancelled, OutreachMessageStatus.Draft },
        [OutreachMessageStatus.Sending] = new[]
        {
            OutreachMessageStatus.Accepted, OutreachMessageStatus.Failed, OutreachMessageStatus.Unknown, OutreachMessageStatus.Queued
        },
        [OutreachMessageStatus.Accepted] = Array.Empty<OutreachMessageStatus>(),
        [OutreachMessageStatus.Failed] = Array.Empty<OutreachMessageStatus>(),
        [OutreachMessageStatus.Unknown] = Array.Empty<OutreachMessageStatus>(),
        [OutreachMessageStatus.Cancelled] = Array.Empty<OutreachMessageStatus>()
    };

    /// <summary>Statuses that still count as "unsent" for kill switches and cascades.</summary>
    public static readonly OutreachMessageStatus[] UnsentStatuses =
    {
        OutreachMessageStatus.Draft, OutreachMessageStatus.Approved, OutreachMessageStatus.Queued
    };

    public static bool IsTerminal(OutreachMessageStatus status) =>
        status is OutreachMessageStatus.Accepted or OutreachMessageStatus.Failed
            or OutreachMessageStatus.Unknown or OutreachMessageStatus.Cancelled;

    /// <summary>True when <paramref name="from"/> may move to <paramref name="to"/> for the given kind.</summary>
    public static bool IsAllowed(OutreachMessageStatus from, OutreachMessageStatus to, MessageTransitionKind kind = MessageTransitionKind.Normal)
    {
        return kind switch
        {
            MessageTransitionKind.Normal => NormalTransitions.TryGetValue(from, out var targets) && targets.Contains(to),
            MessageTransitionKind.Reconcile => from == OutreachMessageStatus.Unknown
                && to is OutreachMessageStatus.Accepted or OutreachMessageStatus.Failed,
            MessageTransitionKind.Resend => from == OutreachMessageStatus.Failed && to == OutreachMessageStatus.Draft,
            MessageTransitionKind.Retry => from == OutreachMessageStatus.Failed && to == OutreachMessageStatus.Queued,
            _ => false
        };
    }

    /// <summary>
    /// Throws when any of <paramref name="from"/> may not move to <paramref name="to"/>. Used by the
    /// repository to catch a programming error before SQL runs; the WHERE clause enforces it at runtime.
    /// </summary>
    public static void EnsureAllowed(IEnumerable<OutreachMessageStatus> from, OutreachMessageStatus to, MessageTransitionKind kind = MessageTransitionKind.Normal)
    {
        foreach (var source in from)
        {
            if (!IsAllowed(source, to, kind))
                throw new InvalidOperationException($"Outreach message transition {source} -> {to} ({kind}) is not allowed.");
        }
    }
}
