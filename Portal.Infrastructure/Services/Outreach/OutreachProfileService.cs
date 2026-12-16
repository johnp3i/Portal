using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Editable Outreach_Profile fields (R4.1). There is no registration number field (R4.2).</summary>
public record OutreachProfileInput
{
    public string? ProfileName { get; init; }
    public string? PlatformName { get; init; }
    public string? LegalEntityName { get; init; }
    public string? RegistrationJurisdiction { get; init; }
    public string? RegisteredOfficeAddress { get; init; }
    public string? PrivacyNoticeUrl { get; init; }
    public string? ContactEmail { get; init; }
    public string? ProductUrl { get; init; }
    public string? OptOutWording { get; init; }
    public string? OptOutBaseUrl { get; init; }
}

/// <summary>Result of a profile edit: how many approvals were invalidated (R4.10).</summary>
public record OutreachProfileUpdateResult(int RevokedApprovals);

/// <summary>
/// Outreach_Profile rules (R4, R24.9): validation, the completeness check for activation, the
/// registration number from the business profile, approval invalidation on edit and the clearing
/// of the opt-out readiness item when opt-out related fields change.
/// </summary>
public class OutreachProfileService
{
    private const string AuditEntity = "OutreachProfile";

    private readonly OutreachProfileRepository _profileRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly ReadinessItemRepository _readinessRepository;
    private readonly AuditEntryRepository _auditRepository;

    public OutreachProfileService(
        OutreachProfileRepository profileRepository,
        OutreachMessageRepository messageRepository,
        ReadinessItemRepository readinessRepository,
        AuditEntryRepository auditRepository)
    {
        _profileRepository = profileRepository;
        _messageRepository = messageRepository;
        _readinessRepository = readinessRepository;
        _auditRepository = auditRepository;
    }

    public Task<List<OutreachProfile>> GetAllAsync(int businessId) => _profileRepository.GetAllForBusinessAsync(businessId);

    public Task<OutreachProfile?> GetAsync(int businessId, int id) => _profileRepository.GetByIdAsync(id, businessId);

    /// <summary>How many sender accounts and campaigns use the profile, for the profile list.</summary>
    public async Task<(int SenderCount, int CampaignCount)> GetUsageAsync(int businessId, int id)
    {
        try
        {
            var senders = await _profileRepository.GetSenderAccountIdsUsingProfileAsync(businessId, id);
            var campaigns = await _profileRepository.GetCampaignIdsUsingProfileAsync(businessId, id);
            return (senders.Count, campaigns.Count);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The trimmed registration number, or null when empty; never generated or defaulted (R4.2).</summary>
    public async Task<string?> GetRegistrationNumberAsync(int businessId)
    {
        try
        {
            var value = await _profileRepository.GetCompanyRegistrationNumberAsync(businessId);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> CreateAsync(int businessId, OutreachProfileInput input, string actorUserId)
    {
        try
        {
            var errors = Validate(input);
            if (errors.Count > 0)
                return ServiceResult.Fail(string.Join(" ", errors));

            var id = await _profileRepository.InsertAsync(ToEntity(businessId, input));
            await AuditAsync(businessId, id, "Created", actorUserId, "Profile created.");
            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Saves an edit; on failure the stored values are kept (R4.4). Approved and Queued messages
    /// using the profile go back to Draft (R4.10). Opt-out related changes clear the opt-out
    /// readiness item of every sender used with the profile (R24.9).
    /// </summary>
    public async Task<ServiceResult<OutreachProfileUpdateResult>> UpdateAsync(int businessId, int id, OutreachProfileInput input, string actorUserId)
    {
        try
        {
            var current = await _profileRepository.GetByIdAsync(id, businessId);
            if (current == null)
                return ServiceResult<OutreachProfileUpdateResult>.Fail("Profile not found.");

            var errors = Validate(input);
            if (errors.Count > 0)
                return ServiceResult<OutreachProfileUpdateResult>.Fail(string.Join(" ", errors));

            var updated = ToEntity(businessId, input);
            updated.Id = id;
            if (!await _profileRepository.UpdateAsync(updated))
                return ServiceResult<OutreachProfileUpdateResult>.Fail("Profile not found.");

            var revoked = 0;
            if (IsContentChanged(current, updated))
                revoked = await _messageRepository.RevokeApprovalsForProfileAsync(businessId, id, "Outreach profile changed");

            if (IsOptOutChanged(current, updated))
            {
                foreach (var senderId in await _profileRepository.GetSenderAccountIdsUsingProfileAsync(businessId, id))
                    await _readinessRepository.ClearSenderItemAsync(businessId, senderId, ReadinessItemKey.OptOutTested, null, "settings changed");
            }

            await AuditAsync(businessId, id, "Updated", actorUserId, $"Profile updated; {revoked} approval(s) invalidated.");
            return ServiceResult<OutreachProfileUpdateResult>.Ok(new OutreachProfileUpdateResult(revoked));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Fields that must be present before the profile can be used by a campaign being activated
    /// (R4.8). The product URL is included because every message carries the product link line
    /// (R18.4) and the composer refuses to build a message without it.
    /// </summary>
    public static IReadOnlyList<string> FindMissingForActivation(OutreachProfile profile)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(profile.LegalEntityName))
            missing.Add("legal entity name");
        if (string.IsNullOrWhiteSpace(profile.RegistrationJurisdiction))
            missing.Add("registration jurisdiction");
        if (string.IsNullOrWhiteSpace(profile.RegisteredOfficeAddress))
            missing.Add("registered office address");
        if (!IsAbsoluteHttpsUrl(profile.PrivacyNoticeUrl))
            missing.Add("privacy notice URL");
        if (!EmailAddressHelper.IsValidFormat(profile.ContactEmail))
            missing.Add("contact email");
        if (!IsAbsoluteHttpsUrl(profile.ProductUrl))
            missing.Add("product URL");
        return missing;
    }

    /// <summary>Validation of a save (R4.1, R4.4). Optional fields are validated only when present.</summary>
    public static List<string> Validate(OutreachProfileInput input)
    {
        var errors = new List<string>();

        RequireLength(input.ProfileName, "Profile name", 100, errors);
        RequireLength(input.PlatformName, "Platform name", 100, errors);
        RequireLength(input.LegalEntityName, "Legal entity name", 200, errors);
        RequireLength(input.OptOutWording, "Opt-out page wording", 2000, errors);
        OptionalLength(input.RegistrationJurisdiction, "Registration jurisdiction", 100, errors);
        OptionalLength(input.RegisteredOfficeAddress, "Registered office address", 500, errors);

        OptionalHttpsUrl(input.PrivacyNoticeUrl, "Privacy notice URL", errors);
        OptionalHttpsUrl(input.ProductUrl, "Product and trial URL", errors);
        OptionalHttpsUrl(input.OptOutBaseUrl, "Opt-out base URL", errors);

        if (!string.IsNullOrWhiteSpace(input.ContactEmail) && !EmailAddressHelper.IsValidFormat(input.ContactEmail))
            errors.Add("Contact email must be a valid email address of at most 254 characters.");

        return errors;
    }

    private static void RequireLength(string? value, string name, int max, List<string> errors)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > max)
            errors.Add($"{name} must be 1 to {max} characters.");
    }

    private static void OptionalLength(string? value, string name, int max, List<string> errors)
    {
        if (value != null && value.Trim().Length > max)
            errors.Add($"{name} must be at most {max} characters.");
    }

    private static void OptionalHttpsUrl(string? value, string name, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        if (value.Trim().Length > 2048 || !IsAbsoluteHttpsUrl(value))
            errors.Add($"{name} must be an absolute https URL of at most 2048 characters.");
    }

    private static bool IsAbsoluteHttpsUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static OutreachProfile ToEntity(int businessId, OutreachProfileInput input) => new()
    {
        BusinessId = businessId,
        ProfileName = input.ProfileName!.Trim(),
        PlatformName = input.PlatformName!.Trim(),
        LegalEntityName = input.LegalEntityName!.Trim(),
        RegistrationJurisdiction = Clean(input.RegistrationJurisdiction),
        RegisteredOfficeAddress = Clean(input.RegisteredOfficeAddress),
        PrivacyNoticeUrl = Clean(input.PrivacyNoticeUrl),
        ContactEmail = EmailAddressHelper.Normalize(input.ContactEmail),
        ProductUrl = Clean(input.ProductUrl),
        OptOutWording = input.OptOutWording!.Trim(),
        OptOutBaseUrl = Clean(input.OptOutBaseUrl)
    };

    /// <summary>Any field that appears in the message (footer, product line, opt-out link).</summary>
    private static bool IsContentChanged(OutreachProfile a, OutreachProfile b) =>
        a.PlatformName != b.PlatformName || a.LegalEntityName != b.LegalEntityName
        || a.RegistrationJurisdiction != b.RegistrationJurisdiction || a.RegisteredOfficeAddress != b.RegisteredOfficeAddress
        || a.PrivacyNoticeUrl != b.PrivacyNoticeUrl || a.ContactEmail != b.ContactEmail || a.ProductUrl != b.ProductUrl
        || a.OptOutBaseUrl != b.OptOutBaseUrl || a.OptOutWording != b.OptOutWording;

    private static bool IsOptOutChanged(OutreachProfile a, OutreachProfile b) =>
        a.OptOutBaseUrl != b.OptOutBaseUrl || a.PrivacyNoticeUrl != b.PrivacyNoticeUrl || a.OptOutWording != b.OptOutWording;

    private Task<int> AuditAsync(int businessId, int profileId, string action, string actorUserId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            EntityId = profileId,
            ActionType = action,
            ActedByUserId = actorUserId,
            Detail = detail
        });
}
