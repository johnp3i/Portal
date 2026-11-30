using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Result of adding a suppression entry.</summary>
/// <param name="IsCreated">False when an entry for the key already existed; it is left unchanged.</param>
/// <param name="CancelledMessages">Unsent messages cancelled because of the new entry.</param>
public record SuppressionAddResult(bool IsCreated, int SuppressionId, int CancelledMessages);

/// <summary>
/// The tenant-wide suppression registry (R21). An address entry blocks that address; a domain
/// entry blocks exactly that domain and never its subdomains (R21.3). A new entry cancels the
/// unsent messages it blocks. Removal is Super_Admin only, with a reason and an audit entry
/// (R21.12, R21.13). Used by approval, import, the dispatcher, opt-out and outcomes.
/// </summary>
public class SuppressionService
{
    public const int MaxReasonLength = 500;
    private const string AuditEntity = "Suppression";

    private readonly SuppressionRepository _suppressionRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly AuditEntryRepository _auditRepository;

    public SuppressionService(
        SuppressionRepository suppressionRepository,
        OutreachMessageRepository messageRepository,
        AuditEntryRepository auditRepository)
    {
        _suppressionRepository = suppressionRepository;
        _messageRepository = messageRepository;
        _auditRepository = auditRepository;
    }

    /// <summary>The entries that block an address: its own entry and its exact domain's entry (R21.3, R21.4).</summary>
    public async Task<List<Suppression>> FindMatchesAsync(int businessId, string? address)
    {
        try
        {
            var normalized = EmailAddressHelper.Normalize(address);
            if (normalized == null)
                return new List<Suppression>();
            return await _suppressionRepository.FindMatchesAsync(businessId, normalized);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<bool> IsSuppressedAsync(int businessId, string? address) =>
        (await FindMatchesAsync(businessId, address)).Count > 0;

    /// <summary>
    /// Suppresses an address. An existing entry is never changed (R21.11). A new entry cancels the
    /// unsent messages to that address.
    /// </summary>
    public Task<SuppressionAddResult> SuppressAddressAsync(int businessId, string address, SuppressionSource source,
        string? reason, string? createdByUserId, int? outcomeRecordId = null) =>
        AddAsync(businessId, SuppressionKeyType.Address, EmailAddressHelper.Normalize(address), source, reason, createdByUserId, outcomeRecordId);

    /// <summary>Suppresses exactly one domain (not its subdomains).</summary>
    public Task<SuppressionAddResult> SuppressDomainAsync(int businessId, string domain, SuppressionSource source,
        string? reason, string? createdByUserId, int? outcomeRecordId = null) =>
        AddAsync(businessId, SuppressionKeyType.Domain, NormalizeDomain(domain), source, reason, createdByUserId, outcomeRecordId);

    /// <summary>
    /// Records an opt-out received by reply: a reason of 1 to 500 characters is required (R21.9, R21.10).
    /// </summary>
    public async Task<ServiceResult<SuppressionAddResult>> RecordReplyOptOutAsync(int businessId, string address, string? reason, string userId)
    {
        try
        {
            var trimmed = reason?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
                return ServiceResult<SuppressionAddResult>.Fail($"A reason of 1 to {MaxReasonLength} characters is required.");
            if (!EmailAddressHelper.IsValidFormat(address))
                return ServiceResult<SuppressionAddResult>.Fail("Enter a valid email address.");

            var result = await SuppressAddressAsync(businessId, address, SuppressionSource.Reply, trimmed, userId);
            return ServiceResult<SuppressionAddResult>.Ok(result);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Super_Admin removal with a reason and an audit entry (R21.12, R21.13).</summary>
    public async Task<ServiceResult> RemoveAsync(int businessId, int suppressionId, string? reason, string userId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("You are not authorised to remove suppression entries.");

            var trimmed = reason?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
                return ServiceResult.Fail($"A reason of 1 to {MaxReasonLength} characters is required.");

            var entry = await _suppressionRepository.GetByIdAsync(suppressionId, businessId);
            if (entry == null)
                return ServiceResult.Fail("Suppression entry not found.");

            if (!await _suppressionRepository.DeleteAsync(suppressionId, businessId))
                return ServiceResult.Fail("Suppression entry not found.");

            await _auditRepository.InsertAsync(new AuditEntry
            {
                BusinessId = businessId,
                EntityType = AuditEntity,
                EntityId = suppressionId,
                ActionType = "Removed",
                ActedByUserId = userId,
                Detail = $"Removed {entry.KeyType} {entry.KeyValue} (source {entry.Source}): {trimmed}"
            });
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public Task<PagedResult<Suppression>> GetPageAsync(int businessId, string? search, int page) =>
        _suppressionRepository.GetPageAsync(businessId, search, page);

    private async Task<SuppressionAddResult> AddAsync(int businessId, SuppressionKeyType keyType, string? key,
        SuppressionSource source, string? reason, string? createdByUserId, int? outcomeRecordId)
    {
        try
        {
            if (string.IsNullOrEmpty(key))
                throw new ArgumentException("A suppression key is required.", nameof(key));

            var trimmedReason = reason?.Trim();
            if (trimmedReason is { Length: > MaxReasonLength })
                trimmedReason = trimmedReason[..MaxReasonLength];

            var insert = await _suppressionRepository.InsertIfMissingAsync(new Suppression
            {
                BusinessId = businessId,
                KeyType = keyType,
                KeyValue = key,
                Reason = trimmedReason,
                Source = source,
                OutcomeRecordId = outcomeRecordId,
                CreatedByUserId = createdByUserId
            });

            if (!insert.IsCreated)
                return new SuppressionAddResult(false, insert.SuppressionId, 0);

            var cancelReason = "Suppressed: " + source;
            var cancelled = keyType == SuppressionKeyType.Address
                ? await _messageRepository.CancelUnsentForAddressAsync(businessId, key, cancelReason)
                : await _messageRepository.CancelUnsentForDomainAsync(businessId, key, cancelReason);

            return new SuppressionAddResult(true, insert.SuppressionId, cancelled);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static string? NormalizeDomain(string? domain)
    {
        var trimmed = domain?.Trim().TrimStart('@').TrimEnd('.').ToLowerInvariant();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
