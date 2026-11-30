namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// Internal alerts and digests for the outreach module (sender auto-pause, approval hash
/// mismatch, password decryption failure, invalid options, suspended policy, inbox reader
/// failures, outcome escalation). Messages go to staff only, never to a prospect.
///
/// Implemented in Portal.Web by OutreachAdminAlertService (task 9.2), which follows the
/// NotificationAdminAlertService pattern. Callers must never pass secrets or message bodies.
/// </summary>
public interface IOutreachAdminAlert
{
    /// <summary>
    /// Raises an administrator alert. Repeated alerts with the same <paramref name="alertKey"/>
    /// are throttled by the implementation, so callers may raise on every occurrence.
    /// </summary>
    /// <param name="alertKey">Stable key such as "sender-paused:12"; used for throttling.</param>
    /// <param name="message">Short, plain-text description without secrets.</param>
    /// <param name="businessId">The affected business, when there is one.</param>
    Task RaiseAsync(string alertKey, string message, int? businessId = null);

    /// <summary>Sends an internal plain-text digest (for example pending outcome reviews) to the given staff addresses.</summary>
    Task SendDigestAsync(IReadOnlyCollection<string> recipients, string subject, string plainTextBody);
}
