using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Scope shown next to each go-live item (R24.10).</summary>
public enum GoLiveScope
{
    Market,
    Sender,
    Campaign
}

/// <summary>One go-live item as displayed on the campaign page.</summary>
public record GoLiveItemStatus(int Number, string Name, GoLiveScope Scope, bool IsComplete, bool IsRecordable,
    ReadinessItemKey? ItemKey, string? CompletedByUserId, DateTime? CompletedAtUtc, string? Note, string? ClearReason);

/// <summary>The four gating items of a campaign plus the non-gating DKIM note (R24.1, R24.11).</summary>
public record GoLiveChecklist(IReadOnlyList<GoLiveItemStatus> Items, GoLiveItemStatus DkimNote)
{
    /// <summary>Complete only when all four gating items are complete; the DKIM note never counts.</summary>
    public bool IsComplete => Items.Count == 4 && Items.All(item => item.IsComplete);
}

/// <summary>
/// The Go_Live_Checklist (R24): item 1 computed from the Compliance_Policy, items 2 and 3 recorded
/// once per Sender_Account, item 4 recorded per campaign. Only a Super_Admin or the founder user of
/// Outreach_Options may record or clear an item (R24.4).
/// </summary>
public class ReadinessService
{
    public const int MaxNoteLength = 500;
    public const int MaxReasonLength = 500;
    private const string AuditEntity = "ReadinessItem";

    private readonly ReadinessItemRepository _readinessRepository;
    private readonly ProspectCampaignRepository _campaignRepository;
    private readonly CompliancePolicyService _policyService;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachOptions _options;

    public ReadinessService(
        ReadinessItemRepository readinessRepository,
        ProspectCampaignRepository campaignRepository,
        CompliancePolicyService policyService,
        AuditEntryRepository auditRepository,
        OutreachOptions options)
    {
        _readinessRepository = readinessRepository;
        _campaignRepository = campaignRepository;
        _policyService = policyService;
        _auditRepository = auditRepository;
        _options = options;
    }

    /// <summary>True for a Super_Admin or the configured founder user (R24.4).</summary>
    public bool CanRecord(string? userId, bool isSuperAdmin) =>
        isSuperAdmin || (!string.IsNullOrWhiteSpace(_options.FounderUserId) && string.Equals(userId, _options.FounderUserId, StringComparison.Ordinal));

    /// <summary>Computes the checklist of a campaign from current data (tenant-less; used by the dispatcher too).</summary>
    public async Task<GoLiveChecklist?> GetChecklistAsync(int businessId, int campaignId)
    {
        try
        {
            var campaign = await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId);
            if (campaign == null)
                return null;

            var policy = await _policyService.GetApprovedAsync(businessId, campaign.MarketCode);
            var senderItems = campaign.SenderAccountId.HasValue
                ? await _readinessRepository.GetForSenderAsync(businessId, campaign.SenderAccountId.Value)
                : new List<ReadinessItem>();
            var campaignItems = await _readinessRepository.GetForCampaignAsync(businessId, campaignId);

            GoLiveItemStatus Recorded(int number, string name, GoLiveScope scope, ReadinessItemKey key, List<ReadinessItem> source)
            {
                var item = source.FirstOrDefault(i => i.ItemKey == key);
                var complete = item is { IsCompleted: true };
                return new GoLiveItemStatus(number, name, scope, complete, IsRecordable: true, key,
                    complete ? item!.CompletedByUserId : null, complete ? item!.CompletedAtUtc : null,
                    complete ? item!.Note : null, item?.ClearReason);
            }

            var items = new List<GoLiveItemStatus>
            {
                new(1, "Compliance policy approved for the market", GoLiveScope.Market, policy != null, IsRecordable: false, null,
                    policy?.ApprovedByUserId, policy?.ApprovedAtUtc, policy == null ? null : $"{policy.MarketCode} v{policy.VersionNumber}", null),
                Recorded(2, "Mail authentication verified", GoLiveScope.Sender, ReadinessItemKey.MailAuthentication, senderItems),
                Recorded(3, "Opt-out tested", GoLiveScope.Sender, ReadinessItemKey.OptOutTested, senderItems),
                Recorded(4, "Dry run passed in Gmail and Outlook", GoLiveScope.Campaign, ReadinessItemKey.DryRunPassed, campaignItems)
            };

            var dkim = Recorded(0, "DKIM covers the List-Unsubscribe headers (not gating)", GoLiveScope.Sender,
                ReadinessItemKey.DkimHeaderVerification, senderItems);

            return new GoLiveChecklist(items, dkim);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Records a sender item (MailAuthentication, OptOutTested or the DKIM note).</summary>
    public async Task<ServiceResult> CompleteSenderItemAsync(int businessId, int senderAccountId, ReadinessItemKey key,
        string? note, string userId, bool isSuperAdmin)
    {
        try
        {
            if (key is not (ReadinessItemKey.MailAuthentication or ReadinessItemKey.OptOutTested or ReadinessItemKey.DkimHeaderVerification))
                return ServiceResult.Fail("This item is not recorded per sender account.");

            var error = ValidateComplete(note, userId, isSuperAdmin);
            if (error != null)
                return ServiceResult.Fail(error);

            var existing = (await _readinessRepository.GetForSenderAsync(businessId, senderAccountId)).FirstOrDefault(i => i.ItemKey == key);
            if (existing is { IsCompleted: true })
                return ServiceResult.Fail("This item is already completed.");

            await _readinessRepository.CompleteSenderItemAsync(businessId, senderAccountId, key, userId, Clean(note));
            await AuditAsync(businessId, senderAccountId, $"Completed:{key}", userId, Clean(note) ?? "Completed.");
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Records the campaign item (DryRunPassed).</summary>
    public async Task<ServiceResult> CompleteDryRunItemAsync(int businessId, int campaignId, string? note, string userId, bool isSuperAdmin)
    {
        try
        {
            var error = ValidateComplete(note, userId, isSuperAdmin);
            if (error != null)
                return ServiceResult.Fail(error);

            var existing = (await _readinessRepository.GetForCampaignAsync(businessId, campaignId))
                .FirstOrDefault(i => i.ItemKey == ReadinessItemKey.DryRunPassed);
            if (existing is { IsCompleted: true })
                return ServiceResult.Fail("This item is already completed.");

            await _readinessRepository.CompleteCampaignItemAsync(businessId, campaignId, ReadinessItemKey.DryRunPassed, userId, Clean(note));
            await AuditAsync(businessId, campaignId, "Completed:DryRunPassed", userId, Clean(note) ?? "Completed.");
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> ClearSenderItemAsync(int businessId, int senderAccountId, ReadinessItemKey key,
        string? reason, string userId, bool isSuperAdmin)
    {
        try
        {
            var error = ValidateClear(reason, userId, isSuperAdmin);
            if (error != null)
                return ServiceResult.Fail(error);

            if (!await _readinessRepository.ClearSenderItemAsync(businessId, senderAccountId, key, userId, reason!.Trim()))
                return ServiceResult.Fail("This item is not completed.");

            await AuditAsync(businessId, senderAccountId, $"Cleared:{key}", userId, reason.Trim());
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> ClearDryRunItemAsync(int businessId, int campaignId, string? reason, string userId, bool isSuperAdmin)
    {
        try
        {
            var error = ValidateClear(reason, userId, isSuperAdmin);
            if (error != null)
                return ServiceResult.Fail(error);

            if (!await _readinessRepository.ClearCampaignItemAsync(businessId, campaignId, ReadinessItemKey.DryRunPassed, userId, reason!.Trim()))
                return ServiceResult.Fail("This item is not completed.");

            await AuditAsync(businessId, campaignId, "Cleared:DryRunPassed", userId, reason.Trim());
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private string? ValidateComplete(string? note, string userId, bool isSuperAdmin)
    {
        if (!CanRecord(userId, isSuperAdmin))
            return "You are not permitted to record go-live items.";
        if (note != null && note.Trim().Length > MaxNoteLength)
            return $"The note must be at most {MaxNoteLength} characters.";
        return null;
    }

    private string? ValidateClear(string? reason, string userId, bool isSuperAdmin)
    {
        if (!CanRecord(userId, isSuperAdmin))
            return "You are not permitted to clear go-live items.";
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
            return $"A reason of 1 to {MaxReasonLength} characters is required.";
        return null;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Task<int> AuditAsync(int businessId, int entityId, string action, string userId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            EntityId = entityId,
            ActionType = action,
            ActedByUserId = userId,
            Detail = detail
        });
}
