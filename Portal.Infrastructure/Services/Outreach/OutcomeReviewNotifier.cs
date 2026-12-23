using System.Text;
using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities.Notification;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Notifications;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>What one notifier run sent.</summary>
public record OutcomeNotifierSummary(int DigestsSent, int RemindersSent);

/// <summary>
/// Tells people about automatic outcomes that wait for review (R34.23, R34.24). New Pending outcomes go out in one digest
/// per business, at most one an hour, to the Cold Outreach assistant's recipients (override list, with the owner as in the
/// other assistants) and to the designated reviewers. An outcome still Pending after the escalation period gets a reminder
/// to the same people and an administrator alert, so review never depends on one person. LastReminderAtUtc records when an
/// outcome was last announced; the time of the last digest is the audit entry "DigestSent". Plain text, no message content.
/// </summary>
public class OutcomeReviewNotifier
{
    private const string AuditEntity = "OutcomeReview";
    private const int MaxListed = 20;

    private readonly OutcomeRepository _outcomeRepository;
    private readonly OutcomeReviewerRepository _reviewerRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly BusinessEnhancedModuleRepository _moduleRepository;
    private readonly IDigestRecipientResolver _recipientResolver;
    private readonly IPortalUserEmailResolver _userEmailResolver;
    private readonly IOutreachAdminAlert _adminAlert;
    private readonly OutreachOptions _options;

    public OutcomeReviewNotifier(
        OutcomeRepository outcomeRepository,
        OutcomeReviewerRepository reviewerRepository,
        AuditEntryRepository auditRepository,
        BusinessEnhancedModuleRepository moduleRepository,
        IDigestRecipientResolver recipientResolver,
        IPortalUserEmailResolver userEmailResolver,
        IOutreachAdminAlert adminAlert,
        OutreachOptions options)
    {
        _outcomeRepository = outcomeRepository;
        _reviewerRepository = reviewerRepository;
        _auditRepository = auditRepository;
        _moduleRepository = moduleRepository;
        _recipientResolver = recipientResolver;
        _userEmailResolver = userEmailResolver;
        _adminAlert = adminAlert;
        _options = options;
    }

    public async Task<OutcomeNotifierSummary> RunAsync(DateTime nowUtc)
    {
        try
        {
            int digests = 0, reminders = 0;
            foreach (var businessId in await _outcomeRepository.GetBusinessIdsWithPendingAsync())
            {
                try
                {
                    var notices = await _outcomeRepository.GetPendingNoticesAsync(businessId);
                    var escalationCutoff = nowUtc.AddHours(-_options.OutcomeEscalationHours);

                    // Overdue first: an outcome announced (or found) longer ago than the escalation period.
                    var overdue = notices.Where(n => (n.LastReminderAtUtc ?? n.RecordedAtUtc) <= escalationCutoff).ToList();
                    if (overdue.Count > 0 && await SendAsync(businessId, overdue, isReminder: true, nowUtc))
                        reminders++;

                    // New ones, at most one digest an hour per business.
                    var fresh = notices.Where(n => n.LastReminderAtUtc == null && !overdue.Contains(n)).ToList();
                    if (fresh.Count > 0)
                    {
                        var lastDigest = await _auditRepository.GetLatestAtAsync(businessId, AuditEntity, "DigestSent");
                        if ((lastDigest == null || nowUtc - lastDigest.Value >= TimeSpan.FromMinutes(_options.OutcomeDigestMinutes))
                            && await SendAsync(businessId, fresh, isReminder: false, nowUtc))
                            digests++;
                    }
                }
                catch (Exception ex)
                {
                    // One business failing never stops the others; the outcomes are announced at the next run.
                    await SafeAlertAsync($"outcome-notify:{businessId}", businessId,
                        $"Notifying about automatic outcomes waiting for review failed ({ex.GetType().Name}). It is tried again at the next run.");
                }
            }

            return new OutcomeNotifierSummary(digests, reminders);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sends one message to everyone who should know; false when there is nobody to send to (nothing is marked then).</summary>
    private async Task<bool> SendAsync(int businessId, List<PendingOutcomeNotice> notices, bool isReminder, DateTime nowUtc)
    {
        var recipients = await ResolveRecipientsAsync(businessId);
        if (recipients.Count == 0)
        {
            await SafeAlertAsync($"outcome-recipients:{businessId}", businessId,
                $"{notices.Count} automatic outcome(s) wait for review but no recipient could be found. Set recipients in the Cold Outreach assistant settings or designate a reviewer.");
            return false;
        }

        var subject = isReminder
            ? $"Reminder: {notices.Count} automatic outcome(s) still wait for review"
            : $"{notices.Count} new automatic outcome(s) wait for review";

        await _adminAlert.SendDigestAsync(recipients, subject, BuildBody(notices, isReminder));
        await _outcomeRepository.MarkNotifiedAsync(businessId, notices.Select(n => n.OutcomeId).ToList());
        await _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            EntityId = 0,
            ActionType = isReminder ? "ReminderSent" : "DigestSent",
            ActedByUserId = "system",
            Detail = $"{notices.Count} outcome(s) announced to {recipients.Count} recipient(s)."
        });

        if (isReminder)
        {
            var oldest = notices.Min(n => n.RecordedAtUtc);
            await SafeAlertAsync($"outcome-overdue:{businessId}", businessId,
                $"{notices.Count} automatic outcome(s) have waited for review for more than {_options.OutcomeEscalationHours} hours (the oldest since {oldest:dd MMM HH:mm} UTC). Reviewers were reminded; the addresses are already suppressed.");
        }

        return true;
    }

    private string BuildBody(List<PendingOutcomeNotice> notices, bool isReminder)
    {
        var text = new StringBuilder();
        text.AppendLine(isReminder
            ? "These automatic outcomes from the reply mailbox are still waiting for review:"
            : "The reply mailbox reader recorded these obvious cases automatically. Please confirm or reject each one:");
        text.AppendLine();

        foreach (var notice in notices.Take(MaxListed))
            text.AppendLine($"- {notice.ProspectName}: {OutcomeService.Label(notice.Type)} (found {notice.RecordedAtUtc:dd MMM HH:mm} UTC)");
        if (notices.Count > MaxListed)
            text.AppendLine($"... and {notices.Count - MaxListed} more.");

        text.AppendLine();
        var baseUrl = _options.OptOutBaseUrl?.TrimEnd('/');
        text.AppendLine(string.IsNullOrEmpty(baseUrl)
            ? "Open Outcome review in the Portal to confirm or reject them."
            : $"Review them here: {baseUrl}/Outreach/OutcomeReview");
        text.AppendLine("Bad addresses are already suppressed while an outcome waits. The text of a reply is never read.");
        return text.ToString();
    }

    private async Task<List<string>> ResolveRecipientsAsync(int businessId)
    {
        var addresses = new List<string>();

        var setting = await _moduleRepository.GetAssistantRecipientSettingAsync(businessId, PortalModules.ColdOutreach);
        var resolved = await _recipientResolver.ResolveAsync(businessId, setting == null
            ? null
            : new BusinessAssistantSetting { RecipientOverride = setting.Value.RecipientOverride, IsRecipientOwnerIncluded = setting.Value.IsOwnerIncluded });
        if (resolved != null)
        {
            addresses.Add(resolved.PrimaryEmail);
            addresses.AddRange(resolved.CcEmails);
        }

        foreach (var reviewer in await _reviewerRepository.GetForBusinessAsync(businessId))
        {
            var email = await _userEmailResolver.ResolveByUserIdAsync(reviewer.UserId);
            if (!string.IsNullOrWhiteSpace(email))
                addresses.Add(email.Trim());
        }

        return addresses.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task SafeAlertAsync(string key, int businessId, string message)
    {
        try
        {
            await _adminAlert.RaiseAsync(key, message, businessId);
        }
        catch (Exception ex)
        {
            // An alert that cannot be sent must not stop the notifier.
        }
    }
}
