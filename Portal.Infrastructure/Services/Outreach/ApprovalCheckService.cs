using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Everything an approval decision needs, loaded once (pure input).</summary>
public record ApprovalCheckInput
{
    public required OutreachMessage Message { get; init; }
    public Prospect? Prospect { get; init; }
    public required EligibilityInput Eligibility { get; init; }
    public SenderAccount? Sender { get; init; }
    public OutreachProfile? Profile { get; init; }
    public string? CompanyRegistrationNumber { get; init; }
    public required string OptOutBaseUrl { get; init; }

    /// <summary>True for Review_Queue and manual approval, which cover initial messages only (R10.15).</summary>
    public bool IsManualApproval { get; init; } = true;
}

public record ApprovalCheckResult(IReadOnlyList<string> Problems, IReadOnlyList<ForbiddenTextMatch> ForbiddenText, string ContentHash)
{
    public bool CanApprove => Problems.Count == 0;
}

/// <summary>
/// The shared approval checks (R10, R11, R18.7 to R18.9) used by manual approval, the Review_Queue
/// and, later, auto-approval. <see cref="Check"/> is pure. Approval does not need an Approved
/// Compliance_Policy; sending does (R32.6).
/// </summary>
public class ApprovalCheckService
{
    private readonly ProspectRepository _prospectRepository;
    private readonly SenderAccountRepository _senderRepository;
    private readonly OutreachProfileRepository _profileRepository;
    private readonly EligibilityService _eligibilityService;
    private readonly OutreachOptions _options;

    public ApprovalCheckService(
        ProspectRepository prospectRepository,
        SenderAccountRepository senderRepository,
        OutreachProfileRepository profileRepository,
        EligibilityService eligibilityService,
        OutreachOptions options)
    {
        _prospectRepository = prospectRepository;
        _senderRepository = senderRepository;
        _profileRepository = profileRepository;
        _eligibilityService = eligibilityService;
        _options = options;
    }

    /// <summary>
    /// Every reason the message cannot be approved now, each as a short Operator-facing sentence.
    /// Eligibility conditions (a) to (d) and (f) apply, not (e), which is the approval itself (R8.11).
    /// </summary>
    public static ApprovalCheckResult Check(ApprovalCheckInput input, OutreachOptions options)
    {
        var problems = new List<string>();
        var message = input.Message;

        if (input.IsManualApproval && message.MessageSequence != 1)
            problems.Add("A follow-up is approved only in the follow-up review.");

        if (message.Status != OutreachMessageStatus.Draft)
            problems.Add("Only a Draft message can be approved.");

        if (input.Prospect == null)
            problems.Add("The prospect no longer exists.");
        else
        {
            var currentRecipient = EmailAddressHelper.Normalize(input.Prospect.Email);
            if (!message.IsDryRun && currentRecipient != message.RecipientAddress)
                problems.Add("The prospect's email address changed after the draft was created.");
        }

        var eligibility = EligibilityService.Evaluate(input.Eligibility with { HasValidApproval = null }, options);
        problems.AddRange(eligibility.Missing.Select(condition =>
            condition.Name == EligibilityConditions.NotSuppressed
                ? "The recipient is suppressed."
                : $"{condition.Name}: {condition.Detail}"));

        problems.AddRange(OutreachTextRules.ValidateLengths(message.Subject, message.Body));

        var forbidden = OutreachTextRules.FindForbiddenText(message.Subject, message.Body);
        foreach (var match in forbidden)
            problems.Add($"The {match.Field.ToLowerInvariant()} contains a {match.Kind}: {match.Text}");

        if (input.Sender == null)
            problems.Add("The campaign has no sender account.");
        if (input.Profile == null)
            problems.Add("The campaign has no outreach profile.");

        if (input.Sender != null && input.Profile != null)
        {
            var composeInput = OutreachComposeInputFactory.Build(message, input.Sender, input.Profile, input.Prospect,
                input.CompanyRegistrationNumber, input.OptOutBaseUrl);
            var missing = OutreachMessageComposer.FindMissingElements(composeInput);
            if (missing.Count > 0)
                problems.Add("Missing for the email: " + string.Join(", ", missing) + ".");
        }

        if (!OptOutTokenGenerator.IsWellFormed(message.OptOutToken))
            problems.Add("The opt-out link is missing or invalid.");

        return new ApprovalCheckResult(problems, forbidden, OutreachTextRules.ComputeContentHash(message.Subject, message.Body));
    }

    /// <summary>Loads the current data for a message and runs <see cref="Check"/>.</summary>
    public async Task<ApprovalCheckResult> CheckAsync(int businessId, OutreachMessage message, bool isManualApproval = true)
    {
        try
        {
            var input = await LoadInputAsync(businessId, message, isManualApproval);
            return Check(input, _options);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ApprovalCheckInput> LoadInputAsync(int businessId, OutreachMessage message, bool isManualApproval = true)
    {
        var prospect = await _prospectRepository.GetByIdUnfilteredAsync(message.ProspectId, businessId);
        var eligibility = await _eligibilityService.LoadInputAsync(businessId, message.ProspectId) ?? new EligibilityInput();
        var sender = message.SenderAccountId.HasValue ? await _senderRepository.GetByIdAsync(message.SenderAccountId.Value, businessId) : null;
        var profile = message.OutreachProfileId.HasValue ? await _profileRepository.GetByIdAsync(message.OutreachProfileId.Value, businessId) : null;
        var registrationNumber = await _profileRepository.GetCompanyRegistrationNumberAsync(businessId);

        return new ApprovalCheckInput
        {
            Message = message,
            Prospect = prospect,
            Eligibility = eligibility,
            Sender = sender,
            Profile = profile,
            CompanyRegistrationNumber = string.IsNullOrWhiteSpace(registrationNumber) ? null : registrationNumber.Trim(),
            OptOutBaseUrl = profile?.OptOutBaseUrl ?? _options.OptOutBaseUrl,
            IsManualApproval = isManualApproval
        };
    }
}

/// <summary>Builds the composer input from stored data, for the preview, approval checks and the sender.</summary>
public static class OutreachComposeInputFactory
{
    public static string BuildOptOutUrl(string optOutBaseUrl, string optOutToken) =>
        optOutBaseUrl.TrimEnd('/') + "/o/" + optOutToken;

    public static OutreachComposeInput Build(OutreachMessage message, SenderAccount sender, OutreachProfile profile,
        Prospect? prospect, string? companyRegistrationNumber, string optOutBaseUrl) => new()
    {
        Subject = message.Subject,
        Body = message.Body,
        PlatformName = profile.PlatformName,
        ProductUrl = profile.ProductUrl,
        Signature = sender.Signature,
        LegalEntityName = profile.LegalEntityName,
        RegistrationJurisdiction = profile.RegistrationJurisdiction,
        RegisteredOfficeAddress = profile.RegisteredOfficeAddress,
        CompanyRegistrationNumber = companyRegistrationNumber,
        ResearchSourceUrl = prospect?.ResearchSourceUrl,
        PrivacyNoticeUrl = profile.PrivacyNoticeUrl,
        ContactEmail = profile.ContactEmail,
        OptOutUrl = OptOutTokenGenerator.IsWellFormed(message.OptOutToken)
            ? BuildOptOutUrl(profile.OptOutBaseUrl ?? optOutBaseUrl, message.OptOutToken)
            : null
    };
}
