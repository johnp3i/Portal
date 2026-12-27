using System.Text.Json;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>One line of a person's history on the Data requests page.</summary>
public record SubjectTimelineItem(DateTime AtUtc, string Kind, string Text, string Status);

/// <summary>A prospect found for an email address, with what is held about it (R26.5).</summary>
public record SubjectMatch(Prospect Prospect, string CampaignName, bool IsConverted, int MessageCount, int UnsentCount, int ActivityCount,
    int OutcomeCount, ProspectAttribution? Attribution, List<Suppression> Suppressions, List<SubjectTimelineItem> Timeline, bool HasReply);

/// <summary>The result of a search: the matches, or the reason there are none.</summary>
public record SubjectSearchResult(string SearchedAddress, bool IsAddressValid, List<SubjectMatch> Matches);

/// <summary>A downloadable export (R26.7).</summary>
public record SubjectExport(string FileName, string Json, string Reference);

/// <summary>
/// The Subject access tool (R26.5 to R26.10): find a person by email address within the business, export
/// their data, record an objection, or erase them. Search and export are open to any operator; an
/// objection and an erasure need a business owner or a Super Admin, checked here as well as on the page.
/// A search never says whether an address exists in another business. Every action is audited with the
/// user and a request reference (the audit entry number, for example DR-2026-0123), and no audit entry,
/// export or message holds a password, ciphertext or token (R26.13).
/// </summary>
public class SubjectAccessService
{
    public const string AuditEntity = "SubjectAccess";
    public const string AuditExported = "SubjectAccessExported";
    public const string AuditObjection = "SubjectAccessObjection";
    public const string AuditErased = "SubjectAccessErased";
    public const int MaxMatches = 10;

    private const string NotAllowed = "Only a business owner or a Super Admin can do this.";

    private readonly ProspectRepository _prospectRepository;
    private readonly ProspectCampaignRepository _campaignRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly OutcomeRepository _outcomeRepository;
    private readonly ProspectActivityRepository _activityRepository;
    private readonly ProspectAttributionRepository _attributionRepository;
    private readonly SuppressionService _suppressionService;
    private readonly OutreachAnonymiser _anonymiser;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;
    private readonly InboundMessageRepository? _inboundRepository;

    public SubjectAccessService(ProspectRepository prospectRepository, ProspectCampaignRepository campaignRepository,
        OutreachMessageRepository messageRepository, OutcomeRepository outcomeRepository, ProspectActivityRepository activityRepository,
        ProspectAttributionRepository attributionRepository, SuppressionService suppressionService, OutreachAnonymiser anonymiser,
        AuditEntryRepository auditRepository, OutreachTransaction transaction, InboundMessageRepository? inboundRepository = null)
    {
        _inboundRepository = inboundRepository;
        _prospectRepository = prospectRepository;
        _campaignRepository = campaignRepository;
        _messageRepository = messageRepository;
        _outcomeRepository = outcomeRepository;
        _activityRepository = activityRepository;
        _attributionRepository = attributionRepository;
        _suppressionService = suppressionService;
        _anonymiser = anonymiser;
        _auditRepository = auditRepository;
        _transaction = transaction;
    }

    // ================================================================== search

    /// <summary>Prospects of this business with this address, case-insensitively. Anonymised prospects have no address and never match.</summary>
    public async Task<SubjectSearchResult> SearchAsync(int businessId, string? address)
    {
        try
        {
            var normalized = EmailAddressHelper.Normalize(address);
            if (normalized == null || !normalized.Contains('@'))
                return new SubjectSearchResult(address?.Trim() ?? string.Empty, false, new List<SubjectMatch>());

            var ids = (await _prospectRepository.FindByNormalizedEmailAsync(businessId, normalized)).Select(pair => pair.ProspectId).Distinct().Take(MaxMatches).ToList();
            var campaigns = (await _campaignRepository.GetAllByBusinessUnfilteredAsync(businessId)).ToDictionary(campaign => campaign.Id);
            var suppressions = await _suppressionService.FindMatchesAsync(businessId, normalized);

            var matches = new List<SubjectMatch>();
            foreach (var id in ids)
            {
                var prospect = await _prospectRepository.GetByIdUnfilteredAsync(id, businessId);
                if (prospect == null)
                    continue;

                var messages = await _messageRepository.GetForProspectAsync(businessId, id);
                var outcomes = await _outcomeRepository.GetForProspectAsync(businessId, id);
                var activities = await _activityRepository.GetByProspectUnfilteredAsync(id, businessId);

                var timeline = messages
                    .Select(message => new SubjectTimelineItem(message.AcceptedAtUtc ?? message.CreatedAtUtc,
                        message.MessageSequence == 1 ? "First email" : "Follow-up", message.Subject, message.Status.ToString()))
                    .Concat(outcomes.Select(outcome => new SubjectTimelineItem(outcome.RecordedAtUtc, "Outcome", OutcomeService.Label(outcome.OutcomeType), "Outcome")))
                    .OrderBy(item => item.AtUtc)
                    .ToList();

                matches.Add(new SubjectMatch(prospect,
                    campaigns.TryGetValue(prospect.ProspectCampaignId, out var campaign) ? campaign.Name : "Campaign " + prospect.ProspectCampaignId,
                    prospect.ConvertedLeadRequestId.HasValue,
                    messages.Count,
                    messages.Count(message => message.Status is OutreachMessageStatus.Draft or OutreachMessageStatus.Approved or OutreachMessageStatus.Queued),
                    activities.Count,
                    outcomes.Count,
                    await _attributionRepository.GetAsync(businessId, id),
                    suppressions,
                    timeline,
                    outcomes.Any(outcome => outcome.OutcomeType is OutcomeType.PositiveReply or OutcomeType.Question or OutcomeType.NeutralReply or OutcomeType.NegativeReply)
                        || messages.Any(message => message.IsReplyReceived && !message.IsDryRun)));
            }

            return new SubjectSearchResult(normalized, true, matches);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ================================================================== export

    /// <summary>The prospect's data, messages and activity as a JSON file (R26.7); never a password, ciphertext or token.</summary>
    public async Task<ServiceResult<SubjectExport>> ExportAsync(int businessId, int prospectId, string userId, DateTime nowUtc)
    {
        try
        {
            var prospect = await _prospectRepository.GetByIdUnfilteredAsync(prospectId, businessId);
            if (prospect == null)
                return ServiceResult<SubjectExport>.Fail("Prospect not found.");

            var messages = await _messageRepository.GetForProspectAsync(businessId, prospectId);
            var outcomes = await _outcomeRepository.GetForProspectAsync(businessId, prospectId);
            var activities = await _activityRepository.GetByProspectUnfilteredAsync(prospectId, businessId);
            var attribution = await _attributionRepository.GetAsync(businessId, prospectId);
            var suppressions = await _suppressionService.FindMatchesAsync(businessId, prospect.NormalizedEmail);
            var inbound = _inboundRepository == null
                ? new List<InboundMessage>()
                : await _inboundRepository.GetForProspectAsync(businessId, prospectId);

            var document = new
            {
                exportedAtUtc = nowUtc,
                prospect = new
                {
                    prospect.Id, prospect.Name, prospect.Segment, prospect.Location, prospect.BusinessType, prospect.PublicContactRole,
                    prospect.Phone, prospect.Email, prospect.Website, prospect.PublicEvidence, prospect.WhyFit, prospect.ResearchSourceUrl,
                    prospect.RecommendedFirstContact, prospect.Status, prospect.NextAction, prospect.NextActionDate,
                    prospect.NextActionContactName, prospect.NextActionPhone, prospect.NextActionEmail, prospect.CreatedAtUtc
                },
                emails = messages.Select(message => new
                {
                    message.MessageSequence, message.RecipientAddress, message.Subject, message.Body, status = message.Status.ToString(),
                    message.IsDryRun, message.AcceptedAtUtc, message.IsReplyReceived, message.ReplyReceivedAtUtc, message.CreatedAtUtc
                }),
                // Phase D: what the reply mailbox reader recorded; never a message body.
                inboundMessages = inbound.Select(item => new
                {
                    item.ReceivedAtUtc, item.FromAddress, classification = item.Classification.ToString(),
                    matchKind = item.MatchKind.ToString(), item.Evidence
                }),
                outcomes = outcomes.Select(outcome => new { type = OutcomeService.Label(outcome.OutcomeType), outcome.Note, outcome.RecordedAtUtc }),
                activities = activities.Select(activity => new
                {
                    activity.ActivityType, activity.OccurredAtUtc, activity.Outcome, activity.Notes, activity.NextAction,
                    activity.NextActionContactName, activity.NextActionPhone, activity.NextActionEmail
                }),
                results = attribution == null ? null : new
                {
                    attribution.TrialRegistrations, attribution.ActivatedTrials, attribution.PaidSubscriptions, attribution.Note, attribution.RecordedAtUtc
                },
                suppression = suppressions.Select(entry => new
                {
                    keyType = entry.KeyType.ToString(), entry.KeyValue, source = entry.Source.ToString(), entry.Reason, entry.CreatedAtUtc
                })
            };

            var json = JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true });
            var auditId = await AuditAsync(businessId, AuditExported, prospectId, userId, "Data exported.");
            var reference = Reference(nowUtc, auditId);
            return ServiceResult<SubjectExport>.Ok(new SubjectExport($"data-request-{reference}.json", json, reference));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ================================================================== objection

    /// <summary>
    /// Records an objection (R26.10): the address goes on the suppression list and every unsent email
    /// (Draft, Approved or Queued) is cancelled, in one transaction. Returns the request reference.
    /// </summary>
    public async Task<ServiceResult<SubjectActionResult>> RecordObjectionAsync(int businessId, int prospectId, string userId, bool isPrivileged, DateTime nowUtc)
    {
        try
        {
            if (!isPrivileged)
                return ServiceResult<SubjectActionResult>.Fail(NotAllowed);

            var prospect = await _prospectRepository.GetByIdUnfilteredAsync(prospectId, businessId);
            if (prospect == null)
                return ServiceResult<SubjectActionResult>.Fail("Prospect not found.");
            var address = EmailAddressHelper.Normalize(prospect.Email);
            if (address == null)
                return ServiceResult<SubjectActionResult>.Fail("This prospect has no email address to suppress.");

            return await _transaction.RunAsync(async () =>
            {
                var added = await _suppressionService.SuppressAddressAsync(businessId, address, SuppressionSource.Objection,
                    "Objection recorded in the subject access tool", userId);
                var auditId = await AuditAsync(businessId, AuditObjection, prospectId, userId,
                    $"Objection recorded. {(added.IsCreated ? "Address suppressed" : "Address was already suppressed")}; {added.CancelledMessages} unsent email(s) cancelled.");
                return ServiceResult<SubjectActionResult>.Ok(new SubjectActionResult(Reference(nowUtc, auditId), added.CancelledMessages));
            });
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ================================================================== erasure

    /// <summary>
    /// Erases a prospect (R26.8, R26.9): the address is kept on the suppression list (added when it was not
    /// there), unsent emails are cancelled, and everything that identifies the person and the email content is
    /// wiped, in one transaction that rolls back entirely on any failure. The typed address must match.
    /// </summary>
    public async Task<ServiceResult<SubjectActionResult>> EraseAsync(int businessId, int prospectId, string? typedAddress, string userId,
        bool isPrivileged, DateTime nowUtc)
    {
        try
        {
            if (!isPrivileged)
                return ServiceResult<SubjectActionResult>.Fail(NotAllowed);

            var prospect = await _prospectRepository.GetByIdUnfilteredAsync(prospectId, businessId);
            if (prospect == null)
                return ServiceResult<SubjectActionResult>.Fail("Prospect not found.");

            var address = EmailAddressHelper.Normalize(prospect.Email);
            if (address != null && EmailAddressHelper.Normalize(typedAddress) != address)
                return ServiceResult<SubjectActionResult>.Fail("The address you typed does not match. Nothing was erased.");

            var cancelled = 0;
            try
            {
                return await _transaction.RunAsync(async () =>
                {
                    if (address != null)
                    {
                        var added = await _suppressionService.SuppressAddressAsync(businessId, address, SuppressionSource.Objection,
                            "Erasure request", userId);
                        cancelled = added.CancelledMessages;
                    }

                    var outcome = await _anonymiser.AnonymiseAsync(businessId, prospectId, AnonymisationReason.ErasureRequest, userId);
                    if (outcome == AnonymisationOutcome.MessageInFlight)
                        throw new SubjectAccessBlockedException("An email to this person is being sent right now. Nothing was erased; try again in a minute.");
                    if (outcome != AnonymisationOutcome.Done)
                        throw new SubjectAccessBlockedException("This prospect is already erased or could not be found. Nothing was changed.");

                    var auditId = await AuditAsync(businessId, AuditErased, prospectId, userId, "Prospect erased on request; the suppression entry was kept.");
                    return ServiceResult<SubjectActionResult>.Ok(new SubjectActionResult(Reference(nowUtc, auditId), cancelled));
                });
            }
            catch (SubjectAccessBlockedException blocked)
            {
                // The transaction rolled back, including the suppression entry added above.
                return ServiceResult<SubjectActionResult>.Fail(blocked.Message);
            }
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ================================================================== helpers

    /// <summary>The request reference shown to the operator: the number of the audit entry, for example DR-2026-0123.</summary>
    public static string Reference(DateTime nowUtc, int auditEntryId) =>
        $"DR-{nowUtc.Year}-{auditEntryId.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)}";

    private Task<int> AuditAsync(int businessId, string action, int prospectId, string userId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            EntityId = prospectId,
            ActionType = action,
            ActedByUserId = userId,
            Detail = detail
        });

    private sealed class SubjectAccessBlockedException : Exception
    {
        public SubjectAccessBlockedException(string message) : base(message) { }
    }
}

/// <summary>The outcome of an objection or an erasure: the request reference and how many unsent emails were cancelled.</summary>
public record SubjectActionResult(string Reference, int CancelledMessages);
