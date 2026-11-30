namespace Portal.Infrastructure.Models.Sales;

// ============================================================================
// Prospect Excel import DTOs
// The workbook's "30 Prospects" sheet has 19 columns (A1:S). Total /20 and Priority
// are IGNORED on import and recomputed from the four score dimensions. Other sheets
// (Campaign Summary, Weekly Call Tracker) are ignored.
// ============================================================================

/// <summary>One parsed prospect row from the workbook, with validation + duplicate state.</summary>
public class ProspectImportRow
{
    /// <summary>Excel row number (1-based) for error messages.</summary>
    public int RowNumber { get; set; }

    /// <summary>Workbook "ID" column (e.g. "A01"). Used for idempotent re-import.</summary>
    public string? ImportRowId { get; set; }

    public string Name { get; set; } = string.Empty;
    public string? Segment { get; set; }
    public string? Location { get; set; }
    public string? BusinessType { get; set; }
    public string? PublicContactRole { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Website { get; set; }
    public string? PublicEvidence { get; set; }
    public string? WhyFit { get; set; }
    public string? RecommendedFirstContact { get; set; }
    public string? ResearchSourceUrl { get; set; }

    public byte IcpFitScore { get; set; }
    public byte PainProbabilityScore { get; set; }
    public byte AccessibilityScore { get; set; }
    public byte LearningValueScore { get; set; }

    /// <summary>Recomputed total (0-20), never read from the workbook.</summary>
    public int Total { get; set; }
    /// <summary>Recomputed priority band (A/B/Hold).</summary>
    public string Priority { get; set; } = string.Empty;

    // --- Email outreach columns (optional; R7.2). Bodies are not sent to the browser: the
    // confirm step re-parses the file, so the client never needs them.
    public string? CorporateLegalStatus { get; set; }
    public string? EligibilityEvidenceUrl { get; set; }
    public string? OutreachSubject { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? OutreachBody { get; set; }
    public string? FollowUpSubject { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FollowUpBody { get; set; }

    /// <summary>Outreach checks for the preview (R7.7); null when the outreach analysis did not run.</summary>
    public ProspectImportOutreachCheck? Outreach { get; set; }

    /// <summary>True when this row matches an existing prospect (safe re-import will update it).</summary>
    public bool IsDuplicate { get; set; }
    public int? DuplicateOfId { get; set; }

    /// <summary>
    /// True when the row is skipped because the same recipient already exists as another prospect
    /// of the business (R7.8; email campaigns only). It is valid but not imported.
    /// </summary>
    public bool IsSkippedAsRecipientDuplicate => Outreach is { IsRecipientDuplicate: true, IsSkipped: true };

    /// <summary>Row-level validation errors. A row with errors is skipped on confirm.</summary>
    public List<string> Errors { get; set; } = new();

    public bool IsValid => Errors.Count == 0;
}

/// <summary>What the import will do for the email side of one row (R7.7 to R7.15).</summary>
public class ProspectImportOutreachCheck
{
    /// <summary>Normalised address, or null when the row has no email.</summary>
    public string? NormalizedEmail { get; set; }

    /// <summary>"Role-based" or "Named" (information only, R8.10).</summary>
    public string? AddressKind { get; set; }

    public bool IsEmailInvalid { get; set; }
    public bool IsFreeWebmail { get; set; }
    public bool IsSuppressed { get; set; }

    /// <summary>The same address already belongs to another prospect of the business, or to an earlier row of the file.</summary>
    public bool IsRecipientDuplicate { get; set; }

    /// <summary>True when the row is not imported because of <see cref="IsRecipientDuplicate"/> (email campaigns).</summary>
    public bool IsSkipped { get; set; }

    /// <summary>Another prospect of the business has a different address at the same domain (flag only, R7.9).</summary>
    public bool IsCompanyDuplicate { get; set; }

    public bool WillCreateDraft { get; set; }
    public bool WillCreateFollowUpDraft { get; set; }

    /// <summary>The subject or body contains a link or address; the draft is created but cannot be approved (R7.7, R18.8).</summary>
    public bool HasForbiddenText { get; set; }

    /// <summary>Re-import found a message that is no longer Draft with different text; it is kept (R7.13).</summary>
    public bool HasContentConflict { get; set; }

    /// <summary>Short Operator-facing explanations, in display order.</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>Preview returned before any DB write. Carried back into ConfirmImportAsync.</summary>
public class ProspectImportPreview
{
    public string FileName { get; set; } = string.Empty;
    public int ProspectCampaignId { get; set; }
    public string CampaignName { get; set; } = string.Empty;

    public int TotalRows { get; set; }
    public int ValidRows { get; set; }
    public int InvalidRows { get; set; }
    public int NewRows { get; set; }
    public int DuplicateRows { get; set; }

    public List<ProspectImportRow> Rows { get; set; } = new();

    /// <summary>File-level errors (wrong sheet, empty, too large). When set, nothing can be imported.</summary>
    public List<string> FileErrors { get; set; } = new();

    // --- Email outreach (R7) ---

    /// <summary>The file has at least one of the six outreach columns.</summary>
    public bool HasOutreachColumns { get; set; }

    /// <summary>The campaign channel is Email; only then are drafts created.</summary>
    public bool IsEmailCampaign { get; set; }

    public int DraftsToCreate { get; set; }
    public int RecipientDuplicateRows { get; set; }

    /// <summary>A campaign-level note shown above the table (for example "no drafts in a call campaign").</summary>
    public string? OutreachNotice { get; set; }
}

/// <summary>Outcome of a confirmed import.</summary>
public class ProspectImportResult
{
    public int CreatedCount { get; set; }
    public int UpdatedCount { get; set; }
    public int SkippedInvalidCount { get; set; }

    /// <summary>Rows not imported because the recipient already exists (R7.8).</summary>
    public int SkippedRecipientDuplicateCount { get; set; }

    public int DraftsCreated { get; set; }
    public int DraftsUpdated { get; set; }

    /// <summary>Messages past Draft whose new text was kept aside (R7.13).</summary>
    public int ContentConflicts { get; set; }
}
