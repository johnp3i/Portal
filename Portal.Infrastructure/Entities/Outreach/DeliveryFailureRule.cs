namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// Platform-wide classification rule for a failed SMTP submission (R33).
/// Schema: [outreach].[DeliveryFailureRule]. Every non-null criterion must match; the rule belongs
/// to the level of its highest-precedence criterion (enhanced code, then reply code, then text).
/// <see cref="ResponseTextPattern"/> is a case-insensitive substring. Permanent classes always have
/// <see cref="RetryCount"/> = 0 (database check constraint).
/// </summary>
public class DeliveryFailureRule
{
    public int Id { get; set; }

    public string ReasonName { get; set; } = null!;

    /// <summary>For example 5.1.1.</summary>
    public string? EnhancedStatusCode { get; set; }

    /// <summary>For example 550.</summary>
    public int? SmtpReplyCode { get; set; }

    public string? ResponseTextPattern { get; set; }

    public DeliveryFailureClass FailureClass { get; set; }

    public int RetryCount { get; set; }

    /// <summary>Wait before the first retry; doubled on each further attempt (R33.9).</summary>
    public int InitialBackoffSeconds { get; set; }

    public DeliveryFailureAction Action { get; set; }

    public bool IsHardBounce { get; set; }

    /// <summary>Higher wins within a matching level.</summary>
    public int Priority { get; set; }

    public bool IsActive { get; set; }

    public string? UpdatedByUserId { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
