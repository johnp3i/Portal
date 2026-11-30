namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// Business_Grant: an explicit per-business grant of an enhanced module (R1.3).
/// Schema: [outreach].[BusinessEnhancedModule]. Unique (BusinessId, ModuleKey).
/// The database rejects IsEnabled = 1 until terms acceptance is recorded.
/// </summary>
public class BusinessEnhancedModule
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public string ModuleKey { get; set; } = null!;

    public bool IsEnabled { get; set; }

    /// <summary>Allows a Sender_Account on the platform transactional SMTP host (R2.9, R2.10).</summary>
    public bool IsPlatformSmtpAllowed { get; set; }

    public string? GrantedByUserId { get; set; }

    public DateTime? GrantedAtUtc { get; set; }

    public DateTime? TermsAcceptedAtUtc { get; set; }

    public string? TermsAcceptedByUserId { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
