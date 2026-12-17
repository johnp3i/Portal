using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Notification;
using Portal.Infrastructure.Repositories.Notification;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Infrastructure.Services.Notifications;

/// <summary>
/// The Cold Outreach Daily Report (outreach task 16b, R37) on the daily cadence of
/// <see cref="ScheduledDigestRunner"/>. A fan-out composer: one outbox row per recipient (the
/// override list, or the owner, plus the owner when "also send to the owner" is on), each with a
/// recipient-scoped daily cycle key, so every recipient gets the email exactly once a day.
/// Nothing is produced when the business is not entitled to cold outreach, or when the
/// "Skip days with nothing to report" switch is on and the report is empty.
/// </summary>
public class ColdOutreachDailyReportComposer : DigestComposerBase, IFanOutDigestComposer
{
    private static readonly char[] Delimiters = { ';', ',', '\n', '\r' };

    private readonly IOwnerEmailResolver _ownerEmailResolver;
    private readonly IOutreachGateService _outreachGate;
    private readonly ColdOutreachReportService _reportService;
    private readonly NotificationOutboxRepository _outboxRepository;
    private readonly OutreachOptions _outreachOptions;
    private readonly NotificationOptions _options;
    private readonly ILogger<ColdOutreachDailyReportComposer> _logger;

    public ColdOutreachDailyReportComposer(
        PortalDbContext dbContext,
        IOwnerEmailResolver ownerEmailResolver,
        IOutreachGateService outreachGate,
        ColdOutreachReportService reportService,
        NotificationOutboxRepository outboxRepository,
        OutreachOptions outreachOptions,
        NotificationOptions options,
        ILogger<ColdOutreachDailyReportComposer> logger) : base(dbContext)
    {
        _ownerEmailResolver = ownerEmailResolver;
        _outreachGate = outreachGate;
        _reportService = reportService;
        _outboxRepository = outboxRepository;
        _outreachOptions = outreachOptions;
        _options = options;
        _logger = logger;
    }

    public string AssistantKey => DigestAssistantKeys.ColdOutreachDailyReport;

    public async Task<IReadOnlyList<OutboxMessage>> ComposeManyAsync(
        int businessId, int assistantTypeId, BusinessAssistantSetting? setting, DateTime businessLocalNow, CancellationToken ct)
    {
        try
        {
            return await ComposeAsync(businessId, assistantTypeId, setting, businessLocalNow, isTest: false, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cold Outreach Daily Report: compose failed for BusinessId={BusinessId}.", businessId);
            return Array.Empty<OutboxMessage>();
        }
    }

    /// <summary>
    /// The "Send a test now" action (R37.7): yesterday's report for every recipient at once, marked
    /// as a test, with its own cycle keys, so the scheduled report of today is not affected. The
    /// skip switch does not apply to a test. Returns the messages to enqueue.
    /// </summary>
    public async Task<IReadOnlyList<OutboxMessage>> ComposeTestAsync(int businessId, int assistantTypeId,
        BusinessAssistantSetting? setting, CancellationToken ct)
    {
        try
        {
            var businessLocalNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, await ResolveTimeZoneAsync(businessId, ct));
            return await ComposeAsync(businessId, assistantTypeId, setting, businessLocalNow, isTest: true, ct);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private async Task<IReadOnlyList<OutboxMessage>> ComposeAsync(int businessId, int assistantTypeId,
        BusinessAssistantSetting? setting, DateTime businessLocalNow, bool isTest, CancellationToken ct)
    {
        // R37.2: only for a business with the cold email outreach entitlement.
        if (!await _outreachGate.IsEntitledAsync(businessId))
            return Array.Empty<OutboxMessage>();

        var recipients = await ResolveRecipientsAsync(businessId, setting);
        if (recipients.Count == 0)
        {
            _logger.LogWarning("Cold Outreach Daily Report: no resolvable recipient for BusinessId={BusinessId}.", businessId);
            return Array.Empty<OutboxMessage>();
        }

        // "Yesterday" in the business time zone, as an exact UTC range.
        var timeZone = await ResolveTimeZoneAsync(businessId, ct);
        var reportDate = DateOnly.FromDateTime(businessLocalNow.Date).AddDays(-1);
        var (fromUtc, toUtc) = DayRangeUtc(reportDate, timeZone);

        var (businessName, _) = await LoadBusinessBrandingAsync(businessId);
        var report = await _reportService.BuildAsync(businessId, businessName, reportDate, fromUtc, toUtc,
            _outreachOptions.IsSendingPaused, isTest);

        // R37.6: with the switch on, a quiet day sends nothing. A test always sends.
        if (!isTest && setting?.IsEmptyReportSkipped == true && report.IsEmpty)
        {
            _logger.LogInformation("Cold Outreach Daily Report: nothing to report for BusinessId={BusinessId} — skipped by the business setting.", businessId);
            return Array.Empty<OutboxMessage>();
        }

        var subject = ColdOutreachReportService.Subject(report);
        var body = ColdOutreachReportService.BuildHtml(report, _outreachOptions.OptOutBaseUrl);
        var scope = isTest ? $"test-{DateTime.UtcNow:yyyyMMddHHmmss}" : null;

        var messages = new List<OutboxMessage>();
        foreach (var email in recipients)
        {
            var token = "email-" + ShortHash(email.ToLowerInvariant());
            var cycleKey = scope == null
                ? DigestCycleKey.RecipientDaily(AssistantKey, businessLocalNow, token)
                : $"{AssistantKey}:{scope}:{token}";
            if (!isTest && await _outboxRepository.ExistsForCycleAsync(businessId, assistantTypeId, cycleKey))
                continue; // already sent to this recipient today

            messages.Add(new OutboxMessage
            {
                BusinessId = businessId,
                AssistantTypeId = assistantTypeId,
                RecipientEmail = email,
                RecipientName = null,
                ReplyToEmail = null,
                Subject = subject,
                BodyHtml = body,
                OutboxMessageStatusTypeId = OutboxMessageStatusTypes.Pending,
                RetryCount = 0,
                MaxRetries = _options.DefaultMaxRetries,
                ScheduledForUtc = DateTime.UtcNow,
                CycleKey = cycleKey,
                CreatedAtUtc = DateTime.UtcNow
            });
        }
        return messages;
    }

    /// <summary>
    /// The override addresses (valid, distinct), plus the owner when "also send to the owner" is on;
    /// with no override, the owner alone (R37.1). Every address gets its own email.
    /// </summary>
    public async Task<List<string>> ResolveRecipientsAsync(int businessId, BusinessAssistantSetting? setting)
    {
        var ownerEmail = await _ownerEmailResolver.ResolveAsync(businessId);
        var recipients = ParseRecipients(setting?.RecipientOverride);
        if (recipients.Count == 0)
            return string.IsNullOrWhiteSpace(ownerEmail) ? recipients : new List<string> { ownerEmail.Trim() };

        if ((setting?.IsRecipientOwnerIncluded ?? true) && !string.IsNullOrWhiteSpace(ownerEmail)
            && !recipients.Contains(ownerEmail.Trim(), StringComparer.OrdinalIgnoreCase))
            recipients.Add(ownerEmail.Trim());
        return recipients;
    }

    public static List<string> ParseRecipients(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split(Delimiters, StringSplitOptions.RemoveEmptyEntries))
        {
            var email = part.Trim();
            if (email.Length > 0 && EmailAddressHelper.IsValidFormat(email) && seen.Add(email))
                result.Add(email);
        }
        return result;
    }

    /// <summary>The UTC range [from, to) of a business-local calendar day, correct across a daylight saving change.</summary>
    public static (DateTime FromUtc, DateTime ToUtc) DayRangeUtc(DateOnly localDate, TimeZoneInfo timeZone)
    {
        static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
        {
            // A local midnight that falls in a spring-forward gap does not exist; move to the first valid moment.
            while (zone.IsInvalidTime(local))
                local = local.AddMinutes(30);
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
        }

        var start = localDate.ToDateTime(TimeOnly.MinValue);
        return (ToUtc(start, timeZone), ToUtc(start.AddDays(1), timeZone));
    }

    /// <summary>The business time zone, the way <see cref="ScheduledDigestRunner"/> resolves it; UTC when unknown.</summary>
    private async Task<TimeZoneInfo> ResolveTimeZoneAsync(int businessId, CancellationToken ct)
    {
        var timeZoneId = await DbContext.Businesses.AsNoTracking()
            .Where(b => b.Id == businessId).Select(b => b.TimeZoneId).FirstOrDefaultAsync(ct);
        string? windowsId = null;
        if (timeZoneId != null)
            windowsId = await DbContext.NotificationTimeZones.AsNoTracking()
                .Where(tz => tz.Id == timeZoneId).Select(tz => tz.WindowsId).FirstOrDefaultAsync(ct);
        windowsId ??= _options.DefaultTimeZoneWindowsId;

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cold Outreach Daily Report: unknown time zone '{WindowsId}' for BusinessId={BusinessId}; using UTC.", windowsId, businessId);
            return TimeZoneInfo.Utc;
        }
    }

    private static string ShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }
}
