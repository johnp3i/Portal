using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>The Cold Outreach assistant card state (R28.1 to R28.9).</summary>
public record ColdOutreachAssistantStatus(bool IsEnabled, int ActiveSenderCount);

/// <summary>
/// Enable and disable of the Cold Outreach assistant (task 11.3, R28). It is off by default and
/// never uses the generic assistant toggle. Enabling needs at least one approved, active sender
/// account. Disabling cancels every Draft, Approved and Queued message of the business in the same
/// transaction as the switch, and records the user and the number cancelled (R28.7, R28.8); messages
/// already in Sending finish (R28.9). The limits screen and full metrics are task 17.1.
/// </summary>
public class ColdOutreachAssistantService
{
    public const int MaxReasonLength = 500;
    private const string AuditEntity = "ColdOutreachAssistant";

    private readonly BusinessEnhancedModuleRepository _grantRepository;
    private readonly SenderAccountRepository _senderRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;

    public ColdOutreachAssistantService(
        BusinessEnhancedModuleRepository grantRepository,
        SenderAccountRepository senderRepository,
        OutreachMessageRepository messageRepository,
        AuditEntryRepository auditRepository,
        OutreachTransaction transaction)
    {
        _grantRepository = grantRepository;
        _senderRepository = senderRepository;
        _messageRepository = messageRepository;
        _auditRepository = auditRepository;
        _transaction = transaction;
    }

    public async Task<ColdOutreachAssistantStatus> GetStatusAsync(int businessId)
    {
        try
        {
            var isEnabled = await _grantRepository.IsAssistantEnabledAsync(businessId, PortalModules.ColdOutreach);
            var active = (await _senderRepository.GetByStatusAsync(businessId, SenderAccountStatus.Active))
                .Count(sender => !string.IsNullOrEmpty(sender.ApprovedByUserId));
            return new ColdOutreachAssistantStatus(isEnabled, active);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> EnableAsync(int businessId, string userId)
    {
        try
        {
            var status = await GetStatusAsync(businessId);
            if (status.ActiveSenderCount == 0)
                return ServiceResult.Fail("Add a sender account and have it approved before enabling the assistant.");

            await _transaction.RunAsync(async () =>
            {
                if (!await _grantRepository.SetAssistantEnabledAsync(businessId, PortalModules.ColdOutreach, true))
                    throw new InvalidOperationException("The Cold Outreach assistant type is missing (migration 237).");
                await AuditAsync(businessId, "Enabled", userId, "Cold Outreach assistant enabled.");
            });
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Disables and cancels unsent messages in one transaction; returns the number cancelled. The
    /// kill switch needs a reason of 1 to 500 characters (R25.2), recorded with the user and time.
    /// </summary>
    public async Task<ServiceResult<int>> DisableAsync(int businessId, string? reason, string userId)
    {
        try
        {
            var trimmed = reason?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
                return ServiceResult<int>.Fail($"A reason of 1 to {MaxReasonLength} characters is required.");

            var cancelled = await _transaction.RunAsync(async () =>
            {
                if (!await _grantRepository.SetAssistantEnabledAsync(businessId, PortalModules.ColdOutreach, false))
                    throw new InvalidOperationException("The Cold Outreach assistant type is missing (migration 237).");
                var count = await _messageRepository.CancelUnsentForBusinessAsync(businessId, "Cold Outreach assistant disabled: " + trimmed);
                await AuditAsync(businessId, "Disabled", userId, $"Cold Outreach assistant disabled: {trimmed}. {count} unsent message(s) cancelled.");
                return count;
            });
            return ServiceResult<int>.Ok(cancelled);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private Task<int> AuditAsync(int businessId, string action, string userId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            ActionType = action,
            ActedByUserId = userId,
            Detail = detail
        });
}
