using Microsoft.Extensions.Logging;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// The writes after a message becomes Accepted (R12.2 to R12.6, R23.7, R28.11): one ProspectActivity
/// of type Email, linked through OutreachMessage.ProspectActivityId so a repeated write creates no
/// second one, and for the first email the prospect moves Ready to Contacting, all in one
/// transaction, with an audit entry of the write (the outcome entry itself is written by the
/// dispatcher). Nothing contains the body or a secret. Dry-run messages write
/// nothing. A failed write leaves the message Accepted and is retried; the email is never re-sent.
/// </summary>
public class OutreachAfterAcceptanceService
{
    public const byte ActivityTypeEmail = 3;
    public const byte ProspectStatusReady = 2;
    public const byte ProspectStatusContacting = 3;
    public const int MaxWriteRetries = 3;
    private const string AuditEntity = "OutreachMessage";

    private readonly OutreachMessageRepository _messageRepository;
    private readonly ProspectActivityRepository _activityRepository;
    private readonly ProspectRepository _prospectRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;
    private readonly ILogger<OutreachAfterAcceptanceService> _logger;

    public OutreachAfterAcceptanceService(
        OutreachMessageRepository messageRepository,
        ProspectActivityRepository activityRepository,
        ProspectRepository prospectRepository,
        AuditEntryRepository auditRepository,
        OutreachTransaction transaction,
        ILogger<OutreachAfterAcceptanceService> logger)
    {
        _messageRepository = messageRepository;
        _activityRepository = activityRepository;
        _prospectRepository = prospectRepository;
        _auditRepository = auditRepository;
        _transaction = transaction;
        _logger = logger;
    }

    /// <summary>
    /// Writes the activity for an Accepted message. Returns true when the activity exists afterwards
    /// (written now or earlier), false when every attempt failed (logged; the message stays Accepted).
    /// </summary>
    public async Task<bool> WriteWithRetriesAsync(int businessId, int messageId)
    {
        for (var attempt = 0; attempt <= MaxWriteRetries; attempt++)
        {
            try
            {
                await WriteAsync(businessId, messageId);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "After-acceptance write for outreach message {MessageId} failed (attempt {Attempt} of {Max}).",
                    messageId, attempt + 1, MaxWriteRetries + 1);
                if (attempt < MaxWriteRetries)
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)));
            }
        }
        return false;
    }

    /// <summary>
    /// One idempotent write. Returns true when it wrote the activity now, false when there was nothing
    /// to do (dry run, not Accepted, or already written). Throws on a database error.
    /// </summary>
    public async Task<bool> WriteAsync(int businessId, int messageId)
    {
        try
        {
            return await _transaction.RunAsync(async () =>
            {
                var message = await _messageRepository.GetByIdAsync(messageId, businessId);
                if (message == null || message.IsDryRun || message.Status != OutreachMessageStatus.Accepted || message.ProspectActivityId.HasValue)
                    return false;

                var label = message.MessageSequence == 1 ? "Outreach email" : "Outreach follow-up";
                var activityId = await _activityRepository.InsertAsync(new ProspectActivity
                {
                    BusinessId = businessId,
                    ProspectId = message.ProspectId,
                    ActivityType = ActivityTypeEmail,
                    OccurredAtUtc = message.AcceptedAtUtc ?? DateTime.UtcNow,
                    PerformedByUserId = null,
                    IsFollowUp = false,
                    // Subject only; the body and any secret stay out of the timeline (R28.11).
                    Outcome = Truncate($"{label} accepted by the mail server: {message.Subject}", 200)
                });

                // The link is the idempotency key: if another write got there first, undo this one.
                if (!await _messageRepository.TrySetProspectActivityIdAsync(messageId, businessId, activityId))
                    throw new ConcurrentAfterAcceptanceException();

                var isContacting = message.MessageSequence == 1
                    && await _prospectRepository.TryAdvanceStatusAsync(message.ProspectId, businessId, ProspectStatusReady, ProspectStatusContacting);

                await _auditRepository.InsertAsync(new AuditEntry
                {
                    BusinessId = businessId,
                    EntityType = AuditEntity,
                    EntityId = messageId,
                    ActionType = "ActivityWritten",
                    ActedByUserId = "system",
                    Detail = $"Sequence {message.MessageSequence} accepted by the mail server; activity {activityId} written" +
                             (isContacting ? "; prospect moved to Contacting." : ".")
                });
                return true;
            });
        }
        catch (ConcurrentAfterAcceptanceException ex)
        {
            // The transaction rolled back the duplicate activity; the existing one stands.
            return false;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static string Truncate(string value, int maxLength) => value.Length > maxLength ? value[..maxLength] : value;

    private sealed class ConcurrentAfterAcceptanceException : Exception
    {
    }
}
