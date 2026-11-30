using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Stable names of the eligibility conditions, shown as met or missing on the prospect page (R8.7).</summary>
public static class EligibilityConditions
{
    public const string BusinessEmail = "Public business email address";
    public const string EvidenceUrl = "Evidence or source URL";
    public const string Verified = "Address verified by an operator";
    public const string LegalStatus = "Eligible corporate legal status";
    public const string Approval = "Approved message";
    public const string NotSuppressed = "Not suppressed";
    public const string NotFreeWebmail = "Not a free webmail address";
    public const string NoStopPoint = "No negative stop point";
    public const string ProspectOpen = "Prospect not converted or disqualified";
}

public record EligibilityCondition(string Name, bool IsMet, string? Detail = null);

/// <summary>Everything the eligibility decision needs, loaded once (pure input).</summary>
public record EligibilityInput
{
    public string? Email { get; init; }
    public string? ResearchSourceUrl { get; init; }
    public byte ProspectStatus { get; init; }
    public ProspectEligibility? Eligibility { get; init; }
    public bool IsSuppressed { get; init; }
    public byte? LastActivitySentiment { get; init; }

    /// <summary>Condition (e): null when evaluating for approval, where it is the result itself (R8.11).</summary>
    public bool? HasValidApproval { get; init; }
}

public record EligibilityResult(IReadOnlyList<EligibilityCondition> Conditions, LocalPartKind LocalPartKind)
{
    public bool IsEligible => Conditions.All(c => c.IsMet);

    public IEnumerable<EligibilityCondition> Missing => Conditions.Where(c => !c.IsMet);
}

/// <summary>
/// The single source of truth for email eligibility (R8), used by the prospect page, approval and
/// the dispatcher. <see cref="Evaluate"/> is pure; the async methods load the inputs and handle
/// verification, which is cleared whenever the address, legal status or page URL changes (R8.6).
/// </summary>
public class EligibilityService
{
    public const byte ProspectStatusConverted = 5;
    public const byte ProspectStatusDisqualified = 6;
    public const byte SentimentNegative = 3;
    public const int MaxUrlLength = 2048;

    private readonly ProspectRepository _prospectRepository;
    private readonly ProspectEligibilityRepository _eligibilityRepository;
    private readonly SuppressionService _suppressionService;
    private readonly OutreachOptions _options;

    public EligibilityService(
        ProspectRepository prospectRepository,
        ProspectEligibilityRepository eligibilityRepository,
        SuppressionService suppressionService,
        OutreachOptions options)
    {
        _prospectRepository = prospectRepository;
        _eligibilityRepository = eligibilityRepository;
        _suppressionService = suppressionService;
        _options = options;
    }

    /// <summary>
    /// The conditions of R8.1 plus the blocks of R8.9 (free webmail), R21.14 (negative stop point)
    /// and R12.10 (converted or disqualified). Condition (e) is included only when
    /// <see cref="EligibilityInput.HasValidApproval"/> is set.
    /// </summary>
    public static EligibilityResult Evaluate(EligibilityInput input, OutreachOptions options)
    {
        var conditions = new List<EligibilityCondition>();
        var email = input.Email;
        var eligibility = input.Eligibility;

        var isValidEmail = EmailAddressHelper.IsValidFormat(email);
        conditions.Add(new EligibilityCondition(EligibilityConditions.BusinessEmail, isValidEmail,
            isValidEmail ? null : "Missing or not a valid address of at most 254 characters."));

        var hasEvidence = IsValidHttpUrl(eligibility?.EligibilityEvidenceUrl) || IsValidHttpUrl(input.ResearchSourceUrl);
        conditions.Add(new EligibilityCondition(EligibilityConditions.EvidenceUrl, hasEvidence,
            hasEvidence ? null : "Add the page where the address and company details were found."));

        var isVerified = eligibility is { IsEmailVerified: true };
        conditions.Add(new EligibilityCondition(EligibilityConditions.Verified, isVerified,
            isVerified ? null : "Check the address on the company's public page and mark it verified."));

        var legalStatus = eligibility?.CorporateLegalStatus?.Trim();
        var isEligibleStatus = !string.IsNullOrEmpty(legalStatus)
                               && options.GetEligibleLegalStatuses().Contains(legalStatus.ToLowerInvariant());
        conditions.Add(new EligibilityCondition(EligibilityConditions.LegalStatus, isEligibleStatus,
            isEligibleStatus ? null : $"\"{legalStatus ?? "empty"}\" is not on the eligible list ({string.Join(", ", options.GetEligibleLegalStatuses())})."));

        if (input.HasValidApproval.HasValue)
            conditions.Add(new EligibilityCondition(EligibilityConditions.Approval, input.HasValidApproval.Value,
                input.HasValidApproval.Value ? null : "The message has no approval for its current text."));

        conditions.Add(new EligibilityCondition(EligibilityConditions.NotSuppressed, !input.IsSuppressed,
            input.IsSuppressed ? "The address or its domain is on the suppression list." : null));

        var isFreeMail = isValidEmail && EmailAddressHelper.IsFreeMailDomain(email, options.GetFreeMailDomains().ToList());
        conditions.Add(new EligibilityCondition(EligibilityConditions.NotFreeWebmail, !isFreeMail,
            isFreeMail ? "Free webmail addresses cannot be verified as corporate subscribers." : null));

        var hasStopPoint = input.LastActivitySentiment == SentimentNegative;
        conditions.Add(new EligibilityCondition(EligibilityConditions.NoStopPoint, !hasStopPoint,
            hasStopPoint ? "The last contact was negative." : null));

        var isClosed = input.ProspectStatus is ProspectStatusConverted or ProspectStatusDisqualified;
        conditions.Add(new EligibilityCondition(EligibilityConditions.ProspectOpen, !isClosed,
            isClosed ? "Converted or disqualified prospects are not contacted." : null));

        var kind = EmailAddressHelper.ClassifyLocalPart(email, options.GetRoleBasedLocalParts().ToList());
        return new EligibilityResult(conditions, kind);
    }

    /// <summary>Loads the inputs and evaluates. Tenant-less; null when the prospect does not exist.</summary>
    public async Task<EligibilityResult?> EvaluateAsync(int businessId, int prospectId, bool? hasValidApproval = null)
    {
        try
        {
            var input = await LoadInputAsync(businessId, prospectId);
            return input == null ? null : Evaluate(input with { HasValidApproval = hasValidApproval }, _options);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<EligibilityInput?> LoadInputAsync(int businessId, int prospectId)
    {
        var prospect = await _prospectRepository.GetByIdUnfilteredAsync(prospectId, businessId);
        if (prospect == null)
            return null;

        return new EligibilityInput
        {
            Email = prospect.Email,
            ResearchSourceUrl = prospect.ResearchSourceUrl,
            ProspectStatus = prospect.Status,
            Eligibility = await _eligibilityRepository.GetByProspectAsync(businessId, prospectId),
            IsSuppressed = await _suppressionService.IsSuppressedAsync(businessId, prospect.Email),
            LastActivitySentiment = await _eligibilityRepository.GetLastActivitySentimentAsync(businessId, prospectId)
        };
    }

    /// <summary>
    /// Records that an Operator verified the address on a public page (R8.4, R8.5). The page URL must
    /// be an absolute http or https URL of at most 2,048 characters.
    /// </summary>
    public async Task<ServiceResult> VerifyAsync(int businessId, int prospectId, string? pageUrl, string userId)
    {
        try
        {
            if (!IsValidHttpUrl(pageUrl))
                return ServiceResult.Fail("Enter the page URL where the address was verified (an absolute http or https URL of at most 2,048 characters).");

            var prospect = await _prospectRepository.GetByIdUnfilteredAsync(prospectId, businessId);
            if (prospect == null)
                return ServiceResult.Fail("Prospect not found.");
            if (!EmailAddressHelper.IsValidFormat(prospect.Email))
                return ServiceResult.Fail("The prospect has no valid email address to verify.");

            // Make sure a row exists, keeping any imported legal status and evidence.
            var eligibility = await _eligibilityRepository.GetByProspectAsync(businessId, prospectId);
            if (eligibility == null)
                await _eligibilityRepository.UpsertImportFieldsAsync(businessId, prospectId, null, null);

            await _eligibilityRepository.SetVerifiedAsync(businessId, prospectId, userId, pageUrl!.Trim());
            return ServiceResult.Ok(prospectId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Saves the legal status and evidence URL; a changed legal status clears verification (R8.6).
    /// </summary>
    public async Task<ServiceResult> SaveEligibilityFieldsAsync(int businessId, int prospectId, string? corporateLegalStatus, string? evidenceUrl)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(evidenceUrl) && !IsValidHttpUrl(evidenceUrl))
                return ServiceResult.Fail("The evidence URL must be an absolute http or https URL of at most 2,048 characters.");
            if (corporateLegalStatus is { Length: > 100 })
                return ServiceResult.Fail("The corporate legal status must be at most 100 characters.");

            var current = await _eligibilityRepository.GetByProspectAsync(businessId, prospectId);
            var newStatus = string.IsNullOrWhiteSpace(corporateLegalStatus) ? null : corporateLegalStatus.Trim();
            var newEvidence = string.IsNullOrWhiteSpace(evidenceUrl) ? null : evidenceUrl.Trim();

            await _eligibilityRepository.UpsertImportFieldsAsync(businessId, prospectId, newStatus, newEvidence);

            if (current != null && !string.Equals(current.CorporateLegalStatus, newStatus, StringComparison.OrdinalIgnoreCase))
                await _eligibilityRepository.ClearVerificationAsync(businessId, prospectId);

            return ServiceResult.Ok(prospectId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Clears verification after the address changed (R8.6, R33.15).</summary>
    public Task ClearVerificationAsync(int businessId, int prospectId) =>
        _eligibilityRepository.ClearVerificationAsync(businessId, prospectId);

    public static bool IsValidHttpUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Trim().Length <= MaxUrlLength
        && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
}
