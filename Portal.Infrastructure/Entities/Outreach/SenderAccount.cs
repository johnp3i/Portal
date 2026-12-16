namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// A dedicated outreach mailbox (R2, R3). Schema: [outreach].[SenderAccount].
/// <see cref="PasswordCipher"/> holds Data Protection ciphertext only and must never be returned
/// to a page, response, log, audit entry or export.
/// </summary>
public class SenderAccount
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public string Host { get; set; } = null!;

    public int Port { get; set; }

    public SmtpSecurityMode SecurityMode { get; set; }

    public string Username { get; set; } = null!;

    public string? PasswordCipher { get; set; }

    public string FromAddress { get; set; } = null!;

    public string DisplayName { get; set; } = null!;

    public string? ReplyToAddress { get; set; }

    public int DailyCap { get; set; }

    /// <summary>Bit 0 Monday .. bit 6 Sunday.</summary>
    public byte SendDaysMask { get; set; }

    public TimeOnly SendWindowStartLocal { get; set; }

    public TimeOnly SendWindowEndLocal { get; set; }

    /// <summary>IANA timezone id; also defines the local day for quota counting.</summary>
    public string TimeZoneId { get; set; } = null!;

    public SenderAccountStatus Status { get; set; }

    public string? PauseReason { get; set; }

    public string? StatusDetail { get; set; }

    public int ConsecutiveFailureCount { get; set; }

    public string? LastTestResult { get; set; }

    public DateTime? LastTestAtUtc { get; set; }

    /// <summary>
    /// True when the last connection test passed with the current connection settings (R2.19).
    /// Cleared, with the test result and time, by any connection change. Migration 241.
    /// </summary>
    public bool IsLastTestPassed { get; set; }

    public string? ApprovedByUserId { get; set; }

    public DateTime? ApprovedAtUtc { get; set; }

    /// <summary>Plain text, appended to every message sent through this account (R2.18).</summary>
    public string? Signature { get; set; }

    /// <summary>Persisted pacing: earliest time the next message may be submitted.</summary>
    public DateTime? NextSendAtUtc { get; set; }

    public string? LeaseOwner { get; set; }

    public DateTime? LeaseExpiresAtUtc { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
