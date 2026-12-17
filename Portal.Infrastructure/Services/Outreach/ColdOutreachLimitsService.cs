using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Today's figures of one sender account, in its own timezone (R28.10).</summary>
public record AssistantSenderToday
{
    public int SenderId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string FromAddress { get; init; } = string.Empty;
    public string TimeZoneId { get; init; } = string.Empty;
    public SenderAccountStatus Status { get; init; }

    /// <summary>Quota units used today (accepted, in flight or Unknown; released when nothing was accepted).</summary>
    public int UsedToday { get; init; }

    /// <summary>The account Daily_Cap within the platform ceiling.</summary>
    public int DailyCap { get; init; }
    public int Remaining => Math.Max(0, DailyCap - UsedToday);
    public int QueuedCount { get; init; }

    /// <summary>The earliest the dispatcher can send the next queued email; null when none is scheduled.</summary>
    public DateTime? NextSendUtc { get; init; }

    /// <summary>Why nothing is scheduled, when <see cref="NextSendUtc"/> is null.</summary>
    public string? NoSendReason { get; init; }
}

/// <summary>The card and the top of the assistant page.</summary>
public record AssistantOverview(bool IsEnabled, IReadOnlyList<AssistantSenderToday> Senders, int UnknownCount, int PlatformCeiling);

/// <summary>One campaign row of the limits screen, with the source of each value (R28.12, R28.14).</summary>
public record CampaignLimitRow
{
    public int CampaignId { get; init; }
    public string CampaignName { get; init; } = string.Empty;
    public int? SenderId { get; init; }
    public string? SenderName { get; init; }
    public int? SenderDailyCap { get; init; }

    /// <summary>True on the first row of each sender: its Daily_Cap is edited there and shown as shared on the others.</summary>
    public bool IsSenderCapEditable { get; init; }
    public int EmailDailyLimit { get; init; }

    /// <summary>False when no Campaign_Limits row exists and the default of R14.10 applies.</summary>
    public bool IsLimitStored { get; init; }
    public int FollowUpDelayBusinessDays { get; init; }
    public int EffectiveDailyLimit { get; init; }

    /// <summary>"account cap", "campaign limit", "platform ceiling", or null when they are equal.</summary>
    public string? LimitedBy { get; init; }
}

public record CampaignLimitInput(int CampaignId, int? EmailDailyLimit, int? FollowUpDelayBusinessDays);

public record SenderCapInput(int SenderId, int? DailyCap);

/// <summary>One entry of the activity log, with a readable area and action.</summary>
public record AssistantActivityRow(DateTime AtUtc, string Area, string Action, string? Detail, string? ActedByUserId, int? EntityId, string EntityType);

public record AssistantActivityPage(List<AssistantActivityRow> Rows, int TotalCount, int Page, int PageSize)
{
    public int TotalPages => TotalCount == 0 ? 1 : (int)Math.Ceiling((double)TotalCount / PageSize);
}

/// <summary>Which audit entries the activity log shows.</summary>
public enum AssistantActivityArea
{
    All,

    /// <summary>The assistant switch, campaign limits and pauses, sender caps and pauses.</summary>
    Settings,

    /// <summary>Email results, approvals, outcomes and suppressions.</summary>
    Emails
}

/// <summary>
/// The Cold Outreach assistant page (task 17.1, mockup tab 2, R14.11, R28.10 to R28.19): today's
/// figures per sender, the limits screen with one all-or-nothing save and one audit entry per
/// changed value, and the activity log read from [outreach].[AuditEntry]. The switch itself stays in
/// <see cref="ColdOutreachAssistantService"/>.
/// </summary>
public class ColdOutreachLimitsService
{
    public const int ActivityPageSize = 15;
    private const string CampaignAuditEntity = "Campaign";
    private const string SenderAuditEntity = "SenderAccount";
    private const byte ClosedCampaignStatus = 3;

    private static readonly string[] SettingsEntities = { "ColdOutreachAssistant", CampaignAuditEntity, SenderAuditEntity };
    private static readonly string[] EmailEntities = { "OutreachMessage", "OutcomeRecord", "Suppression" };

    private readonly BusinessEnhancedModuleRepository _grantRepository;
    private readonly SenderAccountRepository _senderRepository;
    private readonly ProspectCampaignRepository _campaignRepository;
    private readonly CampaignLimitRepository _limitRepository;
    private readonly OutreachQuotaRepository _quotaRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;
    private readonly OutreachOptions _options;

    public ColdOutreachLimitsService(
        BusinessEnhancedModuleRepository grantRepository,
        SenderAccountRepository senderRepository,
        ProspectCampaignRepository campaignRepository,
        CampaignLimitRepository limitRepository,
        OutreachQuotaRepository quotaRepository,
        OutreachMessageRepository messageRepository,
        AuditEntryRepository auditRepository,
        OutreachTransaction transaction,
        OutreachOptions options)
    {
        _grantRepository = grantRepository;
        _senderRepository = senderRepository;
        _campaignRepository = campaignRepository;
        _limitRepository = limitRepository;
        _quotaRepository = quotaRepository;
        _messageRepository = messageRepository;
        _auditRepository = auditRepository;
        _transaction = transaction;
        _options = options;
    }

    // ------------------------------------------------------------------ today

    public async Task<AssistantOverview> GetOverviewAsync(int businessId, DateTime nowUtc)
    {
        try
        {
            var isEnabled = await _grantRepository.IsAssistantEnabledAsync(businessId, PortalModules.ColdOutreach);
            var queued = await _messageRepository.GetQueuedBySenderAsync(businessId);
            var senders = new List<AssistantSenderToday>();

            foreach (var sender in await _senderRepository.GetAllForBusinessAsync(businessId))
            {
                if (sender.Status == SenderAccountStatus.PendingApproval)
                    continue;

                var hasZone = OutreachSchedule.TryGetTimeZone(sender.TimeZoneId, out _);
                var used = hasZone ? await _quotaRepository.GetSenderUsedAsync(sender.Id, OutreachSchedule.GetLocalDate(nowUtc, sender.TimeZoneId)) : 0;
                var cap = Math.Min(sender.DailyCap, _options.MaxDailyCap);
                queued.TryGetValue(sender.Id, out var queue);

                var (next, reason) = NextSend(isEnabled, sender, used, cap, queue.Count, queue.EarliestUtc, nowUtc);
                senders.Add(new AssistantSenderToday
                {
                    SenderId = sender.Id,
                    DisplayName = sender.DisplayName,
                    FromAddress = sender.FromAddress,
                    TimeZoneId = sender.TimeZoneId,
                    Status = sender.Status,
                    UsedToday = used,
                    DailyCap = cap,
                    QueuedCount = queue.Count,
                    NextSendUtc = next,
                    NoSendReason = reason
                });
            }

            var unknown = await _messageRepository.CountByStatusAsync(businessId, OutreachMessageStatus.Unknown);
            return new AssistantOverview(isEnabled, senders, unknown, _options.MaxDailyCap);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// The earliest moment the dispatcher may send the sender's next queued email: not before now,
    /// the spacing time or the message's own retry time, on the next local day when today's cap is
    /// used up, and inside the Send_Window. Campaign limits and checks at claim time can still hold it.
    /// </summary>
    public static (DateTime? NextUtc, string? Reason) NextSend(bool isAssistantEnabled, SenderAccount sender, int usedToday, int cap,
        int queuedCount, DateTime? earliestQueuedUtc, DateTime nowUtc)
    {
        if (!isAssistantEnabled)
            return (null, "the assistant is disabled");
        if (sender.Status != SenderAccountStatus.Active)
            return (null, sender.Status == SenderAccountStatus.Failing ? "the sender is failing" : "the sender is paused");
        if (queuedCount == 0)
            return (null, "nothing is queued");
        if (!OutreachSchedule.TryGetTimeZone(sender.TimeZoneId, out var timeZone))
            return (null, "the sender's time zone is not valid");

        var candidate = nowUtc;
        if (earliestQueuedUtc > candidate)
            candidate = earliestQueuedUtc.Value;
        if (sender.NextSendAtUtc > candidate)
            candidate = sender.NextSendAtUtc.Value;

        if (usedToday >= cap)
        {
            // Quota counts from zero at the next local midnight (R14.14).
            var localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), timeZone);
            var nextMidnight = DateTime.SpecifyKind(localNow.Date.AddDays(1), DateTimeKind.Unspecified);
            while (timeZone.IsInvalidTime(nextMidnight))
                nextMidnight = nextMidnight.AddMinutes(30);
            var midnightUtc = TimeZoneInfo.ConvertTimeToUtc(nextMidnight, timeZone);
            if (midnightUtc > candidate)
                candidate = midnightUtc;
        }

        var opening = OutreachSchedule.NextWindowOpeningUtc(candidate, sender.SendDaysMask, sender.SendWindowStartLocal,
            sender.SendWindowEndLocal, sender.TimeZoneId);
        return opening == null ? (null, "the sender has no send days") : (opening, null);
    }

    // ------------------------------------------------------------------ limits

    /// <summary>Every open email campaign of the business with its limits, the sender cap and the effective limit.</summary>
    public async Task<List<CampaignLimitRow>> GetLimitRowsAsync(int businessId)
    {
        try
        {
            var campaigns = (await _campaignRepository.GetAllByBusinessUnfilteredAsync(businessId))
                .Where(campaign => campaign.OutreachChannel == OutreachChannel.Email && campaign.Status != ClosedCampaignStatus)
                .OrderBy(campaign => campaign.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var limits = (await _limitRepository.GetAllForBusinessAsync(businessId)).ToDictionary(limit => limit.ProspectCampaignId);
            var senders = (await _senderRepository.GetAllForBusinessAsync(businessId)).ToDictionary(sender => sender.Id);

            var seenSenders = new HashSet<int>();
            var rows = new List<CampaignLimitRow>();
            foreach (var campaign in campaigns)
            {
                limits.TryGetValue(campaign.Id, out var limit);
                SenderAccount? sender = null;
                if (campaign.SenderAccountId.HasValue)
                    senders.TryGetValue(campaign.SenderAccountId.Value, out sender);

                var campaignLimit = limit?.EmailDailyLimit ?? CampaignOutreachService.DefaultEmailDailyLimit;
                var accountCap = sender?.DailyCap;
                rows.Add(new CampaignLimitRow
                {
                    CampaignId = campaign.Id,
                    CampaignName = campaign.Name,
                    SenderId = sender?.Id,
                    SenderName = sender == null ? null : $"{sender.DisplayName} ({sender.FromAddress})",
                    SenderDailyCap = accountCap,
                    IsSenderCapEditable = sender != null && seenSenders.Add(sender.Id),
                    EmailDailyLimit = campaignLimit,
                    IsLimitStored = limit != null,
                    FollowUpDelayBusinessDays = limit?.FollowUpDelayBusinessDays ?? CampaignOutreachService.DefaultFollowUpDelayBusinessDays,
                    EffectiveDailyLimit = OutreachSchedule.EffectiveDailyLimit(accountCap ?? _options.MaxDailyCap, campaignLimit, _options.MaxDailyCap),
                    LimitedBy = LimitedBy(accountCap, campaignLimit, _options.MaxDailyCap)
                });
            }

            return rows;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Which value sets the effective limit; null when the campaign limit itself is the lowest or all are equal.</summary>
    public static string? LimitedBy(int? accountCap, int campaignLimit, int platformCeiling)
    {
        var lowest = Math.Min(Math.Min(accountCap ?? int.MaxValue, campaignLimit), platformCeiling);
        if (campaignLimit == lowest)
            return null;
        return accountCap == lowest ? "account cap" : "platform ceiling";
    }

    /// <summary>
    /// Saves every submitted value or none (R28.15, R28.16): each value is checked first and every
    /// invalid field is named with its permitted range. Then, in one transaction, only changed values
    /// are written, with one audit entry each (R14.11, R28.17). Returns the number of changed values.
    /// </summary>
    public async Task<ServiceResult<int>> SaveLimitsAsync(int businessId, IReadOnlyCollection<CampaignLimitInput> campaignInputs,
        IReadOnlyCollection<SenderCapInput> senderInputs, string userId)
    {
        try
        {
            var rows = (await GetLimitRowsAsync(businessId)).ToDictionary(row => row.CampaignId);
            var senders = (await _senderRepository.GetAllForBusinessAsync(businessId)).ToDictionary(sender => sender.Id);
            var errors = new List<string>();
            var ceiling = _options.MaxDailyCap;
            var maxDelay = _options.MaxFollowUpDelayBusinessDays;

            foreach (var input in campaignInputs)
            {
                if (!rows.TryGetValue(input.CampaignId, out var row))
                {
                    errors.Add("A campaign in the list was not found or no longer uses email. Reload the page.");
                    continue;
                }
                if (input.EmailDailyLimit is not { } limit || limit < 1 || limit > ceiling)
                    errors.Add($"{row.CampaignName}: campaign daily limit must be a whole number from 1 to {ceiling}.");
                if (input.FollowUpDelayBusinessDays is not { } delay || delay < 1 || delay > maxDelay)
                    errors.Add($"{row.CampaignName}: follow-up delay must be a whole number of business days from 1 to {maxDelay}.");
            }

            foreach (var input in senderInputs)
            {
                if (!senders.TryGetValue(input.SenderId, out var sender))
                {
                    errors.Add("A sender account in the list was not found. Reload the page.");
                    continue;
                }
                if (input.DailyCap is not { } cap || cap < 1 || cap > ceiling)
                    errors.Add($"{sender.DisplayName} ({sender.FromAddress}): account daily cap must be a whole number from 1 to {ceiling}.");
            }

            if (campaignInputs.Select(input => input.CampaignId).Distinct().Count() != campaignInputs.Count
                || senderInputs.Select(input => input.SenderId).Distinct().Count() != senderInputs.Count)
                errors.Add("A campaign or sender appears twice. Reload the page.");

            if (errors.Count > 0)
                return new ServiceResult<int> { Success = false, Message = string.Join("\n", errors.Distinct()) };

            var changed = await _transaction.RunAsync(async () =>
            {
                var count = 0;
                foreach (var input in campaignInputs)
                {
                    var row = rows[input.CampaignId];
                    var limit = input.EmailDailyLimit!.Value;
                    var delay = input.FollowUpDelayBusinessDays!.Value;
                    if (limit == row.EmailDailyLimit && delay == row.FollowUpDelayBusinessDays && row.IsLimitStored)
                        continue;

                    await _limitRepository.UpsertAsync(new CampaignLimit
                    {
                        BusinessId = businessId,
                        ProspectCampaignId = input.CampaignId,
                        EmailDailyLimit = limit,
                        FollowUpDelayBusinessDays = delay,
                        UpdatedByUserId = userId
                    });

                    if (limit != row.EmailDailyLimit)
                    {
                        await AuditAsync(businessId, CampaignAuditEntity, input.CampaignId, "LimitChanged", userId,
                            $"{row.CampaignName}: campaign daily limit {row.EmailDailyLimit} -> {limit}.");
                        count++;
                    }
                    if (delay != row.FollowUpDelayBusinessDays)
                    {
                        await AuditAsync(businessId, CampaignAuditEntity, input.CampaignId, "LimitChanged", userId,
                            $"{row.CampaignName}: follow-up delay {row.FollowUpDelayBusinessDays} -> {delay} business days.");
                        count++;
                    }
                }

                foreach (var input in senderInputs)
                {
                    var sender = senders[input.SenderId];
                    var cap = input.DailyCap!.Value;
                    if (cap == sender.DailyCap)
                        continue;
                    if (!await _senderRepository.UpdateDailyCapAsync(sender.Id, businessId, cap))
                        throw new InvalidOperationException("The sender account changed during the save.");
                    await AuditAsync(businessId, SenderAuditEntity, sender.Id, "DailyCapChanged", userId,
                        $"{sender.DisplayName} ({sender.FromAddress}): account daily cap {sender.DailyCap} -> {cap}.");
                    count++;
                }

                return count;
            });

            return ServiceResult<int>.Ok(changed);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ activity log

    public async Task<AssistantActivityPage> GetActivityAsync(int businessId, AssistantActivityArea area, int page)
    {
        try
        {
            var types = area switch
            {
                AssistantActivityArea.Settings => SettingsEntities,
                AssistantActivityArea.Emails => EmailEntities,
                _ => SettingsEntities.Concat(EmailEntities).ToArray()
            };
            var (entries, total) = await _auditRepository.GetPageForBusinessAsync(businessId, types, page, ActivityPageSize);
            var totalPages = total == 0 ? 1 : (int)Math.Ceiling((double)total / ActivityPageSize);

            var rows = entries.Select(entry => new AssistantActivityRow(entry.CreatedAtUtc, AreaLabel(entry.EntityType),
                ActionLabel(entry.ActionType), entry.Detail, entry.ActedByUserId, entry.EntityId, entry.EntityType)).ToList();
            return new AssistantActivityPage(rows, total, Math.Clamp(page, 1, totalPages), ActivityPageSize);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public static string AreaLabel(string entityType) => entityType switch
    {
        "ColdOutreachAssistant" => "Assistant",
        CampaignAuditEntity => "Campaign",
        SenderAuditEntity => "Sender account",
        "OutreachMessage" => "Email",
        "OutcomeRecord" => "Outcome",
        "Suppression" => "Suppression",
        _ => entityType
    };

    /// <summary>"LimitChanged" becomes "Limit changed"; the stored action names are PascalCase.</summary>
    public static string ActionLabel(string actionType)
    {
        if (string.IsNullOrEmpty(actionType))
            return string.Empty;
        var builder = new System.Text.StringBuilder(actionType.Length + 8);
        for (var index = 0; index < actionType.Length; index++)
        {
            var character = actionType[index];
            if (index > 0 && char.IsUpper(character) && !char.IsUpper(actionType[index - 1]))
            {
                builder.Append(' ');
                builder.Append(char.ToLowerInvariant(character));
            }
            else
            {
                builder.Append(character);
            }
        }
        return builder.ToString();
    }

    private Task<int> AuditAsync(int businessId, string entityType, int entityId, string action, string userId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = entityType,
            EntityId = entityId,
            ActionType = action,
            ActedByUserId = userId,
            Detail = detail
        });
}
