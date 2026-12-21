using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>The Email results card and the campaign notes of one campaign (mockup tab 16 A).</summary>
public record CampaignResults(ReportFigures Figures, List<CampaignNote> Notes, int NotesTotal, int NotesPage, int NotesPageSize)
{
    public int NotesTotalPages => NotesTotal == 0 ? 1 : (int)Math.Ceiling((double)NotesTotal / NotesPageSize);
}

/// <summary>How a campaign stands in an evaluation group.</summary>
public enum GroupMembership
{
    NotChosen,
    Included,
    Excluded
}

/// <summary>One membership choice submitted from the group form.</summary>
public record GroupMembershipInput(int CampaignId, GroupMembership Membership, string? ExclusionNote);

/// <summary>A campaign of the group's market on the form (mockup tab 16 D).</summary>
public record GroupCandidate(int CampaignId, string Name, byte Status, bool IsDryRun, GroupMembership Membership, string? ExclusionNote);

/// <summary>The create/edit form of an evaluation group.</summary>
public record GroupForm(EvaluationGroup? Group, bool IsMarketFixed, List<GroupCandidate> Candidates, List<OutreachMarket> Markets);

/// <summary>One row of the evaluation groups list (mockup tab 16 C).</summary>
public record GroupListRow(EvaluationGroup Group, int Included, int Excluded, ReportFigures Figures);

/// <summary>One included campaign of a group report, with its figures and comparison (R27.20, R27.25).</summary>
public record GroupCampaignRow(int CampaignId, string Name, ReportFigures Figures, int DistinctSubjects, string? Subject,
    int EmailDailyLimit, bool IsLimitDefault, int EffectiveDailyLimit);

/// <summary>An excluded candidate with its reason (R27.19).</summary>
public record GroupExcludedRow(int CampaignId, string Name, string? Reason);

/// <summary>The group report (mockup tab 6).</summary>
public record GroupReport(EvaluationGroup Group, List<GroupCampaignRow> Included, List<GroupExcludedRow> Excluded, ReportFigures Total);

/// <summary>
/// Phase B reporting (task 23.3, R27, mockup tabs 6 and 16): the campaign email results, the
/// attribution entry per prospect, campaign notes, and evaluation groups with their report. Figures
/// come from <see cref="OutreachReportCalculator"/>; a campaign's own figures never depend on the
/// groups it is in (R27.13, R27.17).
/// </summary>
public class OutreachReportService
{
    public const int MaxAttributionNoteLength = 1000;
    public const int MaxCampaignNoteLength = 4000;
    public const int MaxGroupNameLength = 100;
    public const int MaxRegionLength = 100;
    public const int MaxExclusionNoteLength = 500;
    public const string GroupAuditEntity = "EvaluationGroup";
    public const string AttributionAuditEntity = "ProspectAttribution";
    private const byte EmailChannel = (byte)OutreachChannel.Email;

    private readonly OutreachReportRepository _reportRepository;
    private readonly ProspectAttributionRepository _attributionRepository;
    private readonly CampaignNoteRepository _noteRepository;
    private readonly EvaluationGroupRepository _groupRepository;
    private readonly ProspectCampaignRepository _campaignRepository;
    private readonly ProspectRepository _prospectRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;
    private readonly OutreachOptions _options;
    private readonly OutreachMarketService _marketService;

    public OutreachReportService(OutreachReportRepository reportRepository, ProspectAttributionRepository attributionRepository,
        CampaignNoteRepository noteRepository, EvaluationGroupRepository groupRepository, ProspectCampaignRepository campaignRepository,
        ProspectRepository prospectRepository, AuditEntryRepository auditRepository, OutreachTransaction transaction, OutreachOptions options,
        OutreachMarketService marketService)
    {
        _marketService = marketService;
        _reportRepository = reportRepository;
        _attributionRepository = attributionRepository;
        _noteRepository = noteRepository;
        _groupRepository = groupRepository;
        _campaignRepository = campaignRepository;
        _prospectRepository = prospectRepository;
        _auditRepository = auditRepository;
        _transaction = transaction;
        _options = options;
    }

    // ================================================================== campaign results and notes

    public async Task<CampaignResults> GetCampaignResultsAsync(int businessId, int campaignId, int notesPage, DateOnly reportDate)
    {
        try
        {
            var campaignIds = new[] { campaignId };
            var figures = OutreachReportCalculator.Calculate(await _reportRepository.GetDataAsync(businessId, campaignIds), campaignIds, reportDate);
            var (notes, total) = await _noteRepository.GetPageAsync(businessId, campaignId, Math.Max(notesPage, 1));
            var pageSize = CampaignNoteRepository.DefaultPageSize;
            var totalPages = total == 0 ? 1 : (int)Math.Ceiling((double)total / pageSize);
            return new CampaignResults(figures, notes, total, Math.Clamp(notesPage, 1, totalPages), pageSize);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> AddCampaignNoteAsync(int businessId, int campaignId, byte category, string? noteText, string userId)
    {
        try
        {
            var errors = new List<string>();
            if (!Enum.IsDefined(typeof(CampaignNoteCategory), category))
                errors.Add("Choose a category.");
            var text = noteText?.Trim();
            if (string.IsNullOrEmpty(text))
                errors.Add("Write the note (1 to 4,000 characters).");
            else if (text.Length > MaxCampaignNoteLength)
                errors.Add($"The note is {text.Length:N0} characters; the most is 4,000.");
            if (errors.Count > 0)
                return ServiceResult.Fail(string.Join(" ", errors));

            if (await _campaignRepository.GetByIdUnfilteredAsync(campaignId, businessId) == null)
                return ServiceResult.Fail("Campaign not found.");

            var id = await _noteRepository.InsertAsync(new CampaignNote
            {
                BusinessId = businessId,
                ProspectCampaignId = campaignId,
                Category = (CampaignNoteCategory)category,
                NoteText = text!,
                CreatedByUserId = userId
            });
            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public static string CategoryLabel(CampaignNoteCategory category) => category switch
    {
        CampaignNoteCategory.Objections => "Objections",
        CampaignNoteCategory.ReplyPatterns => "Reply patterns",
        CampaignNoteCategory.OnboardingFriction => "Onboarding friction",
        CampaignNoteCategory.SupportRequests => "Support requests",
        _ => category.ToString()
    };

    // ================================================================== attribution

    public Task<ProspectAttribution?> GetAttributionAsync(int businessId, int prospectId) =>
        _attributionRepository.GetAsync(businessId, prospectId);

    /// <summary>
    /// Saves the three counts of a prospect (R27.2, R27.3): blank keeps Unknown, otherwise a whole
    /// number from 0. Any invalid field rejects the whole save and keeps the stored values.
    /// </summary>
    public async Task<ServiceResult> SaveAttributionAsync(int businessId, int prospectId, string? trials, string? activated, string? paid,
        string? note, string userId, DateTime nowUtc)
    {
        try
        {
            var errors = new List<string>();
            var trialValue = ParseCount(trials, "Trial registrations", errors);
            var activatedValue = ParseCount(activated, "Activated trials", errors);
            var paidValue = ParseCount(paid, "Paid subscriptions", errors);
            var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            if (trimmedNote is { Length: > MaxAttributionNoteLength })
                errors.Add($"Note: {trimmedNote.Length:N0} characters; the most is 1,000.");
            if (errors.Count > 0)
                return ServiceResult.Fail("Nothing was saved. " + string.Join(" ", errors));

            if (await _prospectRepository.GetByIdUnfilteredAsync(prospectId, businessId) == null)
                return ServiceResult.Fail("Prospect not found.");

            await _transaction.RunAsync(async () =>
            {
                await _attributionRepository.UpsertAsync(new ProspectAttribution
                {
                    BusinessId = businessId,
                    ProspectId = prospectId,
                    TrialRegistrations = trialValue,
                    ActivatedTrials = activatedValue,
                    PaidSubscriptions = paidValue,
                    Note = trimmedNote,
                    RecordedByUserId = userId,
                    RecordedAtUtc = nowUtc
                });
                await _auditRepository.InsertAsync(new AuditEntry
                {
                    BusinessId = businessId,
                    EntityType = AttributionAuditEntity,
                    EntityId = prospectId,
                    ActionType = "Saved",
                    ActedByUserId = userId,
                    Detail = $"Trials {Show(trialValue)}, activated {Show(activatedValue)}, paid {Show(paidValue)}."
                });
            });
            return ServiceResult.Ok(prospectId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Blank is Unknown (null); otherwise a whole number from 0, or an error naming the field.</summary>
    public static int? ParseCount(string? value, string field, List<string> errors)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            errors.Add($"{field}: \"{text}\" is not a whole number from 0. Leave it blank if you do not know.");
            return null;
        }
        return number;
    }

    private static string Show(int? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "Unknown";

    // ================================================================== evaluation groups

    public async Task<(List<GroupListRow> Rows, int TotalCount, int Page)> GetGroupsPageAsync(int businessId, int page, DateOnly reportDate)
    {
        try
        {
            var (groups, total) = await _groupRepository.GetPageAsync(businessId, Math.Max(page, 1));
            var rows = new List<GroupListRow>();
            foreach (var group in groups)
            {
                var members = await _groupRepository.GetMembersAsync(businessId, group.Id);
                var included = members.Where(member => member.IsIncluded).Select(member => member.ProspectCampaignId).ToList();
                var figures = OutreachReportCalculator.Calculate(await _reportRepository.GetDataAsync(businessId, included), included, reportDate);
                rows.Add(new GroupListRow(group, included.Count, members.Count - included.Count, figures));
            }

            var totalPages = total == 0 ? 1 : (int)Math.Ceiling((double)total / EvaluationGroupRepository.DefaultPageSize);
            return (rows, total, Math.Clamp(page, 1, totalPages));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The form: a new group has no candidates yet (they depend on the market chosen when it is saved).</summary>
    public async Task<GroupForm?> GetGroupFormAsync(int businessId, int? groupId)
    {
        try
        {
            if (groupId == null)
                return new GroupForm(null, false, new List<GroupCandidate>(), await _marketService.GetChoicesAsync(null));

            var group = await _groupRepository.GetByIdAsync(groupId.Value, businessId);
            if (group == null)
                return null;
            var markets = await _marketService.GetChoicesAsync(group.MarketCode);

            var members = (await _groupRepository.GetMembersAsync(businessId, group.Id)).ToDictionary(member => member.ProspectCampaignId);
            var candidates = (await CampaignsOfMarketAsync(businessId, group.MarketCode))
                .Select(campaign =>
                {
                    members.TryGetValue(campaign.Id, out var member);
                    var membership = member == null ? GroupMembership.NotChosen
                        : member.IsIncluded ? GroupMembership.Included : GroupMembership.Excluded;
                    return new GroupCandidate(campaign.Id, campaign.Name, campaign.Status, campaign.IsDryRun, membership, member?.ExclusionNote);
                })
                .ToList();
            return new GroupForm(group, members.Count > 0, candidates, markets);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Creates or updates a group and its memberships (R27.14 to R27.18) in one transaction. Every
    /// invalid field is named and nothing is saved. The market cannot change once the group has a
    /// campaign. Each membership change gets one audit entry with the user and the time.
    /// </summary>
    public async Task<ServiceResult> SaveGroupAsync(int businessId, int? groupId, string? name, string? marketCode, string? regionLabel,
        IReadOnlyCollection<GroupMembershipInput> memberships, string userId)
    {
        try
        {
            var errors = new List<string>();
            var trimmedName = name?.Trim() ?? string.Empty;
            var market = marketCode?.Trim().ToUpperInvariant() ?? string.Empty;
            var region = string.IsNullOrWhiteSpace(regionLabel) ? null : regionLabel.Trim();

            if (trimmedName.Length == 0)
                errors.Add("Name: enter a name (1 to 100 characters).");
            else if (trimmedName.Length > MaxGroupNameLength)
                errors.Add($"Name: {trimmedName.Length} characters; the most is 100.");
            // A group that already has this market may keep it even after the market was switched off.
            var isCurrentMarket = groupId.HasValue
                && (await _groupRepository.GetByIdAsync(groupId.Value, businessId))?.MarketCode == market;
            if (!isCurrentMarket && await _marketService.FindActiveAsync(market) == null)
                errors.Add("Market: choose a market from the list.");
            if (region is { Length: > MaxRegionLength })
                errors.Add($"Region label: {region.Length} characters; the most is 100.");
            if (trimmedName.Length is > 0 and <= MaxGroupNameLength && await _groupRepository.IsNameUsedAsync(businessId, trimmedName, groupId))
                errors.Add($"Name: \"{trimmedName}\" is already used by another group of this business.");

            EvaluationGroup? existing = null;
            List<EvaluationGroupCampaign> currentMembers = new();
            if (groupId.HasValue)
            {
                existing = await _groupRepository.GetByIdAsync(groupId.Value, businessId);
                if (existing == null)
                    return ServiceResult.Fail("Evaluation group not found.");
                currentMembers = await _groupRepository.GetMembersAsync(businessId, existing.Id);
                if (currentMembers.Count > 0 && !string.Equals(existing.MarketCode, market, StringComparison.Ordinal))
                    errors.Add($"Market: fixed at {existing.MarketCode} because the group already has campaigns. Create a separate group for another market.");
            }

            // Memberships are checked against the market being saved, so a market change on a group
            // without campaigns can never bring in a campaign of the old market. A "not chosen" row
            // of another market with nothing stored is simply ignored.
            var campaigns = (await CampaignsOfMarketAsync(businessId, market)).ToDictionary(campaign => campaign.Id);
            var storedIds = currentMembers.Select(member => member.ProspectCampaignId).ToHashSet();
            memberships = memberships
                .Where(input => !(input.Membership == GroupMembership.NotChosen && !storedIds.Contains(input.CampaignId) && !campaigns.ContainsKey(input.CampaignId)))
                .ToList();
            foreach (var input in memberships)
            {
                if (!campaigns.TryGetValue(input.CampaignId, out var campaign))
                {
                    errors.Add(existing != null && existing.MarketCode != market
                        ? $"Market: save the change to {market} first, then choose its campaigns."
                        : "A campaign in the list is not an email campaign of this market. Reload the page.");
                    continue;
                }
                if (input.Membership == GroupMembership.Excluded && input.ExclusionNote?.Trim().Length > MaxExclusionNoteLength)
                    errors.Add($"{campaign.Name}: the reason is {input.ExclusionNote.Trim().Length} characters; the most is 500.");
            }
            if (memberships.Select(input => input.CampaignId).Distinct().Count() != memberships.Count)
                errors.Add("A campaign appears twice. Reload the page.");

            if (errors.Count > 0)
                return ServiceResult.Fail("Nothing was saved.\n" + string.Join("\n", errors.Distinct()));

            var savedId = await _transaction.RunAsync(async () =>
            {
                int id;
                if (existing == null)
                {
                    id = await _groupRepository.InsertAsync(new EvaluationGroup
                    {
                        BusinessId = businessId,
                        Name = trimmedName,
                        MarketCode = market,
                        RegionLabel = region,
                        CreatedByUserId = userId
                    });
                    await AuditGroupAsync(businessId, id, "Created", userId, $"Group \"{trimmedName}\" created, market {market}, region {region ?? "none"}.");
                }
                else
                {
                    id = existing.Id;
                    if (existing.Name != trimmedName || existing.MarketCode != market || existing.RegionLabel != region)
                    {
                        await _groupRepository.UpdateAsync(new EvaluationGroup
                        {
                            Id = id,
                            BusinessId = businessId,
                            Name = trimmedName,
                            MarketCode = market,
                            RegionLabel = region,
                            UpdatedByUserId = userId
                        });
                        await AuditGroupAsync(businessId, id, "Updated", userId,
                            $"Name \"{existing.Name}\" -> \"{trimmedName}\"; market {existing.MarketCode} -> {market}; region {existing.RegionLabel ?? "none"} -> {region ?? "none"}.");
                    }
                }

                var current = currentMembers.ToDictionary(member => member.ProspectCampaignId);
                foreach (var input in memberships)
                {
                    var campaignName = campaigns.TryGetValue(input.CampaignId, out var named) ? named.Name : "Campaign " + input.CampaignId;
                    current.TryGetValue(input.CampaignId, out var before);
                    var note = input.Membership == GroupMembership.Excluded && !string.IsNullOrWhiteSpace(input.ExclusionNote)
                        ? input.ExclusionNote.Trim() : null;

                    if (input.Membership == GroupMembership.NotChosen)
                    {
                        if (before != null && await _groupRepository.RemoveMemberAsync(id, input.CampaignId))
                            await AuditGroupAsync(businessId, id, "CampaignRemoved", userId, $"{campaignName} removed from the group.");
                        continue;
                    }

                    var isIncluded = input.Membership == GroupMembership.Included;
                    if (before != null && before.IsIncluded == isIncluded && before.ExclusionNote == note)
                        continue;

                    await _groupRepository.UpsertMemberAsync(id, input.CampaignId, isIncluded, note, userId);
                    await AuditGroupAsync(businessId, id, isIncluded ? "CampaignIncluded" : "CampaignExcluded", userId,
                        isIncluded ? $"{campaignName} included." : $"{campaignName} excluded: {note ?? "no reason given"}.");
                }

                return id;
            });

            return ServiceResult.Ok(savedId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<GroupReport?> GetGroupReportAsync(int businessId, int groupId, DateOnly reportDate)
    {
        try
        {
            var group = await _groupRepository.GetByIdAsync(groupId, businessId);
            if (group == null)
                return null;

            var members = await _groupRepository.GetMembersAsync(businessId, groupId);
            var campaigns = (await _campaignRepository.GetAllByBusinessUnfilteredAsync(businessId)).ToDictionary(campaign => campaign.Id);
            var includedIds = members.Where(member => member.IsIncluded).Select(member => member.ProspectCampaignId).ToList();

            var data = await _reportRepository.GetDataAsync(businessId, includedIds);
            var comparison = (await _reportRepository.GetComparisonAsync(businessId, includedIds)).ToDictionary(row => row.CampaignId);
            var ceiling = _options.MaxDailyCap;

            var included = includedIds
                .Select(id =>
                {
                    comparison.TryGetValue(id, out var facts);
                    var limit = facts?.EmailDailyLimit ?? CampaignOutreachService.DefaultEmailDailyLimit;
                    return new GroupCampaignRow(id, campaigns.TryGetValue(id, out var campaign) ? campaign.Name : "Campaign " + id,
                        OutreachReportCalculator.Calculate(data, new[] { id }, reportDate),
                        facts?.DistinctSubjects ?? 0, facts?.Subject, limit, facts?.EmailDailyLimit == null,
                        OutreachSchedule.EffectiveDailyLimit(facts?.SenderDailyCap ?? ceiling, limit, ceiling));
                })
                .OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var excluded = members.Where(member => !member.IsIncluded)
                .Select(member => new GroupExcludedRow(member.ProspectCampaignId,
                    campaigns.TryGetValue(member.ProspectCampaignId, out var campaign) ? campaign.Name : "Campaign " + member.ProspectCampaignId,
                    member.ExclusionNote))
                .OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new GroupReport(group, included, excluded, OutreachReportCalculator.Calculate(data, includedIds, reportDate));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Every email campaign of the business in a market (any status: a closed campaign can still be judged).</summary>
    private async Task<List<ProspectCampaign>> CampaignsOfMarketAsync(int businessId, string marketCode) =>
        (await _campaignRepository.GetAllByBusinessUnfilteredAsync(businessId))
        .Where(campaign => (byte)campaign.OutreachChannel == EmailChannel
                           && string.Equals(campaign.MarketCode?.Trim(), marketCode, StringComparison.OrdinalIgnoreCase))
        .OrderBy(campaign => campaign.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    private Task<int> AuditGroupAsync(int businessId, int groupId, string action, string userId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = GroupAuditEntity,
            EntityId = groupId,
            ActionType = action,
            ActedByUserId = userId,
            Detail = detail
        });
}
