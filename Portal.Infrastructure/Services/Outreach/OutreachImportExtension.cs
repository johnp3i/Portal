using System.Text.RegularExpressions;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models.Sales;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// The email side of the prospect import (R7, R8, R21.5), called by ProspectImportService.
/// Files without outreach columns, and call campaigns, import exactly as before; the analysis only
/// adds flags and notes. Nothing is ever queued or sent by an import (R7.14).
/// </summary>
public class OutreachImportExtension
{
    /// <summary>Header aliases of the six outreach columns (case-insensitive, R7.2).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> HeaderAliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["CorporateLegalStatus"] = new[] { "Corporate Legal Status", "Legal Status", "Corporate Status" },
        ["EligibilityEvidenceUrl"] = new[] { "Eligibility Evidence URL", "Eligibility Evidence", "Evidence URL" },
        ["OutreachSubject"] = new[] { "Outreach Subject", "Email Subject" },
        ["OutreachBody"] = new[] { "Outreach Body", "Email Body" },
        ["FollowUpSubject"] = new[] { "Follow-up Subject", "Follow up Subject", "Followup Subject" },
        ["FollowUpBody"] = new[] { "Follow-up Body", "Follow up Body", "Followup Body" }
    };

    // <br>, <br/>, <br />, <BR> ... (the Ask AI prompt asks for <br> between paragraphs in table cells).
    private static readonly Regex BreakTag = new(@"<\s*br\s*/?\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly ProspectRepository _prospectRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly ProspectEligibilityRepository _eligibilityRepository;
    private readonly SuppressionService _suppressionService;
    private readonly EligibilityService _eligibilityService;
    private readonly OutreachOptions _options;
    private readonly IOutreachGateService? _gateService;
    private readonly Dictionary<int, bool> _isEmailEnabled = new();

    public OutreachImportExtension(
        ProspectRepository prospectRepository,
        OutreachMessageRepository messageRepository,
        ProspectEligibilityRepository eligibilityRepository,
        SuppressionService suppressionService,
        EligibilityService eligibilityService,
        OutreachOptions options,
        IOutreachGateService? gateService = null)
    {
        _gateService = gateService;
        _prospectRepository = prospectRepository;
        _messageRepository = messageRepository;
        _eligibilityRepository = eligibilityRepository;
        _suppressionService = suppressionService;
        _eligibilityService = eligibilityService;
        _options = options;
    }

    /// <summary>
    /// The email gate (plan plus an enabled [outreach].[BusinessEnhancedModule] row), checked once
    /// per business for an import. Without a gate service (unit and SQL tests) email is enabled.
    /// </summary>
    private async Task<bool> IsEmailEnabledAsync(int businessId)
    {
        if (_gateService == null)
            return true;
        if (!_isEmailEnabled.TryGetValue(businessId, out var isEnabled))
            _isEmailEnabled[businessId] = isEnabled = await _gateService.IsEntitledAsync(businessId);
        return isEnabled;
    }

    /// <summary>What the import does with one sequence (initial email or follow-up) of a row.</summary>
    private enum DraftAction
    {
        /// <summary>Nothing to do: no text, invalid text, or the campaign has no follow-up.</summary>
        None,
        /// <summary>A new Draft is created.</summary>
        Create,
        /// <summary>The existing Draft gets the new text (R7.12).</summary>
        Replace,
        /// <summary>The existing message is kept as it is (same text, or cancelled earlier).</summary>
        Keep,
        /// <summary>The message is past Draft and the new text differs; the text is not applied (R7.13).</summary>
        Conflict
    }

    private sealed record DraftDecision(DraftAction Action, string? Subject, string? Body, OutreachMessage? Existing, string? Note);

    /// <summary>
    /// Body text as stored: &lt;br&gt; tags become line breaks, line endings become LF, and the text
    /// is trimmed. Null for blank input.
    /// </summary>
    public static string? NormalizeBody(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = BreakTag.Replace(value, "\n");
        text = OutreachTextRules.NormalizeLineEndings(text);
        text = string.Join('\n', text.Split('\n').Select(line => line.TrimEnd()));
        return text.Trim('\n', ' ');
    }

    /// <summary>Subject as stored: single line, trimmed. Null for blank input.</summary>
    public static string? NormalizeSubject(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return Regex.Replace(value, @"\s*[\r\n]+\s*", " ").Trim();
    }

    /// <summary>
    /// Adds the outreach checks to every valid row (R7.7 to R7.15). Runs after the in-campaign
    /// duplicate detection, so <see cref="ProspectImportRow.DuplicateOfId"/> is known.
    /// </summary>
    public async Task AnalyzeAsync(int businessId, ProspectCampaign campaign, ProspectImportPreview preview)
    {
        try
        {
            var isEmailChannel = campaign.OutreachChannel == OutreachChannel.Email;
            var isEmailEnabled = await IsEmailEnabledAsync(businessId);
            preview.IsEmailCampaign = isEmailChannel && isEmailEnabled;

            var anyText = preview.Rows.Any(r => r.OutreachSubject != null || r.OutreachBody != null);
            if (isEmailChannel && !isEmailEnabled)
                preview.OutreachNotice = "Email outreach is not enabled for this business, so no email drafts are created. The prospects are imported as usual.";
            else if (preview.HasOutreachColumns && !preview.IsEmailCampaign && anyText)
                preview.OutreachNotice = "This is a call campaign, so the email subject and body columns are not used and no email drafts are created. The prospects are imported as usual.";
            else if (preview.IsEmailCampaign && campaign.IsDryRun)
                preview.OutreachNotice = "The campaign is in dry run: drafts are created as dry-run messages and are only ever sent to the test mailboxes.";

            var freeMail = _options.GetFreeMailDomains().ToList();
            var roleParts = _options.GetRoleBasedLocalParts().ToList();
            var eligibleStatuses = _options.GetEligibleLegalStatuses();
            var seenAddresses = new Dictionary<string, int>(StringComparer.Ordinal);

            // Distinct addresses per company domain in the file, so every row of a shared domain is
            // flagged, the first one included.
            var addressesByDomainInFile = preview.Rows
                .Where(r => r.IsValid)
                .Select(r => EmailAddressHelper.Normalize(r.Email))
                .Where(e => e != null && EmailAddressHelper.IsValidFormat(e) && !EmailAddressHelper.IsFreeMailDomain(e, freeMail))
                .GroupBy(e => EmailAddressHelper.GetDomain(e)!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Distinct(StringComparer.Ordinal).Count(), StringComparer.Ordinal);

            foreach (var row in preview.Rows.Where(r => r.IsValid))
            {
                var check = new ProspectImportOutreachCheck();
                row.Outreach = check;

                var normalized = EmailAddressHelper.Normalize(row.Email);
                check.NormalizedEmail = normalized;

                if (normalized == null)
                {
                    if (preview.IsEmailCampaign)
                        check.Notes.Add("No email address: not email-eligible.");
                    continue;
                }

                if (!EmailAddressHelper.IsValidFormat(normalized))
                {
                    check.IsEmailInvalid = true;
                    check.Notes.Add("The email address is not valid: the prospect is imported but not email-eligible.");
                    continue;
                }

                check.AddressKind = EmailAddressHelper.ClassifyLocalPart(normalized, roleParts) == LocalPartKind.RoleBased
                    ? "Role-based" : "Named";
                var domain = EmailAddressHelper.GetDomain(normalized)!;

                // Recipient duplicate: same address in the file or on another prospect of the business (R7.8).
                if (seenAddresses.TryGetValue(normalized, out var firstRow))
                {
                    check.IsRecipientDuplicate = true;
                    check.Notes.Add($"Same address as row {firstRow}.");
                }
                else
                {
                    seenAddresses[normalized] = row.RowNumber;
                    var others = await _prospectRepository.FindByNormalizedEmailAsync(businessId, normalized, row.DuplicateOfId);
                    if (others.Count > 0)
                    {
                        check.IsRecipientDuplicate = true;
                        var inThisCampaign = others.Any(o => o.ProspectCampaignId == campaign.Id);
                        check.Notes.Add(inThisCampaign
                            ? "Another prospect in this campaign already has this address."
                            : "A prospect in another campaign already has this address.");
                    }
                }

                // Only a brand-new row is skipped; a row that updates its own prospect is never dropped.
                if (check.IsRecipientDuplicate && preview.IsEmailCampaign && !row.IsDuplicate)
                {
                    check.IsSkipped = true;
                    check.Notes.Add("Not imported: one prospect per recipient.");
                    continue;
                }

                // Company duplicate: a different address at the same domain (flag only, R7.9). Free
                // webmail domains are shared by unrelated people, so they never count.
                check.IsFreeWebmail = EmailAddressHelper.IsFreeMailDomain(normalized, freeMail);
                if (!check.IsFreeWebmail)
                {
                    var sameDomainInFile = addressesByDomainInFile.TryGetValue(domain, out var distinct) && distinct > 1;
                    var sameDomainStored = (await _prospectRepository.FindByEmailDomainAsync(businessId, domain, normalized))
                        .Any(p => p.ProspectId != row.DuplicateOfId);
                    if (sameDomainInFile || sameDomainStored)
                    {
                        check.IsCompanyDuplicate = true;
                        check.Notes.Add("Another contact at the same company domain: review before approving.");
                    }
                }
                else
                {
                    check.Notes.Add("Free webmail address: not email-eligible.");
                }

                check.IsSuppressed = await _suppressionService.IsSuppressedAsync(businessId, normalized);
                if (check.IsSuppressed)
                    check.Notes.Add("Suppressed address or domain: no draft is created.");

                if (preview.IsEmailCampaign)
                {
                    AddEligibilityNotes(row, check, eligibleStatuses);
                    await DecideDraftsAsync(businessId, campaign, row, check);
                }
            }

            var valid = preview.Rows.Where(r => r.IsValid).ToList();
            preview.RecipientDuplicateRows = valid.Count(r => r.IsSkippedAsRecipientDuplicate);
            preview.DraftsToCreate = valid.Sum(r => (r.Outreach?.WillCreateDraft == true ? 1 : 0) + (r.Outreach?.WillCreateFollowUpDraft == true ? 1 : 0));
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private static void AddEligibilityNotes(ProspectImportRow row, ProspectImportOutreachCheck check, IReadOnlyList<string> eligibleStatuses)
    {
        var status = row.CorporateLegalStatus?.Trim();
        if (string.IsNullOrEmpty(status))
            check.Notes.Add("Corporate legal status is empty: not email-eligible yet.");
        else if (!eligibleStatuses.Contains(status.ToLowerInvariant()))
            check.Notes.Add($"\"{status}\" is not an eligible legal status ({string.Join(", ", eligibleStatuses)}).");

        if (!string.IsNullOrWhiteSpace(row.EligibilityEvidenceUrl) && !EligibilityService.IsValidHttpUrl(row.EligibilityEvidenceUrl))
            check.Notes.Add("The eligibility evidence URL is not a valid web address and is ignored.");

        if (!EligibilityService.IsValidHttpUrl(row.ResearchSourceUrl))
            check.Notes.Add("No valid research source: the email footer needs it, so the draft cannot be approved.");
    }

    /// <summary>Preview: decides, per sequence, whether a draft is created, replaced, kept or not possible.</summary>
    private async Task DecideDraftsAsync(int businessId, ProspectCampaign campaign, ProspectImportRow row, ProspectImportOutreachCheck check)
    {
        if (!CanHaveDrafts(check))
            return;

        if (NormalizeSubject(row.OutreachSubject) == null && NormalizeBody(row.OutreachBody) == null)
        {
            check.Notes.Add("No outreach subject and body: no draft.");
            return;
        }

        var existingProspectId = row.IsDuplicate ? row.DuplicateOfId : null;
        var initial = await DecideAsync(businessId, campaign, existingProspectId, 1, row.OutreachSubject, row.OutreachBody, hasInitial: true);
        AddDecisionToCheck(initial, sequence: 1, check);

        var follow = await DecideAsync(businessId, campaign, existingProspectId, 2, row.FollowUpSubject, row.FollowUpBody,
            hasInitial: initial.Action != DraftAction.None);
        AddDecisionToCheck(follow, sequence: 2, check);
    }

    private static void AddDecisionToCheck(DraftDecision decision, byte sequence, ProspectImportOutreachCheck check)
    {
        var label = sequence == 1 ? "Email" : "Follow-up";

        if (decision.Note != null)
            check.Notes.Add(decision.Note);

        if (sequence == 1)
            check.WillCreateDraft = decision.Action == DraftAction.Create;
        else
            check.WillCreateFollowUpDraft = decision.Action == DraftAction.Create;

        if (decision.Action == DraftAction.Conflict)
            check.HasContentConflict = true;

        // Only text that is applied can block an approval.
        if (decision.Action is DraftAction.Create or DraftAction.Replace)
        {
            var forbidden = OutreachTextRules.FindForbiddenText(decision.Subject, decision.Body);
            if (forbidden.Count > 0)
            {
                check.HasForbiddenText = true;
                check.Notes.Add($"{label} contains {string.Join(", ", forbidden.Select(f => f.Kind + " \"" + f.Text + "\""))}: it cannot be approved until edited.");
            }
        }
    }

    /// <summary>Rows whose address can never receive a draft: none, invalid, skipped, suppressed or free webmail.</summary>
    private static bool CanHaveDrafts(ProspectImportOutreachCheck check) =>
        check.NormalizedEmail != null && !check.IsEmailInvalid && !check.IsSkipped && !check.IsSuppressed && !check.IsFreeWebmail;

    /// <summary>
    /// The single decision used by the preview (to explain) and by the confirm (to act), so both
    /// always agree. <paramref name="existingProspectId"/> is null for a new prospect, which has no
    /// messages yet. A follow-up is only created when the row also has a first email.
    /// </summary>
    private async Task<DraftDecision> DecideAsync(int businessId, ProspectCampaign campaign, int? existingProspectId, byte sequence,
        string? rawSubject, string? rawBody, bool hasInitial)
    {
        var label = sequence == 1 ? "Email" : "Follow-up";
        var subject = NormalizeSubject(rawSubject);
        var body = NormalizeBody(rawBody);

        if (subject == null && body == null)
            return new DraftDecision(DraftAction.None, null, null, null, null);

        if (sequence == 2 && campaign.MaxFollowUps == 0)
            return new DraftDecision(DraftAction.None, subject, body, null, "Follow-up: the campaign sends no follow-up, so no draft is created.");

        if (sequence == 2 && !hasInitial)
            return new DraftDecision(DraftAction.None, subject, body, null, "Follow-up: no draft without a first email.");

        var lengthErrors = OutreachTextRules.ValidateLengths(subject, body);
        if (lengthErrors.Count > 0)
            return new DraftDecision(DraftAction.None, subject, body, null, $"{label}: no draft. " + string.Join(" ", lengthErrors));

        // Re-import of an existing prospect: apply R7.11 to R7.13 to its existing message.
        if (existingProspectId.HasValue)
        {
            var existing = await _messageRepository.GetLatestByDispatchKeyAsync(businessId, campaign.Id, existingProspectId.Value, sequence, campaign.IsDryRun);
            if (existing != null && existing.Status != OutreachMessageStatus.Cancelled)
            {
                var same = OutreachTextRules.ComputeContentHash(existing.Subject, existing.Body)
                           == OutreachTextRules.ComputeContentHash(subject!, body!);
                if (same)
                    return new DraftDecision(DraftAction.Keep, subject, body, existing, null);

                return existing.Status == OutreachMessageStatus.Draft
                    ? new DraftDecision(DraftAction.Replace, subject, body, existing, $"{label}: the draft text will be replaced.")
                    : new DraftDecision(DraftAction.Conflict, subject, body, existing, $"{label} is already {existing.Status}: the new text is not applied.");
            }

            if (existing != null && !campaign.IsDryRun)
            {
                // A cancelled real message keeps its Dispatch_Key (one message per prospect, campaign
                // and sequence), so the import cannot create another one.
                return new DraftDecision(DraftAction.Keep, subject, body, existing,
                    $"{label} was cancelled earlier in this campaign: no new draft is created.");
            }
        }

        return new DraftDecision(DraftAction.Create, subject, body, null, null);
    }

    // ------------------------------------------------------------------ confirm

    /// <summary>
    /// Confirm side of the import for one saved row (R7.10 to R7.13, R8.6), called inside the import
    /// transaction right after the prospect was inserted or updated. Creates or replaces Draft
    /// messages, stores the eligibility fields, and on an address change clears the verification
    /// and points the Draft messages at the new address. Nothing is approved, queued or sent.
    /// </summary>
    /// <param name="previousNormalizedEmail">The prospect's normalised address before this import; null for a new prospect.</param>
    public async Task ApplyAsync(int businessId, ProspectCampaign campaign, ProspectImportRow row, int prospectId,
        bool isExistingProspect, string? previousNormalizedEmail, ProspectImportResult result)
    {
        try
        {
            var newEmail = EmailAddressHelper.Normalize(row.Email);

            // R8.6: a verification is only valid for the address that was verified. This holds in
            // every campaign, because the verification belongs to the prospect.
            if (isExistingProspect && previousNormalizedEmail != null
                && !string.Equals(previousNormalizedEmail, newEmail, StringComparison.Ordinal))
            {
                await _eligibilityService.ClearVerificationAsync(businessId, prospectId);
                if (newEmail != null && EmailAddressHelper.IsValidFormat(newEmail))
                    await _messageRepository.UpdateDraftRecipientsForProspectAsync(businessId, prospectId, newEmail);
            }

            // Call campaigns import exactly as before.
            // A business without an enabled grant (or plan) gets no email data either (R1.4).
            var check = row.Outreach;
            if (campaign.OutreachChannel != OutreachChannel.Email || check == null || !await IsEmailEnabledAsync(businessId))
                return;

            await SaveEligibilityFieldsAsync(businessId, prospectId, isExistingProspect, row);

            if (!CanHaveDrafts(check))
                return;

            var existingProspectId = isExistingProspect ? prospectId : (int?)null;
            var initial = await DecideAsync(businessId, campaign, existingProspectId, 1, row.OutreachSubject, row.OutreachBody, hasInitial: true);
            await ApplyDecisionAsync(businessId, campaign, prospectId, check.NormalizedEmail!, 1, initial, result);

            var follow = await DecideAsync(businessId, campaign, existingProspectId, 2, row.FollowUpSubject, row.FollowUpBody,
                hasInitial: initial.Action != DraftAction.None);
            await ApplyDecisionAsync(businessId, campaign, prospectId, check.NormalizedEmail!, 2, follow, result);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    private async Task ApplyDecisionAsync(int businessId, ProspectCampaign campaign, int prospectId, string recipient,
        byte sequence, DraftDecision decision, ProspectImportResult result)
    {
        switch (decision.Action)
        {
            case DraftAction.Create:
                try
                {
                    await _messageRepository.InsertAsync(new OutreachMessage
                    {
                        BusinessId = businessId,
                        ProspectCampaignId = campaign.Id,
                        ProspectId = prospectId,
                        MessageSequence = sequence,
                        SenderAccountId = campaign.SenderAccountId,
                        OutreachProfileId = campaign.OutreachProfileId,
                        IsDryRun = campaign.IsDryRun,
                        RecipientAddress = recipient,
                        Subject = decision.Subject!,
                        Body = decision.Body!,
                        IsManuallyEdited = false,
                        OptOutToken = OptOutTokenGenerator.NewToken(),
                        // The follow-up due date is set when the first email is accepted (R12).
                        FollowUpReviewState = sequence == 2 ? FollowUpReviewState.NotDue : null
                    });
                    result.DraftsCreated++;
                }
                catch (DuplicateDispatchKeyException ex)
                {
                    // Another request created the real message for this Dispatch_Key between the
                    // decision and the insert; one message per key is kept (R13.6). A unique-index
                    // violation aborts only the statement, so the import transaction stays usable.
                }
                break;

            case DraftAction.Replace:
                if (await _messageRepository.ReplaceDraftContentFromImportAsync(decision.Existing!.Id, businessId, decision.Subject!, decision.Body!))
                    result.DraftsUpdated++;
                else
                    result.ContentConflicts++; // left Draft between the decision and the update
                break;

            case DraftAction.Conflict:
                result.ContentConflicts++;
                break;
        }
    }

    /// <summary>
    /// Stores the legal status and evidence URL of the row (R7.10). A blank cell, a missing column or
    /// an invalid evidence URL keeps the stored value, so a re-import never erases what an Operator
    /// entered. A changed legal status clears the verification (R8.6, in EligibilityService).
    /// </summary>
    private async Task SaveEligibilityFieldsAsync(int businessId, int prospectId, bool isExistingProspect, ProspectImportRow row)
    {
        var current = isExistingProspect ? await _eligibilityRepository.GetByProspectAsync(businessId, prospectId) : null;

        var rowStatus = string.IsNullOrWhiteSpace(row.CorporateLegalStatus) ? null : row.CorporateLegalStatus.Trim();
        var rowEvidence = EligibilityService.IsValidHttpUrl(row.EligibilityEvidenceUrl) ? row.EligibilityEvidenceUrl!.Trim() : null;

        var status = rowStatus ?? current?.CorporateLegalStatus;
        var evidence = rowEvidence ?? current?.EligibilityEvidenceUrl;
        if (status == null && evidence == null)
            return;

        if (current != null
            && string.Equals(current.CorporateLegalStatus, status, StringComparison.Ordinal)
            && string.Equals(current.EligibilityEvidenceUrl, evidence, StringComparison.Ordinal))
            return;

        var saved = await _eligibilityService.SaveEligibilityFieldsAsync(businessId, prospectId, status, evidence);
        if (!saved.Success)
            throw new InvalidOperationException("Eligibility fields could not be saved: " + saved.Message);
    }
}
