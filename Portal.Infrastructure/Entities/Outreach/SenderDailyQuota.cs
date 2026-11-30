namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// Messages used per sender account per local day (R14). Schema: [outreach].[SenderDailyQuota].
/// Unique (SenderAccountId, LocalDate).
/// </summary>
public class SenderDailyQuota
{
    public int Id { get; set; }

    public int SenderAccountId { get; set; }

    /// <summary>Day in the sender timezone.</summary>
    public DateOnly LocalDate { get; set; }

    public int UsedCount { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
