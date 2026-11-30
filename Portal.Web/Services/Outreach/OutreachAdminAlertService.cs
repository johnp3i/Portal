using System.Globalization;
using System.Net;
using Portal.Infrastructure.Services.Outreach;
using Portal.Web.Services.Email;

namespace Portal.Web.Services.Outreach;

/// <summary>
/// Outreach administrator alerts and digests, following NotificationAdminAlertService:
/// recipients from the PlatformConfig key AdminNotificationRecipients, a high-severity log entry
/// for the SystemLogs viewer, and internal email through IEmailSender (Notifications department).
/// Each alert key is throttled for one hour with a durable timestamp in PlatformConfig, so a
/// repeating problem produces one email per hour, not one per dispatcher cycle.
/// Callers never pass secrets or message bodies; this class adds none.
/// </summary>
public class OutreachAdminAlertService : IOutreachAdminAlert
{
    public const string RecipientsConfigKey = "AdminNotificationRecipients";
    private const string ThrottleKeyPrefix = "OutreachAlertLastUtc:";
    private const int MaxConfigKeyLength = 256;
    private static readonly TimeSpan ThrottleWindow = TimeSpan.FromHours(1);

    private readonly IPlatformConfigService _platformConfigService;
    private readonly IEmailSender _emailSender;
    private readonly ILogger<OutreachAdminAlertService> _logger;

    public OutreachAdminAlertService(
        IPlatformConfigService platformConfigService,
        IEmailSender emailSender,
        ILogger<OutreachAdminAlertService> logger)
    {
        _platformConfigService = platformConfigService;
        _emailSender = emailSender;
        _logger = logger;
    }

    public async Task RaiseAsync(string alertKey, string message, int? businessId = null)
    {
        try
        {
            // The log entry is always written, throttled or not, so nothing is lost.
            _logger.LogError("Outreach alert [{AlertKey}] BusinessId={BusinessId}: {Message}", alertKey, businessId, message);

            var throttleKey = ThrottleKeyPrefix + alertKey;
            if (throttleKey.Length > MaxConfigKeyLength)
                throttleKey = throttleKey[..MaxConfigKeyLength];

            var last = await ReadUtcAsync(throttleKey);
            if (last.HasValue && DateTime.UtcNow - last.Value < ThrottleWindow)
                return;

            // Claim the window before sending so a concurrent cycle does not send twice.
            await _platformConfigService.SetValueAsync(throttleKey, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));

            var recipients = await GetRecipientsAsync();
            if (recipients.Count == 0)
            {
                _logger.LogWarning("No {Key} configured; outreach alert email skipped.", RecipientsConfigKey);
                return;
            }

            var subject = "[Portal] Cold outreach alert" + (businessId.HasValue ? $" (business {businessId})" : string.Empty);
            var html = $@"<!DOCTYPE html><html><body style=""font-family:'Segoe UI',sans-serif;color:#0B1B28;"">
                <h2 style=""color:#C24A4A;"">Cold outreach alert</h2>
                <p>{WebUtility.HtmlEncode(message)}</p>
                <p style=""color:#5a6a7a;font-size:12px;"">Alert key: {WebUtility.HtmlEncode(alertKey)}. Further alerts with this key are held for one hour.</p>
                </body></html>";

            await SendToAllAsync(recipients, subject, html);
        }
        catch (Exception ex)
        {
            // An alert failure must never break the operation that raised it.
            _logger.LogError(ex, "Outreach alert {AlertKey} could not be delivered.", alertKey);
        }
    }

    public async Task SendDigestAsync(IReadOnlyCollection<string> recipients, string subject, string plainTextBody)
    {
        try
        {
            var html = "<!DOCTYPE html><html><body style=\"font-family:'Segoe UI',sans-serif;color:#0B1B28;\">"
                       + string.Join("<br>", plainTextBody.Replace("\r\n", "\n").Split('\n').Select(WebUtility.HtmlEncode))
                       + "</body></html>";
            await SendToAllAsync(recipients.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct().ToList(), subject, html);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Outreach digest {Subject} could not be delivered.", subject);
        }
    }

    private async Task SendToAllAsync(IReadOnlyCollection<string> recipients, string subject, string html)
    {
        foreach (var recipient in recipients)
        {
            try
            {
                await _emailSender.SendEmailAsync(recipient, subject, html, EmailDepartmentEnum.Notifications);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Outreach alert email to {Recipient} failed.", recipient);
            }
        }
    }

    private async Task<List<string>> GetRecipientsAsync()
    {
        var raw = await _platformConfigService.GetValueAsync(RecipientsConfigKey);
        if (string.IsNullOrWhiteSpace(raw))
            return new List<string>();

        return raw.Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(r => r.Trim())
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<DateTime?> ReadUtcAsync(string key)
    {
        var raw = await _platformConfigService.GetValueAsync(key);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }
}
