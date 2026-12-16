using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Services.Outreach;

/// <summary>One Email log row with the reason to show: the live waiting reason for Approved and Queued (task 14.2a), else the stored reason.</summary>
public record EmailLogItem(EmailLogRow Row, string? Reason, bool IsReasonLive);

/// <summary>The Email log page (R35, mockup tab 11).</summary>
public record EmailLogPageResult
{
    public List<EmailLogItem> Items { get; init; } = new();
    public int TotalCount { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int AcceptedTodayReal { get; init; }
    public int AcceptedTodayDryRun { get; init; }
    public int Waiting { get; init; }
    public int Problems { get; init; }
    public List<EmailLogOption> Campaigns { get; init; } = new();
    public List<EmailLogOption> Senders { get; init; } = new();

    public int TotalPages => PageSize <= 0 ? 0 : (TotalCount + PageSize - 1) / PageSize;
}

/// <summary>One step of a message's history, from its stored timestamps.</summary>
public record EmailLogHistoryStep(string Label, DateTime AtUtc, string? Detail);

/// <summary>The details dialog of one message (R35.5). No opt-out token, password or body.</summary>
public record EmailLogDetail
{
    public int MessageId { get; init; }
    public int ProspectId { get; init; }
    public string Status { get; init; } = string.Empty;
    public string? StatusReason { get; init; }
    public string? From { get; init; }
    public List<string> To { get; init; } = new();
    public bool IsDryRun { get; init; }
    public string Subject { get; init; } = string.Empty;
    public string? MessageIdHeader { get; init; }
    public string? ApprovedBy { get; init; }
    public DateTime? ApprovedAtUtc { get; init; }
    public string? ApprovalKind { get; init; }
    public int? ApprovedPolicyVersion { get; init; }
    public string? LastServerResponse { get; init; }
    public int AttemptCount { get; init; }
    public List<EmailLogHistoryStep> History { get; init; } = new();
    public List<SendAttempt> Attempts { get; init; } = new();
    public OutreachWaitingStatus? Waiting { get; init; }
}

/// <summary>
/// Read-only Email log (R35): the filtered list, the four summary figures and the details. The
/// reason of an Approved or Queued row comes from <see cref="OutreachDispatchService.DescribeWaitingAsync"/>,
/// the same check the dispatcher runs, so the log, the prospect page and the dispatcher agree.
/// </summary>
public class EmailLogService
{
    public const int PageSize = 15;

    private readonly EmailLogRepository _logRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly SendAttemptRepository _attemptRepository;
    private readonly SenderAccountRepository _senderRepository;
    private readonly CampaignTestMailboxRepository _testMailboxRepository;
    private readonly OutreachDispatchService _dispatchService;
    private readonly UserNameResolver _userNameResolver;

    public EmailLogService(
        EmailLogRepository logRepository,
        OutreachMessageRepository messageRepository,
        SendAttemptRepository attemptRepository,
        SenderAccountRepository senderRepository,
        CampaignTestMailboxRepository testMailboxRepository,
        OutreachDispatchService dispatchService,
        UserNameResolver userNameResolver)
    {
        _logRepository = logRepository;
        _messageRepository = messageRepository;
        _attemptRepository = attemptRepository;
        _senderRepository = senderRepository;
        _testMailboxRepository = testMailboxRepository;
        _dispatchService = dispatchService;
        _userNameResolver = userNameResolver;
    }

    public async Task<EmailLogPageResult> GetPageAsync(int businessId, EmailLogFilter filter, int page, DateTime nowUtc)
    {
        try
        {
            var data = await _logRepository.GetPageAsync(businessId, filter, page, PageSize);

            var items = new List<EmailLogItem>();
            foreach (var row in data.Rows)
            {
                if (row.Status is OutreachMessageStatus.Approved or OutreachMessageStatus.Queued)
                {
                    var message = await _messageRepository.GetByIdAsync(row.MessageId, businessId);
                    var waiting = message == null ? null : await _dispatchService.DescribeWaitingAsync(businessId, message, nowUtc);
                    if (waiting != null)
                    {
                        items.Add(new EmailLogItem(row, string.Join(" ", waiting.Lines), IsReasonLive: true));
                        continue;
                    }
                }
                items.Add(new EmailLogItem(row, row.StatusReason, IsReasonLive: false));
            }

            // Accepted today in each sender's own local day, like the quota (R35.6).
            var accepted = await _logRepository.GetAcceptedSinceAsync(businessId, nowUtc.AddHours(-36));
            bool IsToday(EmailLogAccepted item) =>
                item.SenderTimeZoneId != null && OutreachSchedule.IsValidTimeZone(item.SenderTimeZoneId)
                    ? OutreachSchedule.GetLocalDate(item.AcceptedAtUtc, item.SenderTimeZoneId) == OutreachSchedule.GetLocalDate(nowUtc, item.SenderTimeZoneId)
                    : item.AcceptedAtUtc.Date == nowUtc.Date;

            var (waitingCount, problems) = await _logRepository.GetOpenCountsAsync(businessId);
            var (campaigns, senders) = await _logRepository.GetFilterOptionsAsync(businessId);

            return new EmailLogPageResult
            {
                Items = items,
                TotalCount = data.TotalCount,
                Page = Math.Max(page, 1),
                PageSize = PageSize,
                AcceptedTodayReal = accepted.Count(item => !item.IsDryRun && IsToday(item)),
                AcceptedTodayDryRun = accepted.Count(item => item.IsDryRun && IsToday(item)),
                Waiting = waitingCount,
                Problems = problems,
                Campaigns = campaigns,
                Senders = senders
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Null when the message does not belong to the business.</summary>
    public async Task<EmailLogDetail?> GetDetailAsync(int businessId, int messageId, DateTime nowUtc)
    {
        try
        {
            var message = await _messageRepository.GetByIdAsync(messageId, businessId);
            if (message == null)
                return null;

            var sender = message.SenderAccountId.HasValue ? await _senderRepository.GetByIdAsync(message.SenderAccountId.Value, businessId) : null;
            var attempts = await _attemptRepository.GetForMessageAsync(businessId, messageId);
            var names = await _userNameResolver.ResolveNamesAsync(new[] { message.ApprovedByUserId, message.ResolvedByUserId });

            var to = message.IsDryRun
                ? (await _testMailboxRepository.GetForCampaignAsync(businessId, message.ProspectCampaignId)).Select(m => m.EmailAddress).ToList()
                : new List<string> { message.RecipientAddress };

            return new EmailLogDetail
            {
                MessageId = message.Id,
                ProspectId = message.ProspectId,
                Status = StatusLabel(message.Status),
                StatusReason = message.StatusReason,
                From = sender == null ? null : $"{sender.DisplayName} <{sender.FromAddress}>",
                To = to,
                IsDryRun = message.IsDryRun,
                Subject = message.Subject,
                MessageIdHeader = message.MessageIdHeader,
                ApprovedBy = Name(names, message.ApprovedByUserId),
                ApprovedAtUtc = message.ApprovedAtUtc,
                ApprovalKind = message.ApprovalKind switch { ApprovalKind.Manual => "manual", ApprovalKind.Auto => "automatic", _ => null },
                ApprovedPolicyVersion = message.ApprovedPolicyVersion,
                LastServerResponse = message.SmtpResponseText,
                AttemptCount = message.AttemptCount,
                History = History(message, names),
                Attempts = attempts,
                Waiting = await _dispatchService.DescribeWaitingAsync(businessId, message, nowUtc)
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public static string StatusLabel(OutreachMessageStatus status) => status switch
    {
        OutreachMessageStatus.Draft => "Draft",
        OutreachMessageStatus.Approved => "Approved",
        OutreachMessageStatus.Queued => "Queued",
        OutreachMessageStatus.Sending => "Sending",
        OutreachMessageStatus.Accepted => "Accepted",
        OutreachMessageStatus.Failed => "Failed",
        OutreachMessageStatus.Unknown => "Unknown",
        OutreachMessageStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    private static List<EmailLogHistoryStep> History(OutreachMessage message, Dictionary<string, string> names)
    {
        var steps = new List<EmailLogHistoryStep> { new("Created as draft", message.CreatedAtUtc, null) };
        if (message.ApprovedAtUtc.HasValue)
            steps.Add(new("Approved", message.ApprovedAtUtc.Value, Name(names, message.ApprovedByUserId)));
        if (message.QueuedAtUtc.HasValue)
            steps.Add(new("Queued", message.QueuedAtUtc.Value, "all checks passed"));
        if (message.SendingStartedAtUtc.HasValue)
            steps.Add(new("Sending started", message.SendingStartedAtUtc.Value, $"attempt {message.AttemptCount}"));
        if (message.AcceptedAtUtc.HasValue)
            steps.Add(new("Accepted by the mail server", message.AcceptedAtUtc.Value, null));
        if (message.ResolvedAtUtc.HasValue)
            steps.Add(new(message.UnknownResolution == UnknownResolution.ConfirmedSent ? "Resolved: confirmed sent" : "Resolved: confirmed not sent",
                message.ResolvedAtUtc.Value, Name(names, message.ResolvedByUserId)));
        if (message.Status is OutreachMessageStatus.Failed or OutreachMessageStatus.Cancelled or OutreachMessageStatus.Unknown
            && message.UpdatedAtUtc.HasValue && !message.ResolvedAtUtc.HasValue)
            steps.Add(new(StatusLabel(message.Status), message.UpdatedAtUtc.Value, message.StatusReason));
        return steps.OrderBy(step => step.AtUtc).ToList();
    }

    private static string? Name(Dictionary<string, string> names, string? userId) =>
        string.IsNullOrEmpty(userId) ? null : names.TryGetValue(userId, out var name) ? name : "Unknown user";
}
