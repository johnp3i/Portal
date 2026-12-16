using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Models.Sales;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Sales;

/// <summary>
/// Business logic for prospects. Handles CRUD, scoring (computed Total/Priority), status,
/// the activity timeline, and Convert-to-Lead (which reuses the existing Contact + Lead
/// services rather than duplicating their logic).
/// </summary>
public class ProspectService : IProspectService
{
    private readonly ProspectRepository _prospectRepository;
    private readonly ProspectCampaignRepository _campaignRepository;
    private readonly ProspectActivityRepository _activityRepository;
    private readonly IContactService _contactService;
    private readonly ILeadRequestService _leadRequestService;
    private readonly IActivityTypeLookupService _activityTypeLookup;
    private readonly ICurrentTenantService _tenantService;
    private readonly Portal.Infrastructure.Repositories.Outreach.OutreachMessageRepository _outreachMessageRepository;

    // Cold Call lead source — already seeded, reused for all prospect conversions.
    private const int ColdCallLeadSourceTypeId = 4;

    // Prospect status: 1 Research, 2 Ready, 3 Contacting, 4 Engaged, 5 Converted, 6 Disqualified.
    private static readonly Dictionary<byte, string> StatusNames = new()
    {
        [1] = "Research",
        [2] = "Ready",
        [3] = "Contacting",
        [4] = "Engaged",
        [5] = "Converted",
        [6] = "Disqualified"
    };

    private const byte StatusConverted = 5;
    private const byte StatusDisqualified = 6;

    public ProspectService(
        ProspectRepository prospectRepository,
        ProspectCampaignRepository campaignRepository,
        ProspectActivityRepository activityRepository,
        IContactService contactService,
        ILeadRequestService leadRequestService,
        IActivityTypeLookupService activityTypeLookup,
        ICurrentTenantService tenantService,
        Portal.Infrastructure.Repositories.Outreach.OutreachMessageRepository outreachMessageRepository)
    {
        _outreachMessageRepository = outreachMessageRepository;
        _prospectRepository = prospectRepository;
        _campaignRepository = campaignRepository;
        _activityRepository = activityRepository;
        _contactService = contactService;
        _leadRequestService = leadRequestService;
        _activityTypeLookup = activityTypeLookup;
        _tenantService = tenantService;
    }

    internal static string StatusName(byte status)
        => StatusNames.TryGetValue(status, out var name) ? name : "Unknown";

    public async Task<ServiceResult> CreateProspectAsync(CreateProspectRequest request)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

            if (string.IsNullOrWhiteSpace(request.Name))
                return ServiceResult.Fail("Prospect name is required.");

            var scoreError = ValidateScores(request.IcpFitScore, request.PainProbabilityScore, request.AccessibilityScore, request.LearningValueScore);
            if (scoreError != null)
                return ServiceResult.Fail(scoreError);

            var campaign = await _campaignRepository.GetByIdAsync(request.ProspectCampaignId, businessId);
            if (campaign == null)
                return ServiceResult.Fail("Campaign not found.");

            var entity = new Prospect
            {
                BusinessId = businessId,
                ProspectCampaignId = request.ProspectCampaignId,
                Name = request.Name.Trim(),
                Segment = request.Segment,
                Location = request.Location,
                BusinessType = request.BusinessType,
                PublicContactRole = request.PublicContactRole,
                Phone = request.Phone,
                Email = request.Email,
                Website = request.Website,
                PublicEvidence = request.PublicEvidence,
                WhyFit = request.WhyFit,
                ResearchSourceUrl = request.ResearchSourceUrl,
                RecommendedFirstContact = request.RecommendedFirstContact,
                IcpFitScore = request.IcpFitScore,
                PainProbabilityScore = request.PainProbabilityScore,
                AccessibilityScore = request.AccessibilityScore,
                LearningValueScore = request.LearningValueScore,
                Status = 1, // Research
                AssignedToUserId = request.AssignedToUserId,
                NextAction = request.NextAction,
                NextActionDate = request.NextActionDate
            };

            var id = await _prospectRepository.InsertAsync(entity);
            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> UpdateProspectAsync(UpdateProspectRequest request)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

            var existing = await _prospectRepository.GetByIdAsync(request.Id, businessId);
            if (existing == null)
                return ServiceResult.Fail("Prospect not found.");

            if (string.IsNullOrWhiteSpace(request.Name))
                return ServiceResult.Fail("Prospect name is required.");

            var scoreError = ValidateScores(request.IcpFitScore, request.PainProbabilityScore, request.AccessibilityScore, request.LearningValueScore);
            if (scoreError != null)
                return ServiceResult.Fail(scoreError);

            existing.Name = request.Name.Trim();
            existing.Segment = request.Segment;
            existing.Location = request.Location;
            existing.BusinessType = request.BusinessType;
            existing.PublicContactRole = request.PublicContactRole;
            existing.Phone = request.Phone;
            existing.Email = request.Email;
            existing.Website = request.Website;
            existing.PublicEvidence = request.PublicEvidence;
            existing.WhyFit = request.WhyFit;
            existing.ResearchSourceUrl = request.ResearchSourceUrl;
            existing.RecommendedFirstContact = request.RecommendedFirstContact;
            existing.IcpFitScore = request.IcpFitScore;
            existing.PainProbabilityScore = request.PainProbabilityScore;
            existing.AccessibilityScore = request.AccessibilityScore;
            existing.LearningValueScore = request.LearningValueScore;
            existing.AssignedToUserId = request.AssignedToUserId;
            existing.NextAction = request.NextAction;
            existing.NextActionDate = request.NextActionDate;

            await _prospectRepository.UpdateAsync(existing);
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> UpdateStatusAsync(int prospectId, byte status)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

            if (!StatusNames.ContainsKey(status))
                return ServiceResult.Fail("Invalid prospect status.");

            var existing = await _prospectRepository.GetByIdAsync(prospectId, businessId);
            if (existing == null)
                return ServiceResult.Fail("Prospect not found.");

            // Converted is a terminal state set only through Convert-to-Lead.
            if (existing.Status == StatusConverted)
                return ServiceResult.Fail("This prospect has already been converted and cannot change status.");

            if (status == StatusConverted)
                return ServiceResult.Fail("Use Convert to Lead to mark a prospect as converted.");

            await _prospectRepository.UpdateStatusAsync(prospectId, businessId, status);
            var cancelled = await CancelOutreachIfClosedAsync(prospectId, businessId, status);
            var result = ServiceResult.Ok();
            result.Message = cancelled > 0
                ? $"Status updated. {cancelled} unsent email(s) of this prospect were cancelled."
                : "Status updated.";
            return result;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<PagedResult<ProspectListDto>> GetProspectsPagedAsync(
        int campaignId, string? priority, byte? status, string? segment, string? nextAction, int page, int pageSize)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;
            var paged = await _prospectRepository.GetPagedByCampaignAsync(
                campaignId, businessId, priority, status, segment, nextAction, page, pageSize);

            var ids = paged.Items.Select(p => p.Id).ToList();
            var lastActivities = ids.Count > 0
                ? await _activityRepository.GetLastActivityByProspectIdsAsync(ids, businessId)
                : new Dictionary<int, ProspectActivity>();

            var typeNames = await _activityTypeLookup.GetNameMapAsync();

            var items = paged.Items.Select(p =>
            {
                var total = ProspectScoring.ComputeTotal(p.IcpFitScore, p.PainProbabilityScore, p.AccessibilityScore, p.LearningValueScore);
                lastActivities.TryGetValue(p.Id, out var last);
                return new ProspectListDto
                {
                    Id = p.Id,
                    ProspectCampaignId = p.ProspectCampaignId,
                    Name = p.Name,
                    Segment = p.Segment,
                    Location = p.Location,
                    Total = total,
                    Priority = ProspectScoring.ComputePriority(total),
                    Status = p.Status,
                    StatusName = StatusName(p.Status),
                    AssignedToUserId = p.AssignedToUserId,
                    NextAction = p.NextAction,
                    NextActionDate = p.NextActionDate,
                    NextActionTime = p.NextActionTime,
                    // Expose only presence flags, never the actual name/phone, so personal data
                    // is not surfaced in the scannable working-list column.
                    HasNextActionContact = !string.IsNullOrWhiteSpace(p.NextActionContactName),
                    HasNextActionPhone = !string.IsNullOrWhiteSpace(p.NextActionPhone),
                    HasNextActionEmail = !string.IsNullOrWhiteSpace(p.NextActionEmail),
                    LastActivityType = last?.ActivityType,
                    LastActivityTypeName = last != null && typeNames.TryGetValue(last.ActivityType, out var ltn) ? ltn : null,
                    LastActivityAtUtc = last?.OccurredAtUtc,
                    LastActivitySentiment = last?.Sentiment,
                    IsConverted = p.Status == StatusConverted
                };
            }).ToList();

            return new PagedResult<ProspectListDto>
            {
                Items = items,
                CurrentPage = paged.CurrentPage,
                PageSize = paged.PageSize,
                TotalCount = paged.TotalCount
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<List<DashboardTaskBriefDto>> GetUpcomingNextActionsBriefAsync(int businessId, int lookAheadDays)
    {
        try
        {
            var prospects = await _prospectRepository.GetUpcomingNextActionsAsync(businessId, lookAheadDays);
            var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
            var tomorrow = today.AddDays(1);

            return prospects.Select(p =>
            {
                // NextActionDate is date-only (no time); represent it at midnight UTC so the brief's
                // date handling (DueAtUtc) stays uniform with sales tasks.
                var dueDate = p.NextActionDate!.Value;
                var urgency = dueDate <= today ? "today" : (dueDate == tomorrow ? "tomorrow" : "upcoming");

                return new DashboardTaskBriefDto
                {
                    Id = p.Id,
                    // Fall back to a generic label when no next-action text was captured.
                    Title = string.IsNullOrWhiteSpace(p.NextAction) ? $"Follow up: {p.Name}" : p.NextAction!,
                    TaskType = "Prospect",
                    DueAtUtc = dueDate.ToDateTime(p.NextActionTime ?? TimeOnly.MinValue, DateTimeKind.Utc),
                    // Surface the planned time (e.g. 10:00) so the brief can show "at 10:00".
                    ScheduledTimeUtc = p.NextActionTime,
                    ContactName = p.Name,
                    Urgency = urgency,
                    IsProspect = true,
                    ProspectId = p.Id
                };
            }).ToList();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ProspectDetailDto?> GetProspectDetailAsync(int prospectId)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;
            var p = await _prospectRepository.GetByIdAsync(prospectId, businessId);
            if (p == null) return null;

            var campaign = await _campaignRepository.GetByIdAsync(p.ProspectCampaignId, businessId);
            var activities = await _activityRepository.GetByProspectAsync(prospectId, businessId);
            var typeNames = await _activityTypeLookup.GetNameMapAsync();

            var total = ProspectScoring.ComputeTotal(p.IcpFitScore, p.PainProbabilityScore, p.AccessibilityScore, p.LearningValueScore);

            return new ProspectDetailDto
            {
                Id = p.Id,
                ProspectCampaignId = p.ProspectCampaignId,
                CampaignName = campaign?.Name ?? "Unknown",
                Name = p.Name,
                Segment = p.Segment,
                Location = p.Location,
                BusinessType = p.BusinessType,
                PublicContactRole = p.PublicContactRole,
                Phone = p.Phone,
                Email = p.Email,
                Website = p.Website,
                PublicEvidence = p.PublicEvidence,
                WhyFit = p.WhyFit,
                ResearchSourceUrl = p.ResearchSourceUrl,
                RecommendedFirstContact = p.RecommendedFirstContact,
                IcpFitScore = p.IcpFitScore,
                PainProbabilityScore = p.PainProbabilityScore,
                AccessibilityScore = p.AccessibilityScore,
                LearningValueScore = p.LearningValueScore,
                Total = total,
                Priority = ProspectScoring.ComputePriority(total),
                Status = p.Status,
                StatusName = StatusName(p.Status),
                AssignedToUserId = p.AssignedToUserId,
                NextAction = p.NextAction,
                NextActionDate = p.NextActionDate,
                IsConverted = p.Status == StatusConverted,
                ConvertedLeadRequestId = p.ConvertedLeadRequestId,
                ConvertedAtUtc = p.ConvertedAtUtc,
                CreatedAtUtc = p.CreatedAtUtc,
                Activities = activities.Select(a => new ProspectActivityDto
                {
                    Id = a.Id,
                    ActivityType = a.ActivityType,
                    ActivityTypeName = typeNames.TryGetValue(a.ActivityType, out var tn) ? tn : "Unknown",
                    OccurredAtUtc = a.OccurredAtUtc,
                    PerformedByUserId = a.PerformedByUserId,
                    Sentiment = a.Sentiment,
                    IsFollowUp = a.IsFollowUp,
                    Outcome = a.Outcome,
                    Notes = a.Notes,
                    NextAction = a.NextAction,
                    NextActionDate = a.NextActionDate,
                    NextActionTime = a.NextActionTime,
                    NextActionContactName = a.NextActionContactName,
                    NextActionPhone = a.NextActionPhone,
                    NextActionEmail = a.NextActionEmail
                }).ToList()
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> AddActivityAsync(AddProspectActivityRequest request)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

            if (!await _activityTypeLookup.ExistsAsync(request.ActivityType))
                return ServiceResult.Fail("Invalid activity type.");

            var prospect = await _prospectRepository.GetByIdAsync(request.ProspectId, businessId);
            if (prospect == null)
                return ServiceResult.Fail("Prospect not found.");

            if (!IsValidSentiment(request.Sentiment))
                return ServiceResult.Fail("Invalid interaction signal.");

            var activity = new ProspectActivity
            {
                BusinessId = businessId,
                ProspectId = request.ProspectId,
                ActivityType = request.ActivityType,
                OccurredAtUtc = request.OccurredAtUtc ?? DateTime.UtcNow,
                Sentiment = request.Sentiment,
                IsFollowUp = request.IsFollowUp,
                Outcome = request.Outcome,
                Notes = request.Notes,
                NextAction = request.NextAction,
                NextActionDate = request.NextActionDate,
                NextActionTime = request.NextActionTime,
                NextActionContactName = request.NextActionContactName,
                NextActionPhone = request.NextActionPhone,
                NextActionEmail = request.NextActionEmail
            };

            var id = await _activityRepository.InsertAsync(activity);

            // Optionally advance the prospect status (e.g. Research -> Contacting after a call),
            // but never to/away from the terminal Converted state here.
            if (request.NewStatus.HasValue
                && request.NewStatus.Value != StatusConverted
                && prospect.Status != StatusConverted
                && StatusNames.ContainsKey(request.NewStatus.Value)
                && request.NewStatus.Value != prospect.Status)
            {
                await _prospectRepository.UpdateStatusAsync(request.ProspectId, businessId, request.NewStatus.Value);
                await CancelOutreachIfClosedAsync(request.ProspectId, businessId, request.NewStatus.Value);
            }

            // Mirror the follow-up onto the prospect so the working list "Next Action" stays current,
            // including the structured time / contact name / phone captured for the next action.
            if (!string.IsNullOrWhiteSpace(request.NextAction) || request.NextActionDate.HasValue
                || request.NextActionTime.HasValue
                || !string.IsNullOrWhiteSpace(request.NextActionContactName)
                || !string.IsNullOrWhiteSpace(request.NextActionPhone)
                || !string.IsNullOrWhiteSpace(request.NextActionEmail))
            {
                prospect.NextAction = request.NextAction;
                prospect.NextActionDate = request.NextActionDate;
                prospect.NextActionTime = request.NextActionTime;
                prospect.NextActionContactName = request.NextActionContactName;
                prospect.NextActionPhone = request.NextActionPhone;
                prospect.NextActionEmail = request.NextActionEmail;
                await _prospectRepository.UpdateAsync(prospect);
            }

            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> UpdateActivityAsync(UpdateProspectActivityRequest request)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

            if (!await _activityTypeLookup.ExistsAsync(request.ActivityType))
                return ServiceResult.Fail("Invalid activity type.");

            if (!IsValidSentiment(request.Sentiment))
                return ServiceResult.Fail("Invalid interaction signal.");

            var existing = await _activityRepository.GetByIdAsync(request.Id, businessId);
            if (existing == null)
                return ServiceResult.Fail("Activity not found.");

            existing.ActivityType = request.ActivityType;
            existing.OccurredAtUtc = request.OccurredAtUtc ?? existing.OccurredAtUtc;
            existing.Sentiment = request.Sentiment;
            existing.IsFollowUp = request.IsFollowUp;
            existing.Outcome = request.Outcome;
            existing.Notes = request.Notes;
            existing.NextAction = request.NextAction;
            existing.NextActionDate = request.NextActionDate;
            existing.NextActionTime = request.NextActionTime;
            existing.NextActionContactName = request.NextActionContactName;
            existing.NextActionPhone = request.NextActionPhone;
            existing.NextActionEmail = request.NextActionEmail;

            await _activityRepository.UpdateActivityAsync(existing);

            // Keep the prospect's mirrored "next action" in step with the edited activity, so the
            // working list and dashboard brief reflect the change (the Add path already does this;
            // previously the Update path did not, leaving the prospect stale after an edit).
            var prospect = await _prospectRepository.GetByIdAsync(existing.ProspectId, businessId);
            if (prospect != null)
            {
                prospect.NextAction = request.NextAction;
                prospect.NextActionDate = request.NextActionDate;
                prospect.NextActionTime = request.NextActionTime;
                prospect.NextActionContactName = request.NextActionContactName;
                prospect.NextActionPhone = request.NextActionPhone;
                prospect.NextActionEmail = request.NextActionEmail;
                await _prospectRepository.UpdateAsync(prospect);
            }

            return ServiceResult.Ok(existing.Id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> ConvertToLeadAsync(ConvertProspectRequest request)
    {
        try
        {
            var businessId = _tenantService.CurrentBusinessId;

            var prospect = await _prospectRepository.GetByIdAsync(request.ProspectId, businessId);
            if (prospect == null)
                return ServiceResult.Fail("Prospect not found.");

            // Guard double-convert.
            if (prospect.Status == StatusConverted)
                return ServiceResult.Fail("This prospect has already been converted.");

            if (string.IsNullOrWhiteSpace(request.FirstName))
                return ServiceResult.Fail("A first name is required to create the contact.");

            if (string.IsNullOrWhiteSpace(request.Email) && string.IsNullOrWhiteSpace(request.PhoneNumber))
                return ServiceResult.Fail("Either an email or a phone number is required to create the contact.");

            // 1) Create the Sales Contact (reuses existing dedup + validation).
            var contactResult = await _contactService.CreateContactAsync(new CreateContactRequest
            {
                FirstName = request.FirstName.Trim(),
                LastName = request.LastName,
                Email = request.Email,
                PhoneNumber = request.PhoneNumber,
                CompanyName = request.CompanyName ?? prospect.Name,
                JobTitle = request.JobTitle ?? prospect.PublicContactRole,
                Country = request.Country ?? prospect.Location,
                Notes = prospect.WhyFit
            });

            if (!contactResult.Success || !contactResult.Id.HasValue)
                return ServiceResult.Fail(contactResult.Message ?? "Could not create the contact from this prospect.");

            var contactId = contactResult.Id.Value;

            // 2) Create the Lead (Source = Cold Call), product from the campaign.
            var campaign = await _campaignRepository.GetByIdAsync(prospect.ProspectCampaignId, businessId);

            var leadResult = await _leadRequestService.CreateLeadRequestAsync(new CreateLeadRequestDto
            {
                ContactId = contactId,
                ProductId = campaign?.SalesProductId,
                LeadSourceTypeId = ColdCallLeadSourceTypeId,
                SourceUrl = prospect.ResearchSourceUrl,
                RequestText = string.IsNullOrWhiteSpace(request.RequestText) ? prospect.WhyFit : request.RequestText
            });

            if (!leadResult.Success || !leadResult.Id.HasValue)
                return ServiceResult.Fail(leadResult.Message ?? "Contact created, but the lead could not be created.");

            var leadRequestId = leadResult.Id.Value;

            // 3) Mark the prospect converted and keep the back-reference for scoring measurement.
            await _prospectRepository.SetConvertedAsync(request.ProspectId, businessId, leadRequestId);
            await CancelOutreachIfClosedAsync(request.ProspectId, businessId, StatusConverted);

            // 4) Record the conversion on the prospect's own timeline (survives conversion).
            await _activityRepository.InsertAsync(new ProspectActivity
            {
                BusinessId = businessId,
                ProspectId = request.ProspectId,
                ActivityType = 8, // Other
                OccurredAtUtc = DateTime.UtcNow,
                Outcome = "Converted to lead",
                Notes = $"Converted to Contact #{contactId} and Lead #{leadRequestId} (Source: Cold Call)."
            });

            return ServiceResult.Ok(leadRequestId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// A converted or disqualified prospect is never contacted (outreach R12.10): its unsent emails
    /// are cancelled straight away, so the prospect page and the queue show it at once. A message
    /// already in Sending is left alone; the dispatcher re-check blocks anything that slips through.
    /// Returns the number of emails cancelled.
    /// </summary>
    private async Task<int> CancelOutreachIfClosedAsync(int prospectId, int businessId, byte status)
    {
        if (status is not (StatusConverted or StatusDisqualified))
            return 0;

        return await _outreachMessageRepository.CancelUnsentForProspectAsync(businessId, prospectId,
            status == StatusConverted ? "Prospect converted" : "Prospect excluded (disqualified)");
    }

    /// <summary>Sentiment must be null or 1 (Positive), 2 (Neutral), 3 (Negative).</summary>
    private static bool IsValidSentiment(byte? sentiment)
        => !sentiment.HasValue || sentiment.Value is 1 or 2 or 3;

    /// <summary>Each score dimension must be 0-5. Returns an error message or null when valid.</summary>
    private static string? ValidateScores(byte icp, byte pain, byte accessibility, byte learningValue)
    {
        if (icp > 5 || pain > 5 || accessibility > 5 || learningValue > 5)
            return "Each score must be between 0 and 5.";
        return null;
    }
}
