using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>What one scheduling pass changed for a business.</summary>
public record FollowUpScheduleResult(int DueDatesSet, int BecameDue, int ApprovalsExpired)
{
    public bool HasChanges => DueDatesSet + BecameDue + ApprovalsExpired > 0;
}

/// <summary>
/// The follow-up schedule (task 22.1, R14.16, R22.9, R22.13), run by the dispatcher every cycle:
/// <list type="number">
/// <item>expired review approvals go back to Due for review;</item>
/// <item>a follow-up whose first email was accepted gets its due date: the campaign's follow-up
/// delay in business days after the day of acceptance in the sender's time zone (this also covers
/// first emails accepted before follow-ups existed);</item>
/// <item>a follow-up whose due date has come (sender's local day) becomes Due for review, unless the
/// prospect has an email in Unknown status, which keeps it Not due until reconciled.</item>
/// </list>
/// Replies, opt-outs and bounces need no check here: recording them cancels the follow-up. Dates use
/// the sender's time zone, the one the send window uses (founder decision; no recipient time zone
/// is stored). An unknown time zone falls back to UTC.
/// </summary>
public class FollowUpScheduler
{
    private readonly OutreachMessageRepository _messageRepository;

    public FollowUpScheduler(OutreachMessageRepository messageRepository)
    {
        _messageRepository = messageRepository;
    }

    public async Task<FollowUpScheduleResult> RunAsync(int businessId, DateTime nowUtc)
    {
        try
        {
            var expired = await _messageRepository.ExpireFollowUpApprovalsAsync(businessId, nowUtc);

            var datesSet = 0;
            foreach (var row in await _messageRepository.GetFollowUpsWithoutDueDateAsync(businessId,
                         CampaignOutreachService.DefaultFollowUpDelayBusinessDays))
            {
                var dueDate = ComputeDueDate(row.InitialAcceptedAtUtc, row.TimeZoneId, row.DelayBusinessDays);
                if (await _messageRepository.SetFollowUpDueDateAsync(row.FollowUpId, businessId, dueDate))
                    datesSet++;
            }

            var becameDue = 0;
            foreach (var row in await _messageRepository.GetFollowUpsNotDueAsync(businessId))
            {
                if (!IsDue(row.DueDate, nowUtc, row.TimeZoneId))
                    continue;
                // R22.14, R16.8: an Unknown email keeps the follow-up waiting until it is reconciled.
                if (await _messageRepository.HasUnknownForProspectAsync(businessId, row.ProspectId))
                    continue;
                if (await _messageRepository.MarkFollowUpDueAsync(row.FollowUpId, businessId))
                    becameDue++;
            }

            return new FollowUpScheduleResult(datesSet, becameDue, expired);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The due date: <paramref name="delayBusinessDays"/> Monday-to-Friday days after the local day of acceptance.</summary>
    public static DateOnly ComputeDueDate(DateTime acceptedAtUtc, string? timeZoneId, int delayBusinessDays) =>
        OutreachSchedule.AddBusinessDays(LocalDate(acceptedAtUtc, timeZoneId), Math.Max(0, delayBusinessDays));

    /// <summary>True from the start of the due date in the sender's time zone.</summary>
    public static bool IsDue(DateOnly dueDate, DateTime nowUtc, string? timeZoneId) =>
        LocalDate(nowUtc, timeZoneId) >= dueDate;

    /// <summary>The end of the current local day (23:59:59) in the sender's time zone, in UTC (R22.12).</summary>
    public static DateTime ApprovalExpiresAtUtc(DateTime nowUtc, string? timeZoneId)
    {
        OutreachSchedule.TryGetTimeZone(timeZoneId, out var timeZone);
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), timeZone);
        var endOfDay = DateTime.SpecifyKind(localNow.Date.AddDays(1).AddSeconds(-1), DateTimeKind.Unspecified);
        // 23:59:59 never falls in a daylight-saving gap (changes happen at night, not at midnight in
        // the pilot zones); step back an hour if a zone ever puts one there.
        while (timeZone.IsInvalidTime(endOfDay))
            endOfDay = endOfDay.AddHours(-1);
        return TimeZoneInfo.ConvertTimeToUtc(endOfDay, timeZone);
    }

    private static DateOnly LocalDate(DateTime utc, string? timeZoneId)
    {
        OutreachSchedule.TryGetTimeZone(timeZoneId, out var timeZone);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), timeZone));
    }
}
