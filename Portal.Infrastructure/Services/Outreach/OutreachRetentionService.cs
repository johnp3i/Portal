using System.Globalization;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>What one retention run did.</summary>
public record RetentionRunResult(bool IsEnforced, int Candidates, int Anonymised, int Postponed, int Failed, int ResearchCleared);

/// <summary>A prospect on the retention list, with why and since when it is due (mockup tab 17 B).</summary>
public record RetentionRow(RetentionCandidate Candidate, AnonymisationReason Reason, DateTime DueSinceUtc, int AgeDays);

/// <summary>The retention card of the Data requests page.</summary>
public record RetentionOverview(bool IsEnforced, DateTime? LastRunAtUtc, string? LastRunSummary, int UncontactedDays, int ContactedDays,
    List<RetentionRow> Rows, int TotalCount, int Page, int PageSize)
{
    public int TotalPages => TotalCount == 0 ? 1 : (int)Math.Ceiling((double)TotalCount / PageSize);
}

/// <summary>
/// The daily retention job (R26.1, R26.2, R26.4, R26.15). Removing a prospect means anonymising it in
/// place (<see cref="OutreachAnonymiser"/>), so the statistics stay. A prospect is never touched when it
/// has a reply outcome, was converted to a lead, or has a retention hold. The job starts in preview
/// mode: it lists and audits what it would anonymise and changes nothing, until a Super Admin switches
/// enforcement on (the live setting "Outreach.RetentionEnforced"). One prospect failing never stops the
/// run: that prospect stays unchanged, the failure is audited and an administrator is alerted.
/// </summary>
public class OutreachRetentionService
{
    public const string EnforcedKey = "Outreach.RetentionEnforced";
    public const string LastRunAtKey = "Outreach.RetentionLastRunAtUtc";
    public const string LastRunSummaryKey = "Outreach.RetentionLastRunSummary";
    public const int BatchSize = 200;
    public const int MaxIdsInAudit = 50;
    public const int PageSize = 15;

    public const string AuditEntity = "Retention";
    public const string AuditPreview = "RetentionPreview";
    public const string AuditAnonymised = "RetentionAnonymised";
    public const string AuditResearchCleared = "RetentionResearchCleared";
    public const string AuditFailed = "RetentionFailed";
    public const string AuditEnforcementChanged = "RetentionEnforcementChanged";
    public const string AuditHoldSet = "RetentionHoldSet";
    public const string AuditHoldRemoved = "RetentionHoldRemoved";

    private readonly ProspectAnonymisationRepository _anonymisationRepository;
    private readonly ProspectEligibilityRepository _eligibilityRepository;
    private readonly OutreachAnonymiser _anonymiser;
    private readonly AuditEntryRepository _auditRepository;
    private readonly PlatformConfigRepository _configRepository;
    private readonly IOutreachAdminAlert _alert;
    private readonly OutreachOptions _options;

    public OutreachRetentionService(ProspectAnonymisationRepository anonymisationRepository,
        ProspectEligibilityRepository eligibilityRepository, OutreachAnonymiser anonymiser, AuditEntryRepository auditRepository,
        PlatformConfigRepository configRepository, IOutreachAdminAlert alert, OutreachOptions options)
    {
        _anonymisationRepository = anonymisationRepository;
        _eligibilityRepository = eligibilityRepository;
        _anonymiser = anonymiser;
        _auditRepository = auditRepository;
        _configRepository = configRepository;
        _alert = alert;
        _options = options;
    }

    // ================================================================== the switch

    /// <summary>True only when a Super Admin switched enforcement on; anything else (or no value) is preview mode.</summary>
    public async Task<bool> IsEnforcedAsync()
    {
        try
        {
            var record = await _configRepository.GetByKeyAsync(EnforcedKey);
            return string.Equals(record?.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<ServiceResult> SetEnforcedAsync(bool isEnforced, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can switch the retention job on or off.");

            if (await IsEnforcedAsync() == isEnforced)
                return ServiceResult.Fail(isEnforced ? "Retention is already switched on." : "Retention is already in preview mode.");

            await _configRepository.UpsertAsync(EnforcedKey, isEnforced ? "true" : "false");
            await AuditAsync(null, AuditEnforcementChanged, null, actorUserId,
                isEnforced ? "Retention switched on: due prospects are anonymised at each daily run."
                           : "Retention switched back to preview mode: nothing is anonymised.");
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ================================================================== the daily run

    /// <summary>One run over every business. Preview mode only records what it would do.</summary>
    public async Task<RetentionRunResult> RunAsync(DateTime nowUtc)
    {
        try
        {
            var isEnforced = await IsEnforcedAsync();
            var candidates = await FindCandidatesAsync(null, nowUtc, BatchSize);
            var disqualified = await _anonymisationRepository.FindDisqualifiedForResearchClearingAsync(BatchSize);

            var anonymised = 0;
            var postponed = 0;
            var failed = 0;
            var researchCleared = 0;

            if (!isEnforced)
            {
                foreach (var group in candidates.GroupBy(row => row.Candidate.BusinessId))
                {
                    var ids = group.Select(row => row.Candidate.ProspectId).ToList();
                    await AuditAsync(group.Key, AuditPreview, null, null,
                        $"Preview: {ids.Count} prospect(s) would be anonymised ({IdList(ids)}); "
                        + $"{disqualified.Count(item => item.BusinessId == group.Key)} disqualified prospect(s) would have their research data cleared.");
                }
            }
            else
            {
                foreach (var row in candidates)
                {
                    var candidate = row.Candidate;
                    try
                    {
                        var outcome = await _anonymiser.AnonymiseAsync(candidate.BusinessId, candidate.ProspectId, row.Reason, null);
                        switch (outcome)
                        {
                            case AnonymisationOutcome.Done:
                                anonymised++;
                                await AuditAsync(candidate.BusinessId, AuditAnonymised, candidate.ProspectId, null, "Anonymised by the retention job: " + ReasonText(row.Reason) + ".");
                                break;
                            case AnonymisationOutcome.MessageInFlight:
                                postponed++;
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        // The record stays unchanged (the anonymiser rolled back); carry on with the others (R26.2).
                        failed++;
                        await RecordFailureAsync(candidate.BusinessId, candidate.ProspectId, ex);
                    }
                }

                foreach (var (businessId, prospectId) in disqualified)
                {
                    try
                    {
                        if (await _anonymiser.ClearResearchAsync(businessId, prospectId) == AnonymisationOutcome.Done)
                        {
                            researchCleared++;
                            await AuditAsync(businessId, AuditResearchCleared, prospectId, null, "Research data of a disqualified prospect cleared by the retention job.");
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        await RecordFailureAsync(businessId, prospectId, ex);
                    }
                }
            }

            var result = new RetentionRunResult(isEnforced, candidates.Count, anonymised, postponed, failed, researchCleared);
            await StoreLastRunAsync(nowUtc, result, disqualified.Count);
            return result;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ================================================================== the page

    /// <summary>The retention card for one business: the switch, the last run and the list of what would be anonymised.</summary>
    public async Task<RetentionOverview> GetOverviewAsync(int businessId, DateTime nowUtc, int page)
    {
        try
        {
            var all = await FindCandidatesAsync(businessId, nowUtc, 1000);
            var totalPages = all.Count == 0 ? 1 : (int)Math.Ceiling((double)all.Count / PageSize);
            var current = Math.Clamp(page, 1, totalPages);
            var rows = all.Skip((current - 1) * PageSize).Take(PageSize).ToList();

            var lastRunAt = await _configRepository.GetByKeyAsync(LastRunAtKey);
            var lastRunSummary = await _configRepository.GetByKeyAsync(LastRunSummaryKey);
            return new RetentionOverview(await IsEnforcedAsync(), ParseUtc(lastRunAt?.Value), lastRunSummary?.Value,
                _options.UncontactedRetentionDays, _options.ContactedRetentionDays, rows, all.Count, current, PageSize);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Sets or removes the retention hold of a prospect (R26.4); logged with the user.</summary>
    public async Task<ServiceResult> SetHoldAsync(int businessId, int prospectId, bool isHold, string actorUserId)
    {
        try
        {
            if (!await _eligibilityRepository.SetRetentionHoldAsync(businessId, prospectId, isHold))
                return ServiceResult.Fail("Prospect not found.");

            await AuditAsync(businessId, isHold ? AuditHoldSet : AuditHoldRemoved, prospectId, actorUserId,
                isHold ? "Retention hold set: the retention job skips this prospect." : "Retention hold removed.");
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ================================================================== helpers

    private async Task<List<RetentionRow>> FindCandidatesAsync(int? businessId, DateTime nowUtc, int take)
    {
        var candidates = await _anonymisationRepository.FindRetentionCandidatesAsync(businessId,
            nowUtc.AddDays(-_options.UncontactedRetentionDays), nowUtc.AddDays(-_options.ContactedRetentionDays), take);

        return candidates.Select(candidate =>
        {
            var isContacted = candidate.LastAcceptedAtUtc.HasValue;
            var dueSince = isContacted
                ? candidate.LastAcceptedAtUtc!.Value.AddDays(_options.ContactedRetentionDays)
                : candidate.CreatedAtUtc.AddDays(_options.UncontactedRetentionDays);
            return new RetentionRow(candidate,
                isContacted ? AnonymisationReason.RetentionContacted : AnonymisationReason.RetentionUncontacted,
                dueSince,
                (int)(nowUtc - (candidate.LastAcceptedAtUtc ?? candidate.CreatedAtUtc)).TotalDays);
        }).ToList();
    }

    public static string ReasonText(AnonymisationReason reason) => reason switch
    {
        AnonymisationReason.RetentionUncontacted => "never contacted, past the retention period",
        AnonymisationReason.RetentionContacted => "contacted, past the retention period since the last accepted email",
        AnonymisationReason.DisqualifiedResearchCleared => "disqualified, research data cleared",
        _ => "erasure request"
    };

    private async Task RecordFailureAsync(int businessId, int prospectId, Exception ex)
    {
        try
        {
            // The type of the error, never its message: a message can quote data.
            await AuditAsync(businessId, AuditFailed, prospectId, null, "The retention job could not process this prospect (" + ex.GetType().Name + "). It was left unchanged.");
            await _alert.RaiseAsync("retention-failed:" + businessId, "The retention job could not anonymise a prospect (" + ex.GetType().Name
                + "). It was left unchanged; check the audit trail.", businessId);
        }
        catch (Exception inner)
        {
            // Recording a failure must never stop the run.
        }
    }

    private async Task StoreLastRunAsync(DateTime nowUtc, RetentionRunResult result, int disqualifiedCount)
    {
        var summary = result.IsEnforced
            ? $"{result.Anonymised} anonymised, {result.ResearchCleared} research cleared, {result.Postponed} postponed, {result.Failed} failed"
            : $"Preview: {result.Candidates} would be anonymised, {disqualifiedCount} research clears";
        await _configRepository.UpsertAsync(LastRunAtKey, nowUtc.ToString("o", CultureInfo.InvariantCulture));
        await _configRepository.UpsertAsync(LastRunSummaryKey, summary);
    }

    private Task<int> AuditAsync(int? businessId, string action, int? prospectId, string? userId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = prospectId.HasValue ? "Prospect" : AuditEntity,
            EntityId = prospectId,
            ActionType = action,
            ActedByUserId = userId,
            Detail = detail
        });

    private static string IdList(IReadOnlyList<int> ids) =>
        string.Join(", ", ids.Take(MaxIdsInAudit)) + (ids.Count > MaxIdsInAudit ? $" and {ids.Count - MaxIdsInAudit} more" : string.Empty);

    private static DateTime? ParseUtc(string? value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed.ToUniversalTime() : null;
}
