using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Cause category shown to the Operator; never contains the password (R3.7).</summary>
public enum SmtpTestFailureKind
{
    None,
    Connectivity,
    Certificate,
    SecurityMode,
    Authentication,
    Timeout
}

public record SmtpConnectionTestResult(bool IsSuccess, SmtpTestFailureKind FailureKind, string Message)
{
    public static SmtpConnectionTestResult Passed() => new(true, SmtpTestFailureKind.None, "Connected, certificate valid and authenticated.");
}

/// <summary>
/// Connects with the stored settings, validates the certificate, authenticates and disconnects
/// without sending anything, within 30 seconds, without falling back to a weaker security mode
/// (R3.4 to R3.9). Implemented in Portal.Web with MailKit.
/// </summary>
public interface ISmtpConnectionTester
{
    Task<SmtpConnectionTestResult> TestAsync(string host, int port, SmtpSecurityMode securityMode, string username,
        string password, CancellationToken cancellationToken);
}

/// <summary>
/// The platform's own transactional mail identity, which outreach must never use (R2.8, R2.9).
/// Registered in Portal.Web from WebsiteSettings.EmailServer and EmailAccounts.
/// </summary>
public class PlatformMailIdentity
{
    public string? SmtpHost { get; init; }

    public IReadOnlyCollection<string> AccountUsernames { get; init; } = Array.Empty<string>();

    /// <summary>True when the host is the platform transactional SMTP host (case-insensitive, trimmed).</summary>
    public bool IsPlatformHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(SmtpHost)
        && string.Equals(SmtpHost.Trim(), host.Trim(), StringComparison.OrdinalIgnoreCase);
}
