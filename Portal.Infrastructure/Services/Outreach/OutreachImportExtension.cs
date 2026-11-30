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
    private readonly SuppressionService _suppressionService;
    private readonly OutreachOptions _options;

    public OutreachImportExtension(
        ProspectRepository prospectRepository,
        OutreachMessageRepository messageRepository,
        SuppressionService suppressionService,
        OutreachOptions options)
    {
        _prospectRepository = prospectRepository;
        _messageRepository = messageRepository;
        _suppressionService = suppressionService;
        _options = options;
    }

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
            preview.IsEmailCampaign = campaign.OutreachChannel == OutreachChannel.Email;

            var anyText = preview.Rows.Any(r => r.OutreachSubject != null || r.OutreachBody != null);
            if (preview.HasOutreachColumns && !preview.IsEmailCampaign && anyText)
                preview.OutreachNotice = "This is a call campaign: email drafts are not created. Set the campaign channel to Email first if you want drafts.";
            else if (preview.IsEmailCampaign && campaign.IsDryRun)
                preview.OutreachNotice = "The campaign is in dry run: drafts are created as dry-run messages and are only ever sent to the test mailboxes.";

            var freeMail = _options.GetFreeMailDomains().ToList();
            var roleParts = _options.GetRoleBasedLocalParts().ToList();
            var eligibleStatuses = _options.GetEligibleLegalStatuses();
            var seenAddresses = new Dictionary<string, int>(StringComparer.Ordinal);
            var seenDomains = new Dictionary<string, string>(StringComparer.Ordinal);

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
                    var sameDomainInFile = seenDomains.TryGetValue(domain, out var otherAddress) && otherAddress != normalized;
                    seenDomains.TryAdd(domain, normalized);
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

    /// <summary>Decides, per sequence, whether a draft is created, replaced, kept or not possible.</summary>
    private async Task DecideDraftsAsync(int businessId, ProspectCampaign campaign, ProspectImportRow row, ProspectImportOutreachCheck check)
    {
        if (check.IsSuppressed || check.IsFreeWebmail)
            return;

        var subject = NormalizeSubject(row.OutreachSubject);
        var body = NormalizeBody(row.OutreachBody);
        if (subject == null && body == null)
        {
            check.Notes.Add("No outreach subject and body: no draft.");
            return;
        }

        var initial = await DecideOneAsync(businessId, campaign, row, sequence: 1, subject, body, check);
        check.WillCreateDraft = initial;

        var followSubject = NormalizeSubject(row.FollowUpSubject);
        var followBody = NormalizeBody(row.FollowUpBody);
        if (followSubject != null || followBody != null)
            check.WillCreateFollowUpDraft = await DecideOneAsync(businessId, campaign, row, sequence: 2, followSubject, followBody, check);
    }

    /// <summary>True when a new draft will be created for the sequence.</summary>
    private async Task<bool> DecideOneAsync(int businessId, ProspectCampaign campaign, ProspectImportRow row, byte sequence,
        string? subject, string? body, ProspectImportOutreachCheck check)
    {
        var label = sequence == 1 ? "Email" : "Follow-up";

        var lengthErrors = OutreachTextRules.ValidateLengths(subject, body);
        if (lengthErrors.Count > 0)
        {
            check.Notes.Add($"{label}: no draft. " + string.Join(" ", lengthErrors));
            return false;
        }

        var forbidden = OutreachTextRules.FindForbiddenText(subject, body);
        if (forbidden.Count > 0)
        {
            check.HasForbiddenText = true;
            check.Notes.Add($"{label} contains {string.Join(", ", forbidden.Select(f => f.Kind + " \"" + f.Text + "\""))}: it cannot be approved until edited.");
        }

        // Re-import of an existing prospect: apply R7.11 to R7.13 to its existing message.
        if (row.IsDuplicate && row.DuplicateOfId.HasValue)
        {
            var existing = await _messageRepository.GetLatestByDispatchKeyAsync(businessId, campaign.Id, row.DuplicateOfId.Value, sequence, campaign.IsDryRun);
            if (existing != null && existing.Status != OutreachMessageStatus.Cancelled)
            {
                var same = OutreachTextRules.ComputeContentHash(existing.Subject, existing.Body)
                           == OutreachTextRules.ComputeContentHash(subject!, body!);
                if (existing.Status == OutreachMessageStatus.Draft)
                {
                    if (!same)
                        check.Notes.Add($"{label}: the draft text will be replaced.");
                    return false;
                }

                if (!same)
                {
                    check.HasContentConflict = true;
                    check.Notes.Add($"{label} is already {existing.Status}: the new text is not applied.");
                }
                return false;
            }

            if (existing != null && !campaign.IsDryRun)
            {
                // A cancelled real message keeps its Dispatch_Key (one message per prospect, campaign
                // and sequence), so the import cannot create another one.
                check.Notes.Add($"{label} was cancelled earlier in this campaign: no new draft is created.");
                return false;
            }
        }

        return true;
    }
}
