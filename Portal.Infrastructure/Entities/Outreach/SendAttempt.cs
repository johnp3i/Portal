namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// One SMTP submission attempt (R33.1). Schema: [outreach].[SendAttempt]. Append-only.
/// </summary>
public class SendAttempt
{
    public int Id { get; set; }

    public int OutreachMessageId { get; set; }

    public int AttemptNumber { get; set; }

    public DateTime AttemptedAtUtc { get; set; }

    public SendStep Step { get; set; }

    public int? SmtpReplyCode { get; set; }

    public string? EnhancedStatusCode { get; set; }

    /// <summary>Redacted and truncated to 500 characters.</summary>
    public string? ResponseText { get; set; }

    public int? DeliveryFailureRuleId { get; set; }

    public bool IsUnclassified { get; set; }

    public SendDecision Decision { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
