using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Editable fields of a Delivery_Failure_Rule. Id 0 creates a rule.</summary>
public record DeliveryFailureRuleInput
{
    public int Id { get; init; }
    public string? ReasonName { get; init; }
    public string? EnhancedStatusCode { get; init; }
    public int? SmtpReplyCode { get; init; }
    public string? ResponseTextPattern { get; init; }
    public DeliveryFailureClass FailureClass { get; init; }
    public int RetryCount { get; init; }
    public int InitialBackoffSeconds { get; init; }
    public DeliveryFailureAction Action { get; init; }
    public bool IsHardBounce { get; init; }
    public int Priority { get; init; }
    public bool IsActive { get; init; } = true;
}

/// <summary>
/// The failure rules admin screen's rules (R33.10): a Super_Admin creates, edits, deactivates and re-prioritises
/// Delivery_Failure_Rules. Every rule passes <see cref="DeliveryFailureService.Validate"/>, every change is audited with the old
/// and new values (platform-wide, no business), and the dispatcher reads the active rules at the start of each cycle, so a change
/// applies from the next cycle without a restart. Rules are never deleted: a rule that is no longer wanted is deactivated.
/// </summary>
public class DeliveryFailureRuleService
{
    public const string AuditEntity = "DeliveryFailureRule";

    private readonly DeliveryFailureRuleRepository _repository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;
    private readonly OutreachOptions _options;

    public DeliveryFailureRuleService(
        DeliveryFailureRuleRepository repository,
        AuditEntryRepository auditRepository,
        OutreachTransaction transaction,
        OutreachOptions options)
    {
        _repository = repository;
        _auditRepository = auditRepository;
        _transaction = transaction;
        _options = options;
    }

    /// <summary>Every rule, active and inactive, ordered by reason then priority.</summary>
    public Task<List<DeliveryFailureRule>> GetAllAsync() => _repository.GetAllAsync();

    public async Task<ServiceResult> SaveAsync(DeliveryFailureRuleInput input, string userId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can change delivery failure rules.");

            var rule = ToEntity(input, userId);
            var errors = DeliveryFailureService.Validate(rule, _options.MaxSmtpAttempts);
            if (errors.Count > 0)
                return ServiceResult.Fail(string.Join(" ", errors));

            DeliveryFailureRule? current = null;
            if (input.Id > 0)
            {
                current = await _repository.GetByIdAsync(input.Id);
                if (current == null)
                    return ServiceResult.Fail("Rule not found.");
            }

            var id = await _transaction.RunAsync(async () =>
            {
                int savedId;
                if (current == null)
                {
                    savedId = await _repository.InsertAsync(rule);
                    await AuditAsync(savedId, "Created", userId, "Created: " + Describe(rule));
                }
                else
                {
                    rule.Id = current.Id;
                    if (!await _repository.UpdateAsync(rule))
                        throw new InvalidOperationException("The rule changed while it was saved.");
                    savedId = current.Id;
                    await AuditAsync(savedId, current.IsActive == rule.IsActive ? "Updated" : (rule.IsActive ? "Activated" : "Deactivated"), userId,
                        $"Changed from [{Describe(current)}] to [{Describe(rule)}].");
                }

                return savedId;
            });

            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Activates or deactivates a rule without touching anything else.</summary>
    public async Task<ServiceResult> SetActiveAsync(int id, bool isActive, string userId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can change delivery failure rules.");

            var current = await _repository.GetByIdAsync(id);
            if (current == null)
                return ServiceResult.Fail("Rule not found.");
            if (current.IsActive == isActive)
                return ServiceResult.Ok(id);

            return await SaveAsync(new DeliveryFailureRuleInput
            {
                Id = current.Id,
                ReasonName = current.ReasonName,
                EnhancedStatusCode = current.EnhancedStatusCode,
                SmtpReplyCode = current.SmtpReplyCode,
                ResponseTextPattern = current.ResponseTextPattern,
                FailureClass = current.FailureClass,
                RetryCount = current.RetryCount,
                InitialBackoffSeconds = current.InitialBackoffSeconds,
                Action = current.Action,
                IsHardBounce = current.IsHardBounce,
                Priority = current.Priority,
                IsActive = isActive
            }, userId, isSuperAdmin);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static DeliveryFailureRule ToEntity(DeliveryFailureRuleInput input, string userId) => new()
    {
        Id = input.Id,
        ReasonName = input.ReasonName?.Trim() ?? string.Empty,
        EnhancedStatusCode = string.IsNullOrWhiteSpace(input.EnhancedStatusCode) ? null : input.EnhancedStatusCode.Trim(),
        SmtpReplyCode = input.SmtpReplyCode,
        ResponseTextPattern = string.IsNullOrWhiteSpace(input.ResponseTextPattern) ? null : input.ResponseTextPattern.Trim(),
        FailureClass = input.FailureClass,
        RetryCount = input.RetryCount,
        InitialBackoffSeconds = input.InitialBackoffSeconds,
        Action = input.Action,
        IsHardBounce = input.IsHardBounce,
        Priority = input.Priority,
        IsActive = input.IsActive,
        UpdatedByUserId = userId
    };

    /// <summary>A one-line description of a rule for the audit trail.</summary>
    private static string Describe(DeliveryFailureRule rule) =>
        $"{rule.ReasonName}; code {rule.EnhancedStatusCode ?? "-"}/{(rule.SmtpReplyCode?.ToString() ?? "-")}/{(rule.ResponseTextPattern == null ? "-" : "text")}; " +
        $"class {rule.FailureClass}; retries {rule.RetryCount} after {rule.InitialBackoffSeconds}s; action {rule.Action}; " +
        $"hard bounce {(rule.IsHardBounce ? "yes" : "no")}; priority {rule.Priority}; {(rule.IsActive ? "active" : "inactive")}";

    private Task<int> AuditAsync(int ruleId, string action, string userId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = null,
            EntityType = AuditEntity,
            EntityId = ruleId,
            ActionType = action,
            ActedByUserId = userId,
            Detail = detail.Length > 1000 ? detail[..1000] : detail
        });
}
