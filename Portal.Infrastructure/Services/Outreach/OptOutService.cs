using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>What the public opt-out page shows for a token (R20.3, R20.11).</summary>
public record OptOutPageInfo
{
    /// <summary>False for every malformed, unknown or unusable token: the page is then neutral and identical.</summary>
    public bool IsValid { get; init; }

    /// <summary>A dry-run token (R23.8): the page and confirmation are normal, nothing is recorded.</summary>
    public bool IsDryRun { get; init; }

    public string? PlatformName { get; init; }
    public string? LegalEntityName { get; init; }
    public string? RegistrationJurisdiction { get; init; }
    public string? RegisteredOfficeAddress { get; init; }
    public string? PrivacyNoticeUrl { get; init; }
    public string? ContactEmail { get; init; }

    public static OptOutPageInfo Invalid { get; } = new() { IsValid = false };
}

public enum OptOutConfirmOutcome
{
    /// <summary>Malformed or unknown token: neutral page, nothing recorded.</summary>
    Invalid,
    /// <summary>Recorded now, or already recorded earlier (a repeated POST shows the same result).</summary>
    Confirmed
}

/// <summary>Result of a confirmation. The counts are for logs and tests only, never shown to the recipient.</summary>
public record OptOutConfirmResult(OptOutConfirmOutcome Outcome, bool IsAddressCreated, bool IsDomainCreated, int CancelledMessages, int NotedProspects)
{
    public static OptOutConfirmResult InvalidToken { get; } = new(OptOutConfirmOutcome.Invalid, false, false, 0, 0);
}

/// <summary>
/// The public opt-out (R20, R23.8). The token is the only key: the business is read from the message.
/// Opening the page records nothing (link scanners); only a confirmation does, in one transaction:
/// the address suppression, the optional domain suppression, the cancellation of every unsent message
/// they block (inside <see cref="SuppressionService"/>) and one Note on each affected prospect's
/// timeline. A repeated confirmation creates nothing new and returns the same result. A dry-run token
/// writes nothing. A failure rolls everything back and the exception reaches the controller, which
/// shows the error page instead of the confirmation (R20.12).
/// </summary>
public class OptOutService
{
    public const byte ActivityTypeNote = 6;
    public const byte SentimentNegative = 3;
    public const int MaxReasonLength = SuppressionService.MaxReasonLength;

    private readonly OutreachMessageRepository _messageRepository;
    private readonly OutreachProfileRepository _profileRepository;
    private readonly ProspectActivityRepository _activityRepository;
    private readonly SuppressionService _suppressionService;
    private readonly OutreachTransaction _transaction;
    private readonly OutreachOptions _options;

    public OptOutService(
        OutreachMessageRepository messageRepository,
        OutreachProfileRepository profileRepository,
        ProspectActivityRepository activityRepository,
        SuppressionService suppressionService,
        OutreachTransaction transaction,
        OutreachOptions options)
    {
        _messageRepository = messageRepository;
        _profileRepository = profileRepository;
        _activityRepository = activityRepository;
        _suppressionService = suppressionService;
        _transaction = transaction;
        _options = options;
    }

    /// <summary>The page for a GET. Reads only; never records anything (R20.3).</summary>
    public async Task<OptOutPageInfo> GetPageAsync(string? token)
    {
        try
        {
            var message = await FindAsync(token);
            if (message == null)
                return OptOutPageInfo.Invalid;

            var profile = message.OutreachProfileId.HasValue
                ? await _profileRepository.GetByIdAsync(message.OutreachProfileId.Value, message.BusinessId)
                : null;

            return new OptOutPageInfo
            {
                IsValid = true,
                IsDryRun = message.IsDryRun,
                PlatformName = profile?.PlatformName,
                LegalEntityName = profile?.LegalEntityName,
                RegistrationJurisdiction = profile?.RegistrationJurisdiction,
                RegisteredOfficeAddress = profile?.RegisteredOfficeAddress,
                PrivacyNoticeUrl = IsHttpUrl(profile?.PrivacyNoticeUrl) ? profile!.PrivacyNoticeUrl : null,
                ContactEmail = EmailAddressHelper.IsValidFormat(profile?.ContactEmail) ? profile!.ContactEmail!.Trim() : null
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Records the opt-out for a POST (R20.4 to R20.10). <paramref name="includeDomain"/> adds the
    /// domain entry (R20.7), except for a free webmail domain, which would block unrelated people.
    /// </summary>
    public async Task<OptOutConfirmResult> ConfirmAsync(string? token, bool includeDomain, string? reason, DateTime nowUtc)
    {
        try
        {
            var message = await FindAsync(token);
            if (message == null)
                return OptOutConfirmResult.InvalidToken;

            // R23.8: a dry-run token shows the normal confirmation and writes nothing.
            if (message.IsDryRun)
                return new OptOutConfirmResult(OptOutConfirmOutcome.Confirmed, false, false, 0, 0);

            var businessId = message.BusinessId;
            var address = EmailAddressHelper.Normalize(message.RecipientAddress);
            if (address == null)
                return OptOutConfirmResult.InvalidToken;

            var domain = includeDomain ? DomainOf(address) : null;
            if (domain != null && _options.GetFreeMailDomains().Contains(domain))
                domain = null;

            var trimmedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            if (trimmedReason is { Length: > MaxReasonLength })
                trimmedReason = trimmedReason[..MaxReasonLength];

            return await _transaction.RunAsync(async () =>
            {
                // Read before the suppression cancels them, so every affected prospect gets its note.
                var affected = await _messageRepository.GetProspectIdsWithUnsentAsync(businessId, address, domain);

                var addressResult = await _suppressionService.SuppressAddressAsync(businessId, address,
                    SuppressionSource.OptOutPage, trimmedReason, createdByUserId: null);
                var domainResult = domain == null
                    ? null
                    : await _suppressionService.SuppressDomainAsync(businessId, domain,
                        SuppressionSource.OptOutPage, trimmedReason, createdByUserId: null);

                var isDomainCreated = domainResult?.IsCreated == true;
                var cancelled = addressResult.CancelledMessages + (domainResult?.CancelledMessages ?? 0);
                if (!addressResult.IsCreated && !isDomainCreated)
                    return new OptOutConfirmResult(OptOutConfirmOutcome.Confirmed, false, false, 0, 0);

                // The prospect of this message always gets the note, even with nothing left to cancel.
                var prospects = affected.Append(message.ProspectId).Distinct().ToList();
                var note = Note(address, isDomainCreated ? domain : null, trimmedReason);
                foreach (var prospectId in prospects)
                {
                    await _activityRepository.InsertAsync(new ProspectActivity
                    {
                        BusinessId = businessId,
                        ProspectId = prospectId,
                        ActivityType = ActivityTypeNote,
                        OccurredAtUtc = nowUtc,
                        PerformedByUserId = null,
                        // A negative signal marks the prospect as a stop point on the working list.
                        Sentiment = SentimentNegative,
                        IsFollowUp = false,
                        Outcome = note.Outcome,
                        Notes = note.Notes
                    });
                }

                return new OptOutConfirmResult(OptOutConfirmOutcome.Confirmed, addressResult.IsCreated, isDomainCreated, cancelled, prospects.Count);
            });
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The message for a token, or null for anything malformed or unknown (one shape check, then one lookup).</summary>
    private async Task<OutreachMessage?> FindAsync(string? token)
    {
        if (!OptOutTokenGenerator.IsWellFormed(token))
            return null;
        return await _messageRepository.GetByOptOutTokenAsync(token!);
    }

    private static string? DomainOf(string normalizedAddress)
    {
        var at = normalizedAddress.LastIndexOf('@');
        return at > 0 && at < normalizedAddress.Length - 1 ? normalizedAddress[(at + 1)..] : null;
    }

    private static bool IsHttpUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>The timeline entry: no message body, only what was suppressed and the recipient's reason.</summary>
    private static (string Outcome, string? Notes) Note(string address, string? domain, string? reason)
    {
        var outcome = domain == null
            ? "Opted out on the opt-out page: never contact this address again"
            : "Opted out on the opt-out page: never contact anyone at this company again";
        var notes = domain == null
            ? $"Suppressed address {address}."
            : $"Suppressed address {address} and domain {domain}.";
        if (reason != null)
            notes += " Reason given: " + reason;
        return (outcome.Length > 200 ? outcome[..200] : outcome, notes);
    }
}
