# Design Document: Cold Email Outreach Pilot

## Overview

This design adds a controlled, low-volume B2B cold email channel to the Prospecting (Sales) module. It follows the approved requirements in `requirements.md` (36 requirements) and the founder decisions recorded there.

The design is deliberately small:

- New `[outreach]` schema with its own tables, repositories, services, one hosted dispatcher and one MailKit sender. Nothing in the existing notification stack (`EmailSender`, `NotificationDispatcherBackgroundService`, `NotificationOutbox`) is reused for sending outreach mail. Internal mail to staff (admin alerts, review digests) may use the existing `IEmailSender`, because it never goes to a prospect.
- Existing infrastructure is reused where it fits: `ProspectCampaign`, `Prospect`, `ProspectActivity`, `ProspectImportService` and `ExcelParser.ParseProspects`, the Digital Assistants area (`AssistantType`, `BusinessAssistantSetting`, activity log), `IPlanCheckService`, `NotificationAdminAlertService` pattern, `PortalModules`, `[ModuleAccess]`, ASP.NET Core Data Protection (key ring stays on disk, unchanged).
- No tracking, no AI calls. Automated tests cover the crucial operations only (see "Testing strategy"). Phases A to C read no mailbox; phase D adds a read-only reply and bounce reader (flow 12). Acceptance is by Dry_Run and the manual scenarios in "Verification approach".
- The research agent (an external AI tool) writes the final subject and body per prospect in the import file. There are no templates or merge fields. The Portal appends the product link, the Sender_Account Signature and a deterministic legal footer, so mandatory disclosures never depend on the AI.
- 3 Inventors Limited is the sender and data controller; Chaplin Pro is the product promoted. Real sending to a Market needs an Approved Compliance_Policy (requirement 32). Until the legal gates are resolved only Dry_Run to internal addresses is possible.
- Approval is manual by default (Review_Queue). Auto_Approve is an opt-in per campaign, unlocked only after 30 messages have been approved manually in the business.

### Delivery phases

The founder agreed to split the work into what is needed to send safely and what can follow. Tasks will be grouped the same way.

| Phase | Content | Requirements |
|-------|---------|--------------|
| A. Safe sending path | Gating, sender accounts, profile, campaign email config, import columns, eligibility, drafts and approval, dispatcher, quotas, SMTP handling, message format and headers, opt-out page, suppression, dry-run, go-live checklist, kill switches, assistant card and limits, UI standards, Ask AI prompt | 1-21, 22 (manual outcome recording), 23-25, 28-33, 9 |
| (A1) First dry-run email | Ask AI prompt first, then everything needed to send one approved email as a dry run to the founder's own mailboxes | subset of A |
| (A2) Ready for the first real batch | Go-live and policy pages, review queue, manual outcomes, kill switches and limits, delivery problems and suppression pages | rest of A |
| (A3) After 30 manual approvals | Auto_Approve, Retry all eligible, failure rules admin screen | 5.20 to 5.22, 11.11 to 11.15, 33.10, 33.14 |
| B. Learning loop | Follow-up review and dispatch, reporting, attribution, regional Evaluation_Groups (manual outcome recording itself is in phase A, because hard bounce and opt-out by reply are needed from the first send) | 22 (follow-up parts), 27 |
| C. Data protection tooling | Retention job, subject access tool (find, export, erase, object) | 26 |
| D. Inbox reader | Reply mailbox per sender (none, same as the sender, separate), IMAP reader, reply detection, auto-recorded outcomes for obvious error cases, review list, reviewers, notifications and escalation | 34 |

Phase C is needed within the retention period, not before the first send. Until then data subject requests are handled by a documented manual procedure that uses the same suppression table.

## Architecture

```mermaid
flowchart LR
    subgraph Web["Portal.Web"]
        C1[OutreachController<br/>operator pages + Ajax]
        C2[OutreachAssistantController<br/>assistant card + limits]
        C3[OptOutController<br/>public /o/token]
        C4[OutreachAdminController<br/>Super_Admin, admin area]
        BG1[OutreachDispatcherBackgroundService]
        BG2[OutreachRetentionBackgroundService<br/>phase C]
        BG3[OutreachInboxReaderBackgroundService<br/>phase D]
        S1[OutreachMailSender<br/>MimeKit + MailKit]
    end
    subgraph Infra["Portal.Infrastructure"]
        SV[Outreach services]
        RP[Outreach repositories<br/>raw SQL, SqlParameter]
    end
    DB[(Portal DB<br/>[outreach] + [sales] + [notification])]
    SMTP[(MailEnable SMTP<br/>founder mailbox)]
    IMAP[(MailEnable IMAP<br/>reply mailbox, phase D)]

    C1 --> SV
    C2 --> SV
    C3 --> SV
    C4 --> SV
    BG1 --> SV
    BG1 --> S1
    BG2 --> SV
    SV --> RP --> DB
    S1 --> SMTP
    BG3 --> SV
    BG3 --> IMAP
```

Layering follows the project rule: Controller to Service to Repository. All SQL lives in repositories, uses `SqlParameter` with `?? (object)DBNull.Value`, full table names without aliases, `catch (Exception ex)` with `throw;`. Ajax actions are named `AxGet...` and `AxPost...`.

Project placement:

- `Portal.Infrastructure/Entities/Outreach/` entities, `Repositories/Outreach/` repositories, `Services/Outreach/` services (no SMTP, no HTTP).
- `Portal.Web/Services/Outreach/` `OutreachMailSender` and message builder (MailKit lives in `Portal.Web`), `Portal.Web/BackgroundServices/` the hosted services, `Portal.Web/Controllers/` controllers, `Portal.Web/Views/Outreach/` views, `wwwroot/js/outreach-*.js` page scripts.
- Entities are registered in `PortalDbContext` (DbSet plus `OnModelCreating`, no query filters, same as `BusinessAssistantSetting`) so `GenericStoredProcedureRepository<T>` can materialise raw SQL. Workers run without a tenant, so every repository method takes an explicit `businessId` and filters on it.

### Access gating (Requirement 1, 10.10, 29.13)

`OutreachAccessAttribute` (an `IAsyncAuthorizationFilter`) is applied together with `[ModuleAccess(PortalModules.Sales)]` to every operator controller. It calls `IOutreachGateService.IsEntitledAsync(businessId)` which returns true only when both pass:

1. Plan_Gate: `IPlanCheckService.IsModuleInPlanAsync(businessId, PortalModules.ColdOutreach)` (tenant-less overload, also used by workers).
2. Business_Grant: an enabled row in `[outreach].[BusinessEnhancedModule]` for `(BusinessId, 'cold_outreach')`.

A failed gate returns a "module not available for this business" page, or `{ success = false, message }` for `Ax*` actions. Business_Grants are records in `[outreach].[BusinessEnhancedModule]` that the founder maintains directly in the database (R1.8): the Portal has no page, endpoint or code path that writes them, and no code names a particular business. `IOutreachGateService` is read-only. The tier still decides the module (Plan_Gate); the row decides the email side. The gate covers every email-related surface (R1.12): the gated `OutreachController`, the prospect email section, the Campaigns page email links, the Cold Outreach assistant card and actions, the email part of the import (`OutreachImportExtension` creates no drafts or eligibility fields for a business that fails the gate), the Email log and its menu entry, and the dispatcher. The entitlement result used by the menu is cached per business for 60 seconds; the gate on every request and in the dispatcher is never cached. `PortalModules.ColdOutreach = "cold_outreach"` is added to the constants and to `All`.

`OptOutController` is `[AllowAnonymous]` and is not gated by plan or grant, so a recipient can always opt out even if the module is later disabled.

## Data model

All new tables are in `[outreach]`, have `CreatedAtUtc DATETIME NOT NULL DEFAULT GETUTCDATE()`, BIT columns prefixed `Is`/`Has`, and foreign key columns named `<ReferencedTable>Id`. Coded columns are `TINYINT` with a C# enum and, from migration 238, a static reference table with a foreign key; the column is named `<ReferenceTable>Id` (for example `OutreachMessage.OutreachMessageStatusTypeId` referencing `[outreach].[OutreachMessageStatusType]`, `ProspectCampaign.OutreachChannelTypeId` referencing `[sales].[OutreachChannelType]`). The tables below still use the short names (Status, KeyType and so on) for readability; the C# properties keep those short names and are mapped to the database names.

New schema suggestion applied: `[outreach]` (new business module).

### Changes to existing tables (migration 236)

`[sales].[ProspectCampaign]` new columns:

| Column | Notes |
|--------|-------|
| `OutreachChannel TINYINT NOT NULL DEFAULT 1` | 1 Call, 2 Email. Existing rows become Call (R5.3). |
| `SenderAccountId INT NULL` | FK `[outreach].[SenderAccount]`. Required for Email campaigns. |
| `OutreachProfileId INT NULL` | FK `[outreach].[OutreachProfile]`. |
| `MarketCode CHAR(2) NULL` | UK, US, FR. **New column on purpose.** The existing `Market` column is free text (for example a country name) and is left untouched. |
| `RegionLabel NVARCHAR(100) NULL` | Optional region label for evaluation (R5.1, R27). |
| `MaxFollowUps TINYINT NOT NULL DEFAULT 1` | Fixed at 1 in code and validation. |
| `IsDryRun BIT NOT NULL DEFAULT 0` | |
| `IsOutreachPaused BIT NOT NULL DEFAULT 0` | Kill switch for the campaign. The existing `Status` values 1 to 3 are not changed. |
| `IsAutoApprove BIT NOT NULL DEFAULT 0` | Auto_Approve. Can be set only after 30 messages were approved manually in the business (R5.21). |
| `ActivatedByUserId NVARCHAR(450) NULL`, `ActivatedAtUtc DATETIME NULL` | R5.16. |

`[sales].[Prospect]`: one new column `NormalizedEmail NVARCHAR(320) NULL` with a non-unique index `(BusinessId, NormalizedEmail)`, back-filled once from `Email` (trimmed, lower-cased). All other outreach prospect data lives in `[outreach].[ProspectEligibility]` so the shared table stays almost untouched.

### New tables

All tables below are created by migration 235, except: `ProspectAttribution`, `CampaignNote`, `EvaluationGroup` and `EvaluationGroupCampaign` (239, phase B), and `ReplyMailbox`, `InboundMessage` and `OutcomeReviewer` (240, phase D). The review columns of `OutcomeRecord` exist from 235; its foreign key to `InboundMessage` is added by 240.

| Table | Purpose and key columns |
|-------|-------------------------|
| `BusinessEnhancedModule` | Business_Grant. `BusinessId, ModuleKey, IsEnabled, IsPlatformSmtpAllowed, GrantedByUserId, GrantedAtUtc, TermsAcceptedAtUtc, TermsAcceptedByUserId`. Unique `(BusinessId, ModuleKey)`. |
| `SenderAccount` | `BusinessId, Host, Port, SecurityMode (1 SslOnConnect, 2 StartTls), Username, PasswordCipher, FromAddress, DisplayName, ReplyToAddress, DailyCap, SendDaysMask (bitmask Mon..Sun), SendWindowStartLocal TIME, SendWindowEndLocal TIME, TimeZoneId, Status (1 PendingApproval, 2 Active, 3 Paused, 4 Failing), PauseReason, StatusDetail, ConsecutiveFailureCount, LastTestResult, LastTestAtUtc, IsLastTestPassed (migration 241; cleared with the test time on any connection change, required for approval, R2.19), ApprovedByUserId, ApprovedAtUtc, Signature (plain text, up to 500), NextSendAtUtc, LeaseOwner, LeaseExpiresAtUtc`. The sender domain is derived from `FromAddress` (a setting, never a constant, R25.9). |
| `OutreachProfile` | `BusinessId, ProfileName, PlatformName (product promoted), LegalEntityName (sender and controller), RegistrationJurisdiction, RegisteredOfficeAddress, PrivacyNoticeUrl (Business Prospecting Privacy Notice), ContactEmail, ProductUrl, OptOutWording, OptOutBaseUrl (nullable override of the configured base URL)`. No registration number column; it is read from `[portal].[BusinessProfile].CompanyRegistrationNumber` at render time. |
| `CompliancePolicy` | Requirement 32. `BusinessId, MarketCode, VersionNumber, Status (1 Draft, 2 Approved, 3 Suspended, 4 Superseded), ApprovedByUserId, ApprovedAtUtc, DocumentRefs (up to 1000), Note`. Filtered unique index on `(BusinessId, MarketCode) WHERE Status = 2` (one Approved version). Seed creates a Draft UK policy only; nothing approves a policy automatically. |
| `SendAttempt` | Requirement 33. One row per attempt: `OutreachMessageId, AttemptNumber, AttemptedAtUtc, Step (1 Connect, 2 Authenticate, 3 Sender, 4 Recipient, 5 Data, 6 Accepted), SmtpReplyCode NULL, EnhancedStatusCode NULL (varchar 10), ResponseText (redacted, max 500), DeliveryFailureRuleId NULL, IsUnclassified, Decision (1 Accepted, 2 RetryScheduled, 3 Failed, 4 Unknown)`. Index `(OutreachMessageId, AttemptNumber)`. Append-only. |
| `DeliveryFailureRule` | Requirement 33. `ReasonName, EnhancedStatusCode NULL, SmtpReplyCode NULL, ResponseTextPattern NULL (max 200), FailureClass (1 PermanentRecipient, 2 PermanentPolicy, 3 Temporary, 4 Authentication), RetryCount, InitialBackoffSeconds, Action (0 None, 1 SuppressAddress, 2 PauseSender), IsHardBounce, Priority, IsActive`. Check constraint: `RetryCount = 0` when class is 1 or 2. Seeded with the rules of R33.11; edited only by Super_Admin; every change audited in `AuditEntry`. |
| `CampaignLimit` | Campaign_Limits. `BusinessId, ProspectCampaignId (unique), EmailDailyLimit, FollowUpDelayBusinessDays, UpdatedByUserId, UpdatedAtUtc`. |
| `CampaignTestMailbox` | Dry-run recipients. `ProspectCampaignId, EmailAddress`, 1 to 5 per campaign. |
| `ReadinessItem` | Recorded go-live items (R24). `ScopeType (1 Sender, 2 Campaign), SenderAccountId NULL, ProspectCampaignId NULL, ItemKey (1 MailAuthentication, 2 OptOutTested, 3 DryRunPassed, 101 DkimHeaderVerification), IsCompleted, CompletedByUserId, CompletedAtUtc, Note, ClearedByUserId, ClearedAtUtc, ClearReason`. Keys 1, 2 and 101 are recorded per sender, key 3 per campaign. Unique `(ScopeType, SenderAccountId, ProspectCampaignId, ItemKey)`. Go-live item 1 (policy Approved) is computed from `CompliancePolicy` and never stored. Key 101 is non-gating. |
| `ProspectEligibility` | One row per prospect: `ProspectId (unique), CorporateLegalStatus, EligibilityEvidenceUrl, IsEmailVerified, VerifiedByUserId, VerifiedAtUtc, VerifiedPageUrl, IsRetentionHold, DomainOverrideReason, DomainOverrideByUserId, DomainOverrideAtUtc`. |
| `OutreachMessage` | See below. |
| `SenderDailyQuota` | `SenderAccountId, LocalDate, UsedCount`. Unique `(SenderAccountId, LocalDate)`. |
| `CampaignDailyQuota` | `ProspectCampaignId, LocalDate, UsedCount`. Unique `(ProspectCampaignId, LocalDate)`. |
| `Suppression` | `BusinessId, KeyType (1 Address, 2 Domain), KeyValue, Reason, Source (OptOutPage, Reply, HardBounce, Objection, Manual), OutcomeRecordId NULL (set when an outcome created the entry, so rejecting an automatic outcome removes only its own entry and never one that existed before), CreatedByUserId, CreatedAtUtc`. Unique `(BusinessId, KeyType, KeyValue)`. |
| `OutcomeRecord` | `BusinessId, ProspectId, ProspectCampaignId, OutreachMessageId, OutcomeType, DeliveryFailureRuleId NULL (the selected reason for a hard bounce, R33.16), Note, RecordedByUserId NULL (NULL for the Inbox_Reader), RecordedAtUtc, IsAutoRecorded, ReviewStatus (0 NotRequired, 1 Pending, 2 Confirmed, 3 Rejected), ReviewedByUserId, ReviewedAtUtc, ReviewReason, InboundMessageId NULL, LastReminderAtUtc`. |
| `ReplyMailbox` | Phase D, one per Sender_Account. `SenderAccountId (unique), Mode (0 None, 1 SameAsSender, 2 Separate), ImapHost, ImapPort, SecurityMode, Username NULL (Separate only), PasswordCipher NULL (Separate only), ReplyAddress NULL, IsBounceAddress, FolderName (default INBOX), Status (1 PendingApproval, 2 Approved, 3 Failing), ApprovedByUserId, ApprovedAtUtc, LastReadAtUtc, LastTestResult, LastTestAtUtc, ConsecutiveFailureCount, LastError`. For Same as the sender, the username and password come from the sender account, so there is a single stored secret. |
| `InboundMessage` | Phase D processed log, no bodies. `ReplyMailboxId, FolderName, UidValidity, Uid, InboundMessageIdHeader, ReceivedAtUtc, FromAddress, Classification (1 Reply, 2 FailedDsn, 3 DelayedDsn, 4 AutoReply, 5 Unmatched), MatchKind (0 None, 1 MessageId, 2 AddressOrDomain), OutreachMessageId NULL, OutcomeRecordId NULL, Evidence (status code, header name, max 200)`. Unique `(ReplyMailboxId, FolderName, UidValidity, Uid)` and unique `(ReplyMailboxId, InboundMessageIdHeader)`. |
| `OutcomeReviewer` | Phase D. `BusinessId, UserId, AddedByUserId`. Unique `(BusinessId, UserId)`. Notification addresses reuse `BusinessAssistantSetting.RecipientOverride` and `IsRecipientOwnerIncluded` of the Cold Outreach assistant row. |
| `ProspectAttribution` | `BusinessId, ProspectId (unique), TrialRegistrations, ActivatedTrials, PaidSubscriptions` (all nullable, NULL means Unknown), `Note, RecordedByUserId, RecordedAtUtc`. |
| `CampaignNote` | `ProspectCampaignId, Category, NoteText, CreatedByUserId`. |
| `EvaluationGroup`, `EvaluationGroupCampaign` | `EvaluationGroup(BusinessId, Name unique per business, MarketCode, RegionLabel, CreatedByUserId)`. `EvaluationGroupCampaign(EvaluationGroupId, ProspectCampaignId, IsIncluded, ExclusionNote)`. |
| `AuditEntry` | Append-only. `BusinessId, EntityType, EntityId, ActionType, ActedByUserId, ContentHash, Detail, CreatedAtUtc`. Used for approvals and revocations, grants, go-live changes, suppression removal, erasure, limit changes, exports. The repository exposes insert and select only; there is no update or delete method. |

### OutreachMessage

One row per message per prospect. The initial message has `MessageSequence = 1`, the follow-up `2`.

Key columns:

- Identity and scope: `BusinessId, ProspectCampaignId, ProspectId, MessageSequence, SenderAccountId, OutreachProfileId, IsDryRun`.
- Content: `RecipientAddress` (normalised snapshot), `Subject`, `Body` (final text from the import or the Operator, no merge fields), `IsManuallyEdited`, `ApprovedContentHash`, `ApprovedByUserId`, `ApprovedAtUtc`, `ApprovalKind` (1 Manual, 2 Auto), `ApprovedPolicyVersion`, `FailedConditions` (why a Draft was not auto-approved).
- Lifecycle: `Status` (1 Draft, 2 Approved, 3 Queued, 4 Sending, 5 Accepted, 6 Failed, 7 Unknown, 8 Cancelled), `StatusReason` (failed condition names, cancel reason), `QueuedAtUtc`, `NextAttemptAtUtc`, `AttemptCount`, `SendingStartedAtUtc`, `AcceptedAtUtc`.
- Delivery record: `MessageIdHeader`, `SmtpResponseText` (max 500, redacted; the last response, the full history is in `SendAttempt`), `LastDeliveryFailureRuleId`, `LocalSendDate`, `HasQuotaReserved`.
- Opt-out: `OptOutToken` (unique, random).
- Activity link: `ProspectActivityId NULL`. The `ProspectActivity` of type 3 (Email) written after Accepted is inserted only while this column is NULL and the column is set in the same transaction, which makes the write idempotent without changing `[sales].[ProspectActivity]` (R12.2, R12.6).
- Phase D (added by migration 240): `IsReplyReceived`, `ReplyReceivedAtUtc`, `HasDeliveryEvidence` (R34.15, R34.25).
- Follow-up (sequence 2 only): `FollowUpReviewState` (1 NotDue, 2 DueForReview, 3 ReviewApproved), `FollowUpDueDate`, `FollowUpReviewedByUserId`, `FollowUpReviewedAtUtc`, `FollowUpApprovalExpiresAtUtc`.
- Reconciliation: `UnknownResolution` (1 ConfirmedSent, 2 ConfirmedNotSent), `ResolvedByUserId`, `ResolvedAtUtc`.
- Concurrency: `RowVersion ROWVERSION` for the "edited between load and save" check (R30.3).

Dispatch_Key uniqueness (R13.6): a unique filtered index on `(BusinessId, ProspectCampaignId, ProspectId, MessageSequence) WHERE IsDryRun = 0`. Dry-run rows are excluded from the index, so they never block the real message (R23.10). A duplicate insert raises SQL error 2601/2627 which the repository maps to a typed `DuplicateDispatchKeyException`.

Supporting indexes: `(SenderAccountId, Status, NextAttemptAtUtc)` for the dispatcher pick, `(BusinessId, RecipientAddress)` for suppression cascades, `(ProspectId)`.

```mermaid
stateDiagram-v2
    [*] --> Draft
    Draft --> Approved: Operator approves (eligible, hash stored)
    Approved --> Draft: edit / revoke / dependency change
    Approved --> Queued: dispatcher promotes (campaign, sender, checklist, assistant OK)
    Queued --> Draft: edit / revoke / content changed or footer element missing at send (R15.9)
    Queued --> Queued: temporary hold, re-checked after 5 min or next local midnight
    Queued --> Cancelled: kill switch, suppression, gate lost, permanent check failure
    Queued --> Sending: atomic claim + quota in one transaction
    Sending --> Accepted: SMTP accepted
    Sending --> Failed: definite rejection / retries exhausted
    Sending --> Unknown: ambiguous result or restart
    Sending --> Queued: transient failure before data (backoff)
    Unknown --> Accepted: Operator resolves "confirmed sent"
    Unknown --> Failed: Operator resolves "confirmed not sent"
    Failed --> Queued: Operator Retry (Temporary rule, R33.13)
    Failed --> Draft: Operator Re-send or Correct address (new approval)
    Draft --> Cancelled
    Approved --> Cancelled
```

Accepted, Failed, Unknown and Cancelled never go back to Draft, Approved, Queued or Sending through normal flows. Every repository `UPDATE` includes the expected current status in its `WHERE` clause, which enforces R12.11. The only moves out of these states are: Unknown to Accepted or Failed through the Operator's reconciliation, and an explicit Operator action "Re-send" on a Failed message (including one resolved as "confirmed not sent"). That action is a dedicated repository method that resets the same row to Draft, keeps its Dispatch_Key and `AttemptCount`, clears the approval, and writes an audit entry. It needs a fresh approval before anything can be sent, so the unique Dispatch_Key still guarantees one logical message per prospect, campaign and sequence. A second explicit action is Retry (R33.13): a Failed message whose matched rule is Temporary, or that was resolved as "confirmed not sent", goes back to Queued, keeping its approval, only when the approval is still valid, the prospect is eligible and unsuppressed and the policy is Approved. Permanent failures have no Retry; the Operator corrects the address, which clears verification and needs a new approval.

## Components

### Configuration: `OutreachOptions`

Bound from the `OutreachOptions` section, validated at startup. A missing required key logs the key name and keeps the dispatcher disabled until restart (R30.5).

| Key | Default | Meaning |
|-----|---------|---------|
| `EnableDispatcher` | false | Master switch. |
| `PollIntervalSeconds` | 30 | Dispatcher cycle. |
| `MaxParallelAccounts` | 3 (1-50) | R13.3. |
| `MaxDailyCap` | 10 | Platform ceiling for Daily_Cap and campaign EmailDailyLimit. |
| `MaxActiveAccountsPerBusiness` | 3 | R2.12. |
| `MaxFollowUpDelayBusinessDays` | 30 | R5.5. |
| `MinSpacingSeconds` / `MaxSpacingSeconds` | 120 / 420 | R14.7. Validated: 1 <= min <= max. |
| `MaxSmtpAttempts` | 3 (1-5) | R16.4. |
| `FailureThreshold` | 3 | R17.4. |
| `UncontactedRetentionDays` / `ContactedRetentionDays` | 180 / 365 (1-3650) | R26.1. |
| `FreeMailDomains` / `RoleBasedLocalParts` | gmail.com, outlook.com, yahoo.com, hotmail.com... / info, sales, hello, contact, enquiries, office, admin, team | R8.9, R8.10. |
| `EligibleLegalStatuses` | limited company, LLP (PLC only after legal confirmation) | R8.2. |
| `OptOutBaseUrl` | `https://portal.3inventors.com` | R20.14, overridable per profile. |
| `OptOutRateLimitPerMinute` | 20 | R20.13. |
| `FounderUserId` | (empty) | R24.3. |
| `SenderConnectTimeoutSeconds` | 30 | MailKit timeouts. |
| `LeaseSeconds` | 300 | Sender_Account lease, enough for one send with its timeouts. |
| `InboxPollSeconds` | 120 | Phase D. How often an Approved Reply_Mailbox is read. |
| `InboxFailureThreshold` | 5 | Phase D. Consecutive failed reads before an alert (R34.26). |
| `OutcomeEscalationHours` | 24 | Phase D. A Pending auto-recorded Outcome older than this triggers a reminder and an alert (R34.24). |
| `OutcomeDigestMinutes` | 60 | Phase D. At most one notification digest per hour (R34.23). |

Live-editable without a restart (R36, flow 16): `MaxDailyCap`, `MaxActiveAccountsPerBusiness`, `MinSpacingSeconds`, `MaxSpacingSeconds`, `MaxSmtpAttempts`, `FailureThreshold`, `MaxFollowUpDelayBusinessDays`, the two retention periods and the three lists. The configuration value is the default and the safe bound (upper bound, except `MinSpacingSeconds`, where it is the lower bound). Every other key, including `EnableDispatcher`, `FounderUserId`, `OptOutBaseUrl` and `OptOutRateLimitPerMinute`, is read from configuration only and changes need a restart. `EnableDispatcher` must stay `false` in `appsettings.json` and be switched on per environment (`appsettings.Development.json` locally, the Production file only at go-live).

### Services (Portal.Infrastructure/Services/Outreach)

| Service | Responsibility |
|---------|----------------|
| `OutreachGateService` | Plan_Gate plus grant check; grant CRUD for Super_Admin (R1). |
| `SenderAccountService` | Validation (R2), approval, edit-resets-approval, pause and resume with reason, daily cap changes with audit. Uses `ISenderPasswordProtector`. |
| `SenderPasswordProtector` | Wraps `IDataProtectionProvider.CreateProtector("Outreach.SenderPassword.v1")`. Write-only: no method returns plaintext to a controller or view. Decrypt is called only by `OutreachMailSender`, the connection test, and in phase D the IMAP client when the reply mailbox mode is Same as the sender. |
| `OutreachProfileService` | Validation, invalidation of Approved messages on edit (R4.9, R4.10), reads the registration number from `BusinessProfile` (R4.5, R4.11). |
| `CampaignOutreachService` | Email campaign config, activation rules (Compliance_Policy of the Market, profile completeness, sender), Auto_Approve switch rules, dry-run switch with the approval carry-over, test mailboxes; reads the go-live status from `ReadinessService` (R5, R23, R24). The campaign pause and resume are kill switches (R25). |
| `OutreachImportExtension` | Called by `ProspectImportService` to map the six new columns, compute `NormalizedEmail`, duplicate flags (recipient and company), suppression check, create Draft messages. Never queues anything (R7.14). |
| `EligibilityService` | Evaluates the six conditions of R8.1 and returns met and missing lists. Single source of truth used by prospect page, approval and dispatcher. |
| `SmtpOutcomeClassifier`, `MessageStateGuard` | Pure helpers: the first maps the step reached and the exception or reply to Accepted, unaccepted, rejected or ambiguous (anything after the data step is ambiguous); the second holds the allowed Message_Status transitions and the explicit Operator actions, and is checked by the repository before every status update. |
| `ApprovalCheckService` | The shared checks for manual approval, Review_Queue and auto-approval; computes `Content_Hash`; detects links and addresses in the text (R18.8). No merge fields. |
| `OutreachMessageComposer` | Pure assembly of the plain text body and the minimal HTML body in the order of R18.4 (stored subject and body, product link line, Signature, footer with the opt-out link). Used by the preview on the prospect page and in the Review_Queue and by `OutreachMessageBuilder`, so the preview is exactly what is sent. |
| `AutoApprovalService` | Runs for campaigns with Auto_Approve on (R11.11 to R11.15). |
| `CompliancePolicyService` | Super_Admin create, approve, suspend and supersede policies per Market; status lookups used by activation, approval and the dispatcher (R32). |
| `ReadinessService` | Computes the 4 go-live items per campaign (policy computed, sender items, campaign dry-run item), records and clears items with reason and audit, auto-clears items on sender or profile changes (R24). |
| `OutreachMessageService` | Draft edit with concurrency check, approve, revoke, queue promotion, Unknown reconciliation, Retry and Retry all eligible, correct address and re-send (R10, R11, R12, R16.8, R16.9, R33.13 to R33.15). |
| `OutreachDispatchService` | The send pipeline for one Sender_Account (below). Called by the hosted service. |
| `SuppressionService` | Match (address or exact domain), create, remove (Super_Admin with reason and audit) (R21). |
| `OptOutService` | Token lookup, confirm, cascade (R20). |
| `OutcomeService` | Phase A: manual outcome recording with its cascades and suppression (R22.1 to R22.8, R22.16 to R22.19). Phase B adds the follow-up due logic and the Follow_Up_Review (R22.9 to R22.15). Phase D uses it for auto-recorded outcomes. |
| `OutreachReportService` | Phase B. Campaign report, Evaluation_Group report, attribution entry (R27). |
| `OutreachRetentionService`, `SubjectAccessService` | Phase C (R26). Removal means anonymisation in place (mockup tab 17): one `OutreachAnonymiser` blanks everything that identifies a person (prospect name, address, phone, website, contact, notes, research data, eligibility evidence; message subject, body, recipient, Message-ID and opt-out token; free-text notes of outcomes, activities and attribution) and sets `IsAnonymised` and `AnonymisedAtUtc` on the prospect, in one transaction. The prospect, message, outcome and attribution rows stay as anonymous facts, so the R27 figures do not change. Before blanking a recipient that the opt-out page or a reply suppressed, it records an auto-recorded opt-out outcome so the opt-out is still counted. The suppression entry always stays. The retention job starts in preview mode (platform setting off): it audits and lists what it would anonymise, and a Super Admin switches enforcement on. There is no grace period; an erasure request never waits. |
| `DeliveryFailureService` | R33. `Classify(replyCode, enhancedCode, text)` returns the matched rule (enhanced code, then reply code, then text, highest priority first; rules loaded once per cycle) or an unclassified result that fails safe; parses the enhanced code from the reply text; validates rule saves (no retries on permanent classes, platform ceiling). Pure, no I/O, so the phase D reader feeds it the same way. |
| `DeliveryFailureActionService` | Applies a matched rule: suppress the address and cancel its other unsent messages, pause the sender, and evaluate the "2 hard bounces in the first 20 sends" campaign trigger (R25.11, R33.7, R33.8). One place, used by the dispatcher, manual hard bounce outcomes and the phase D reader. |
| `ReplyMailboxService` | Phase D. Mode validation, secret handling through the same protector (own purpose `Outreach.ReplyMailbox.v1`), approval, IMAP connection test (R34.1 to R34.7, R34.27). |
| `InboundClassifier` | Phase D. Pure logic that turns a parsed message into a classification: delivery status report (final status class 5 or 4), automatic reply headers, ordinary reply, or unmatched; match by Message-ID headers first, address or domain second. No I/O. |
| `InboxReaderService` | Phase D. Reads new UIDs of one mailbox, calls `InboundClassifier`, records the `InboundMessage`, and for certain matches applies the effect through `DeliveryFailureService` and `OutcomeService` (R34.9 to R34.18, R34.25). |
| `OutcomeReviewService` | Phase D. Review list, Confirm and Reject (reject removes the automatic suppression and cancels nothing back), reviewer permissions, digest, reminders and escalation (R34.19 to R34.24). |
| `IOutreachAdminAlert` | Interface in Infrastructure for outreach alerts (auto-pause, hash mismatch, decrypt failure, bad options, policy suspended, reader failures, outcome escalation) and the phase D review digest. Implemented in Portal.Web by `OutreachAdminAlertService`. |

### Web components (Portal.Web)

- `OutreachMailSender`: builds the MIME message and talks SMTP. The only class that decrypts a password.
- `OutreachMessageBuilder`: wraps the bodies from `OutreachMessageComposer` into a MimeKit message and adds the headers.
- `OutreachAdminAlertService`: implements `IOutreachAdminAlert` with the same pattern as `NotificationAdminAlertService` (which only covers outbox failures and has no general method): recipients from the PlatformConfig key `AdminNotificationRecipients`, a high-severity log entry for the SystemLogs viewer, internal email through `IEmailSender` (Notifications department), and a throttle timestamp per alert key in PlatformConfig.
- `OutreachDispatcherBackgroundService`: hosted loop modelled on `NotificationDispatcherBackgroundService` (`BackgroundService`, `IServiceScopeFactory` scope per cycle, per-account try/catch), but with the atomic claim, lease and quota logic below.
- `OutreachController`: operator pages (sender accounts, profiles, campaign email settings, message queue, Delivery problems (Failed and Unknown with reason, codes and Retry or Correct address), delivery failure rules (Super_Admin), suppression list, go-live checklist, reports, evaluation groups) and `Ax*` endpoints. Prospect page gets a partial `_EmailOutreach.cshtml`.
- `OutreachAssistantController`: the Cold Outreach card endpoints and the per-campaign limits screen.
- `OutreachInboxReaderBackgroundService` (phase D): hosted loop like the dispatcher, one mailbox at a time per sender, using `ImapMailboxClient` (MailKit `ImapClient`, strict TLS, folder opened read-only, `BODY.PEEK` fetches that leave flags alone, 30 second timeouts).
- `OptOutController`: public `GET /o/{token}` and `POST /o/{token}`.
- `OutreachAdminController` (Super_Admin, existing admin area): one page for senders waiting for approval, Compliance_Policies and Outreach_Settings with the Platform_Pause, following mockup tab 10 (flow 14). No grants: they are database records.
- Email log (`OutreachController.EmailLog` and `AxGetEmailLog`, `AxGetEmailLogDetail`): read-only list of all messages of the business, following mockup tab 11 (flow 15).

## Key flows

### 1. Import and draft creation (R7, R8, R21.5)

1. `ProspectImportService` resolves the sheet through `ExcelParser.ParseProspects` and reads headers case-insensitively. Six header aliases are added: Outreach Subject, Outreach Body, Corporate Legal Status and Eligibility Evidence URL (needed for email eligibility) and the optional Follow-up Subject and Follow-up Body. They are also added to the downloadable template.
2. For each row the extension computes `NormalizedEmail`, validates email format, checks suppression, flags recipient duplicates (same `NormalizedEmail` in the business, any campaign: no second prospect) and company duplicates (same domain, different address: imported but flagged).
3. The preview shows invalid fields, duplicate flags, whether a draft will be created (non-empty subject and body for sequence 1), the free webmail block, the role-based or named address classification, and whether the text contains a link or address (which blocks approval).
4. On commit: prospect rows, `ProspectEligibility` rows, and Draft `OutreachMessage` rows (sequence 1, and sequence 2 with `FollowUpReviewState = NotDue` when follow-up text is present). Existing prospects keep their activity, suppression, conversion and dispatch history (R7.11). A changed draft for a Draft message replaces it and clears any approval; changed content for any other status is kept and flagged for an explicit "apply" action (R7.12, R7.13).
5. A file that cannot be read or has no data rows is rejected as a whole (R7.16).

Files without the new columns import exactly as today and the prospects are simply not email-eligible.

### 2. Drafts, review queue, approval (R10, R11, R18)

The subject and body in the import file are the final text. There are no templates and no merge fields. `OutreachMessageService` stores them as `Subject` and `Body` on a Draft `OutreachMessage`; the Operator may edit them (which sets `IsManuallyEdited` and clears any approval).

`Content_Hash = SHA-256(UTF-8(subject + "\n" + body))` with line endings normalised to `\n`. The product link, Signature and footer are not part of the hash. They are protected differently: editing the Outreach_Profile or a Sender_Account Signature revokes the Approvals of unsent messages that use them (R4.10, R2.18). An edit of `CompanyRegistrationNumber` in the business profile does not invalidate approvals (R4.11).

**Approval checks** (`ApprovalCheckService`, one method used by manual approval, the Review_Queue, auto-approval and, in part, the dispatcher):

1. Eligibility conditions (a) to (d) and (f) of R8 (condition (e) is the approval itself), including the free webmail block.
2. No Suppression_Entry for the address or domain; domain-contact rule of R7.10.
3. Manual approval does not require an Approved Compliance_Policy, so messages can be reviewed while the legal review is still open (R11.1); the policy version in force, if any, is stored on the approval. Auto-approval and sending do require it (R32.6).
4. The Sender_Account has a Signature; the Outreach_Profile has every footer element; the prospect has a research source (R18.6, R18.7).
5. The subject and body contain no link, web address or email address (R18.8); length limits (R10.4).
6. Opt-out link buildable (R18.9).

**Manual approval** (`AxPostApproveMessage`), one transaction: load the message by `(Id, BusinessId)` (not-found style response otherwise), run the checks, store `ApprovedContentHash`, approver, time, `ApprovalKind = 1`, `ApprovedPolicyVersion`, set `Status = Approved`, write an `AuditEntry` with the hash.

**Review_Queue** (`/Outreach/Review?campaignId=`): lists the campaign's Draft messages in a stable order (import row order), shows one message at a time with its position, the exact preview from `OutreachMessageComposer`, and Approve, Edit and Skip. Approve runs the checks and moves on, or stays and shows each unmet condition. Skip leaves the Draft in the queue. The queue and manual approval cover initial messages only: a follow-up (sequence 2) is approved only through the Follow_Up_Review of phase B (R10.15), so in phase A follow-ups stay Draft and are never sent. The queue is the main way to do the "first batch of 30" approvals. The prospect page uses the same preview component.

**Auto_Approve** (R5.20 to R5.22, R11.11 to R11.15): a per-campaign switch, off by default. It can be switched on only after 30 messages have been approved manually in the business (counted from manual approval audit entries for sequence-1, non-dry-run messages across all campaigns; the campaign page shows the count). When on, `AutoApprovalService` runs at the end of each import commit and at the start of each dispatcher cycle for that campaign's Draft sequence-1 messages that are not `IsManuallyEdited`, not previously revoked by an Operator, and not dry-run. A message that passes all approval checks is approved with `ApprovalKind = 2` and an audit entry "auto-approved" carrying the id of the user who switched the setting on. A message that fails stays Draft with `FailedConditions` filled and appears in the Review_Queue with the reasons. Follow-ups are never auto-approved. Switching Auto_Approve off revokes the Approvals of its auto-approved messages that are not yet Sending. The daily cap still bounds how many emails can leave per day.

Any edit of subject or body, or a change of recipient, sender, campaign or profile sets the message back to Draft and writes a revocation audit entry. A concurrent edit is detected through `RowVersion`; the save is rejected with a "reload" warning.

Promotion `Approved -> Queued` is done by the dispatcher cycle, never by the approve action or auto-approval. This is how "an Active badge alone never causes a send" is enforced: a message is promoted only when the conditions of R6 hold (assistant enabled, campaign active, within dates and not paused, Compliance_Policy Approved, all four go-live items, sender Active, valid approval, not dry-run mismatch).

### 3. Dispatcher cycle (R6, R13 to R17, R25, R30)

`OutreachDispatcherBackgroundService.ExecuteAsync`:

1. If `EnableDispatcher` is false or options validation failed, log and return.
2. On the first cycle after start, run the restart recovery: every message in `Sending` that was claimed before this process started becomes `Unknown` with reason "restart" (R13.10). This runs before any `Queued` message is processed. Pilot assumption: one application instance. The per-account lease below keeps two instances from sending for the same account even if that assumption breaks.
3. Each cycle (scope per cycle):
   - Load Entitled_Businesses with the assistant enabled and their Active Sender_Accounts (R13.2).
   - If the Platform_Pause is on, process no account and cancel nothing (R36.7).
   - Cancel unsent messages for businesses that lost entitlement and campaigns past their end date (R1.13, R6.4). The end date is inclusive in the sender's timezone: campaigns that ended before yesterday (UTC) are swept in SQL, the recent ones are decided per sender local date. A grant row that is disabled or missing cancels the business's unsent messages here (R1.13). A grant whose `IsPlatformSmtpAllowed` is false pauses each of the business's senders on the platform host through `SenderAccountService.PauseAsync` (one transaction per sender: pause, cancel its unsent messages, audit; a failure rolls that sender back and is retried next cycle, R1.16). Pausing an account and disabling the assistant from the UI cancel in their own transaction at once (R2.15, R25.3); a disabled assistant only holds sending here. Messages in `Sending` are never touched (R1.14).
   - Process accounts in parallel with `Parallel.ForEachAsync` bounded by `MaxParallelAccounts`.
4. Per account (strictly serial):
   1. Acquire the account lease: `UPDATE [outreach].[SenderAccount] SET LeaseOwner = @Instance, LeaseExpiresAtUtc = @LeaseEnd WHERE Id = @Id AND (LeaseExpiresAtUtc IS NULL OR LeaseExpiresAtUtc < @Now OR LeaseOwner = @Instance)`. Zero rows means skip silently (R13.8). The lease lasts `LeaseSeconds` (default 300), enough for one send with its timeouts, and is released when the account's step ends.
   2. Skip the account when outside its Send_Window (days mask and local start to end in `TimeZoneId`) (R14.6).
   3. Promote eligible `Approved` messages to `Queued`.
   4. Handle at most one message per account per cycle: skip the account when `NextSendAtUtc` is later than now; otherwise pick the next due `Queued` message (`ORDER BY NextAttemptAtUtc, Id`, `UPDLOCK, READPAST`) and run the claim transaction below. After the attempt, store `NextSendAtUtc = now + random(MinSpacingSeconds, MaxSpacingSeconds)` on the Sender_Account (R14.7). Spacing is persisted, not slept: the cycle never waits for a long interval, a restart does not lose it, and a kill switch is seen at the next poll (at most `PollIntervalSeconds` later) because the switches are also read inside the claim transaction (R25.7).
5. An unhandled exception in an account is logged without secrets, other accounts continue; a message left in `Sending` without an outcome stays there until the restart rule applies (R13.11). If the database cannot be read, the cycle is skipped (R30.4).

#### Claim transaction (R14.1, R15)

One short `READ COMMITTED` transaction per message:

1. Re-check, against current stored state: no suppression for address or domain; prospect not Converted or Disqualified (R12.10) and still meeting the eligibility conditions evaluated for approval (R15.1 b); campaign Active, within dates, not paused, `IsDryRun` consistent with the message; for a sender on the platform SMTP host, the grant still allows it (R1.17); the Compliance_Policy of the campaign Market is Approved (a Draft or Suspended policy is a temporary hold: the message stays Queued); the four go-live items; the Signature, footer elements and research source are still present (otherwise the approval is revoked and the message returns to Draft, R15.9); business still entitled; assistant enabled; sender Active; approval present and `ApprovedContentHash` equals the hash recomputed from current data; for sequence 2 a follow-up approval that has not expired; no Unknown message for the same prospect.
2. Permanent failures (suppression, ineligible status, hash mismatch, revoked approval, ended campaign, lost entitlement) set `Cancelled` with all failed check names. A hash mismatch also revokes the approval, sets `Draft` and raises an admin alert (R11.10). Temporary failures (cap reached, outside window, assistant disabled, campaign paused, policy Draft or Suspended, platform host withdrawn) leave `Queued` and record the check names (R15.3, R6.6). A held message gets `NextAttemptAtUtc = now + 5 minutes` (a reached daily limit: the next local midnight), so it goes behind the account's other messages and one blocked campaign never stops the account. When the only permanent failure is a changed text, the approval is revoked and the message returns to Draft; any other permanent failure cancels it and wins over temporary ones (R15.4). Alerts decided inside the transaction are raised after it commits, so no email is sent while rows are locked.
3. Reserve quota atomically, account and campaign counters in the same transaction. A message that returns to `Queued` after a transient failure or a decryption failure keeps `HasQuotaReserved = 1` and its `LocalSendDate`; the next claim skips the reservation while `LocalSendDate` is still the current local day, and otherwise releases the old unit and reserves a new one. Dry-run messages skip this step, the go-live items and the policy check, and are limited to the suppression, status, sender and test-mailbox checks:

```sql
-- ensure row (full names, no aliases; shown for the account counter)
INSERT INTO [outreach].[SenderDailyQuota] ([SenderAccountId], [LocalDate], [UsedCount])
SELECT @SenderAccountId, @LocalDate, 0
WHERE NOT EXISTS (
    SELECT 1 FROM [outreach].[SenderDailyQuota] WITH (UPDLOCK, HOLDLOCK)
    WHERE [outreach].[SenderDailyQuota].[SenderAccountId] = @SenderAccountId
      AND [outreach].[SenderDailyQuota].[LocalDate] = @LocalDate);

UPDATE [outreach].[SenderDailyQuota]
SET [UsedCount] = [UsedCount] + 1
WHERE [SenderAccountId] = @SenderAccountId AND [LocalDate] = @LocalDate
  AND [UsedCount] < @AccountLimit;   -- @AccountLimit = MIN(DailyCap, platform MaxDailyCap)
-- rowcount 0 -> over the limit, roll back, leave Queued until next local day
```

   The same pair of statements runs against `[outreach].[CampaignDailyQuota]` with `@CampaignLimit = MIN(EmailDailyLimit, platform MaxDailyCap)`. Because a Sender_Account serves several campaigns, the account counter is the shared Daily_Cap and the campaign counter is each campaign's own limit; the lowest wins (R14.1, R14.2, R14.15). `@LocalDate` is the date in the account's IANA timezone, so the counter restarts at local midnight including across daylight saving changes (R14.14).
4. Atomic claim: `UPDATE [outreach].[OutreachMessage] SET Status = 4, SendingStartedAtUtc = @Now, HasQuotaReserved = 1, LocalSendDate = @LocalDate, AttemptCount = AttemptCount + 1 WHERE Id = @Id AND Status = 3`. Rowcount 1 means this worker owns the message; rowcount 0 rolls back and skips without error.
5. Commit. If anything in steps 1 to 4 throws, nothing is sent and the quota is not held (R15.7).

#### Send and result handling (R16)

After the commit, outside any transaction:

1. Load and decrypt the account password. A decryption failure sets the account to Failing, writes an error without secrets, alerts admins, and returns the message to `Queued` without sending (R3.10, R30.7).
2. Render and build the message. A rendering error sets `Failed` with the reason and sends nothing (R30.6). A missing List-Unsubscribe value also sets `Failed` (R19.6).
3. Phase 1, connect and authenticate: `SmtpClient` with `Timeout = 30 s`, `CheckCertificateRevocation = true`, standard certificate validation (no callback override), `SecureSocketOptions.SslOnConnect` or `StartTls` exactly as configured, no fallback, EHLO with the sender's domain. Failures here are provably unaccepted. The 30 seconds are a constant in `OutreachMailSender` and the connection tester; `SenderConnectTimeoutSeconds` is used only to validate that `LeaseSeconds` covers four timeouts.
4. Phase 2, `SendAsync`. Success returns the server response; the message becomes `Accepted` in one atomic `UPDATE` that stores the response (redacted, max 500), the Message-ID, the UTC time and the attempt count (R16.1).

Classification:

| Outcome | Result |
|---------|--------|
| Connect, TLS or timeout before data | Unaccepted, transient: back to `Queued` with exponential backoff (30 s, doubling, cap 15 min) up to `MaxSmtpAttempts`, then `Failed`. Quota stays reserved during retries and is released on `Failed` (R14.4). |
| Authentication failure | `Failed`, no retry; the seed rule pauses the sender and alerts administrators (R16.5, R33.8). |
| `SmtpCommandException` for sender or recipient (4xx) | Transient: retry as above. |
| `SmtpCommandException` for sender or recipient (5xx), or message rejected by the server | `Failed`, no retry, response stored (R16.6). A rejection after data is definitive, but it is also not retried automatically, which is the conservative reading of R16.4. |
| Timeout, I/O or connection loss during or after data transmission, any non-SMTP exception in `SendAsync` | `Unknown`, never retried, quota consumed, reason recorded (R16.7, R14.3). |

**Rule-driven classification (R33).** The table above is the default shape. Every definite failure goes through `DeliveryFailureService.Classify`, which reads the SMTP reply code (for example 550), the enhanced status code from the reply text (RFC 3463, for example 5.1.1; parsed with a small pattern on the response because MailKit exposes the reply as `StatusCode` and text), and the text, and picks the rule. The rule decides: retry count and backoff, whether the address is suppressed (and counted as a hard bounce for the "2 in the first 20" trigger), and whether the sender is paused. Rules are data, so a new wording from MailEnable becomes a new row, not a code change. Three safeguards are built in: (1) permanent classes cannot be given retries (check constraint plus validation); (2) an ambiguous outcome never reaches the table and stays Unknown; (3) a failure with no matching rule fails safe: Failed, zero retries, flagged unclassified and shown first in the Delivery problems list. A retry waits `InitialBackoffSeconds`, doubled on each further attempt, is stored as `NextAttemptAtUtc`, and still needs the send window, the quota and every claim-transaction check. Every attempt, accepted or not, writes a `SendAttempt` row.

**Where bounces really show up.** MailEnable normally accepts the message for relay and the recipient server's verdict ("address does not exist") returns later as a bounce email, not as the SMTP reply. The seed rules therefore catch what is rejected at submission (bad domain, policy block, authentication, temporary refusals). For delivered-then-bounced mail the Operator picks the reason from the same rule list when recording a hard bounce (R33.16), which applies the same action. Phase D (flow 12) replaces that manual step with the inbox reader.

Failure counter: `Failed` increments the account counter except for a Permanent recipient failure (a bad prospect address is not a sender fault and must never pause a healthy mailbox, R17.1, R33.18), unclassified failures do count, `Accepted` resets it, `Unknown` leaves it. Quota: a definite `Failed` releases the reserved unit, a scheduled retry keeps it, `Unknown` consumes it (R14.3, R14.4). At `FailureThreshold` the account is set to Paused with reason "consecutive failures", its `Approved` and `Queued` messages are cancelled, an alert is raised within the cycle, and a resume requires a 1 to 500 character reason (R17).

After `Accepted` for sequence 1 or 2: one `ProspectActivity` of type 3 (Email), written only while `OutreachMessage.ProspectActivityId` is NULL and stored there in the same transaction, so it is idempotent; the prospect moves `Ready -> Contacting` in the same transaction for sequence 1 only, and an assistant activity-log entry without body or secrets (R12, R28.11). If the activity write fails the message stays `Accepted`, the failure is logged, and the write is retried up to 3 times; the email is never re-sent (R12.3). Dry-run messages create no activity, no prospect status change, and no quota use (R23.7).

Unknown reconciliation (`AxPostResolveUnknown`): the Operator records "confirmed sent" (message becomes `Accepted`, activity written) or "confirmed not sent" (message becomes `Failed`). Until resolved, follow-ups for that prospect are blocked (R16.8).

### 4. Message format and headers (R18, R19)

`OutreachMessageBuilder` uses MimeKit:

- `multipart/alternative` with one `text/plain` part and at most one very simple `text/html` part (paragraphs, line breaks, anchors only). Both carry the same product link, Signature, opt-out link and footer. No images, attachments, tracking pixels or shorteners.
- From, display name and Reply-To from the Sender_Account (Reply-To is the reply address when the phase D mode is Separate mailbox). Subject as stored. Follow-up (sequence 2): same subject as sequence 1, `In-Reply-To` and `References` set to the initial message's stored Message-ID; if the initial has none, neither header is set (R19.3, R19.4).
- `Message-ID` is generated with `MimeUtils.GenerateMessageId(senderDomain)`, where the domain is taken from the account's from address, never from the machine name. The generated value is stored on the row before and after sending and is identical to the header.
- `List-Unsubscribe: <https://.../o/{token}>, <mailto:contact?subject=unsubscribe>` and `List-Unsubscribe-Post: List-Unsubscribe=One-Click`. The footer link remains the primary mechanism because the mail server's DKIM signature may not cover these headers (R19.7); `DKIM_Header_Verification` (checklist key 101) is recorded separately and does not gate sending (R19.8 to R19.10, R24.9).
- Assembly order (R18.4): stored subject and body, one product link line built from `ProductUrl`, the Sender_Account Signature, then the footer. Nothing except subject and body comes from the import or the AI.
- Footer, built deterministically (R18.6): legal entity, registration jurisdiction and registered office; the registration number read from `BusinessProfile` when non-empty; "this is a commercial introduction to {PlatformName}"; "we obtained your business contact details from publicly available business information at {research source of the prospect}"; the opt-out statement (link, or simply reply to this email, honoured immediately); the privacy notice URL (Business Prospecting Privacy Notice); the contact email. The research source is `Prospect.ResearchSourceUrl`; approval and dispatch are blocked when it is missing.
- Dry-run messages are built by the same code, with the same footer, headers and Message-ID rules, but are addressed to `CampaignTestMailbox` entries and carry a dry-run opt-out token (R23.1, R23.2, R23.6).

### 5. Opt-out (R20, R21)

`OptOutToken` is a 32-byte random value (URL-safe Base64) stored in a unique column. Decision: the token is an unguessable random lookup key, not a signed value, so opt-out links keep working even if the Data Protection key ring is lost or rotated. Forging a valid token is infeasible and nothing derived from the key ring is needed to resolve it. R20.2 requires exactly this: a non-guessable per-message token with no personal data in the URL, no expiry, and resolvable without any key that could be lost.

- `GET /o/{token}`: looks up the message; shows the Outreach_Profile legal identity, privacy link, wording, optional "do not contact anyone at my company" checkbox, optional reason, and one Confirm button. It records nothing (protects against link scanners). The page sets no cookies and loads no analytics (the opt-out layout is standalone). An invalid token shows the same neutral page with the contact email for every invalid value (R20.11).
- `POST /o/{token}`: single transaction: insert address Suppression (skip if present), optional domain Suppression, cancel all unsent messages to that address (and domain if chosen), add a `ProspectActivity` of type 6 (Note) on each affected prospect, then show the confirmation. A repeated POST returns the same confirmation. If the transaction fails it rolls back and shows an error page without the confirmation (R20.12). Dry-run tokens show the normal confirmation and write nothing (R23.8). A message in `Sending` at that moment still gets the suppression, which blocks any later sequence (R20.10).
- CSRF without cookies: the form carries a hidden nonce produced by a time-limited data protector (purpose `Outreach.OptOutConfirm.v1`, 30 minute lifetime). A missing or invalid nonce is rejected and nothing is recorded (R20.15). If the key ring were lost, only forms already open would fail; the link itself still works.
- Rate limiting: ASP.NET Core `AddRateLimiter` fixed-window policy `outreach-optout` per client IP using `OptOutRateLimitPerMinute`, applied to both actions; a rejected request shows "try again later" and records nothing (R20.13). Verification item: confirm forwarded headers are configured so the client IP is the real one behind the reverse proxy.
- The opt-out base URL comes from `OutreachOptions` with an optional per-profile override (R20.14, R25.9).

Suppression semantics: address entries match the normalised address; domain entries match exactly that domain and not its subdomains (R21.3). Suppression is evaluated at import, at approval, and immediately before dispatch (R21.4 to R21.7). Re-import never changes suppression rows. Removal is Super_Admin only, with a reason of 1 to 500 characters and an audit entry (R21.12, R21.13).

### 6. Sender accounts (R2, R3, R31)

- Create sets `Pending approval`. A Super_Admin approves, and only when `IsLastTestPassed = 1` (R2.19). Editing host, port, security mode, username, password or from address sets the account back to `Pending approval`, clears the approver and clears `IsLastTestPassed`, `LastTestResult` and `LastTestAtUtc`, so the new settings must be tested before the next approval (R2.14). Pause and resume require a reason.
- Verified on the pilot server: `mail.3inventors.com` uses implicit TLS on both 587 and 465, so the account must use `SslOnConnect`. `StartTls` on either port waits for a greeting that never comes and fails after 30 seconds. This differs from the platform `EmailSender`, which falls back between modes and relaxes certificate checks; the outreach sender does neither on purpose.
- Validation rejects: username equal (case-insensitive) to any `Platform_Email_Account` username from configuration, the platform SMTP host unless the grant has `IsPlatformSmtpAllowed`, `DailyCap` outside 1 to `MaxDailyCap`, more than `MaxActiveAccountsPerBusiness` Active or Pending accounts, invalid IANA timezone (checked with `TimeZoneInfo.TryFindSystemTimeZoneById`), end not later than start, no send day selected.
- The password is write-only. The edit form never receives it; an empty password field keeps the stored ciphertext. Controllers and views never see plaintext; only `OutreachMailSender` and the connection test call the protector's decrypt method.
- Test connection (`AxPostTestSenderConnection`) connects, validates the certificate, authenticates and disconnects without sending anything, with a 30 second overall timeout. It reports the cause category (certificate, security mode, authentication, connectivity, timeout) without echoing credentials, stores the result and time, and never falls back to a weaker mode (R3.4 to R3.9).
- Data Protection: no change to persistence (key ring stays on disk). Only a new purpose string is added. A decryption failure sets the account to `Failing`, alerts admins, and the screen tells the Operator to re-enter the password (R31).
- Practical check for the pilot: the SMTP host configured on the account must match the TLS certificate of the mail server (for example `mail.3inventors.com`), because certificate validation cannot be relaxed. Test connection will show this before approval.

### 7. Assistant card and limits (R28, R14.11, R25)

- Seed: an `AssistantType` row with key `cold_outreach` (owner-facing, not customer-facing, following the pattern of the existing seed scripts) and a `BusinessAssistantSetting` row with `IsEnabled = 0` for the pilot business.
- The existing `AssistantsController` defaults a missing row to enabled (`s?.IsEnabled ?? true`). For the `cold_outreach` key the default is disabled: the card view model sets `IsEnabled = s?.IsEnabled ?? false`, and the dispatcher treats a missing row as disabled. The card is hidden unless the business is an Entitled_Business.
- The Sender_Account reference for the assistant is the campaign's `SenderAccountId`; the assistant settings store no secrets.
- Campaign_Limits cannot live in `BusinessAssistantSetting` as it is (one row per business and assistant), so `[outreach].[CampaignLimit]` is used, accessed through the same repository pattern (`GetAsync`, `GetAllForBusinessAsync`, `UpsertAsync`). The assistant enabled flag and activity log still use the existing table and log. Defaults when no row exists: `EmailDailyLimit` 5, `FollowUpDelayBusinessDays` 7.
- Settings screen (`OutreachAssistantController`): per campaign, editable `EmailDailyLimit` and follow-up delay; for the referenced sender account an editable `DailyCap`. Each value shows its source and the resulting Effective_Daily_Limit (lowest of account cap, campaign limit, platform ceiling). The whole save is rejected with a SweetAlert2 error naming every invalid field if any value is invalid; each changed value writes one activity-log entry with old value, new value, user and time. The dispatcher reads limits fresh every cycle, so no restart is needed (R28.12 to R28.19). Campaign page shows the values read-only with a link to the screen.
- Card metrics: today's sent count and remaining cap in the account's timezone, next scheduled send time, number of Unknown messages (R28.10).
- Disable/pause assistant (`AxPostDisableOutreachAssistant`): one transaction sets the flag off and cancels the business's `Draft`, `Approved` and `Queued` messages, logging the count; rollback on failure with a clear error (R28.7, R28.8). An in-flight `Sending` message finishes (R28.9).
- Kill switches (R25): pause campaign, disable assistant, pause or disable account. Each requires a 1 to 500 character reason, runs in one transaction that records user, time, scope and reason and cancels `Draft`, `Approved` and `Queued` messages in scope, and shows "mail already submitted is not recalled". The dispatcher checks the flags before each message, so a switch takes effect within the running cycle. The stop-trigger checklist is a static panel. Two hard bounces among the first 20 sent messages of a campaign auto-pause it and alert (R25.11), evaluated when a hard bounce Outcome is recorded and when a rule marked as a hard bounce is applied to a failed send.

### 8. Go-live checks and dry-run (R23, R24)

Four gating items, each recorded at the level where it applies. `ReadinessService` computes the overall status.

| Item | Scope | How it is set |
|------|-------|---------------|
| 1. Compliance_Policy of the Market is Approved (legal pages, Business Prospecting Privacy Notice, legitimate interests assessment and legal opinion are the policy's document references) | Market | Computed from `CompliancePolicy`; nobody ticks it |
| 2. Mail authentication verified for the sending domain (SPF, DKIM with d= the sending domain, DMARC alignment, PTR, blocklist) | Sender account | Recorded once; serves every campaign using the account |
| 3. Opt-out tested (page and reply-based route) | Sender account | Recorded once; serves every campaign using the account |
| 4. Dry run passed in Gmail and Outlook | Campaign | Recorded per campaign |

- Recording and clearing items 2 to 4 is allowed only for a Super_Admin or the user in `FounderUserId`. Completing a completed item is rejected; clearing needs a reason and stops real sends that depend on it before the next attempt, because the dispatcher reads the items inside the claim transaction (R24.3 to R24.8).
- Items clear themselves when their basis changes (R24.9): item 2 when the sender's host, port, security mode, from address or sending domain changes; item 3 when the opt-out base URL or the profile's privacy URL or opt-out wording changes. The reason "settings changed" is recorded. This is what makes moving to `business.chaplin.events` safe: a new sender or domain starts unverified.
- A campaign on an already verified sender needs only item 4 (and an Approved policy for its market).
- `DkimHeaderVerification` (key 101, per sender) is a separate non-gating note. Until it is recorded the campaign page shows the known limitation that the opt-out link in the footer is the primary route (R19.7 to R19.10).
- The count of manually approved messages in the business (against 30) is shown on the campaign page. It is not a checklist item; it only unlocks Auto_Approve (R5.21, R24.12).
- `IsDryRun` can be switched off only when all four items are complete. Dry-run messages stay flagged, are excluded from sent counts, Dispatch_Key uniqueness, follow-up eligibility and all reports. The real messages are created from them; their manual Approvals carry over when the Content_Hash, recipient, sender and campaign are unchanged, the Operator sees the carry-over count in a SweetAlert2 confirmation before switching, and the carry-over is audited (R23.10, R23.11). A visible "Dry run" banner is shown on the campaign and prospect pages and log entries are marked dry-run.
- Dry-run sends go only to the campaign's test mailboxes (1 to 5, validated, never equal to a prospect address in the business). They bypass items 1 to 4 and the quota, and still go through the claim transaction's status, sender and suppression checks (R23.7).
- A warning (not a block) shows when the business's `CompanyRegistrationNumber` is empty (R4.12).
### 9. Outcomes (Phase A) and follow-ups (Phase B, R22)

- The follow-up row (sequence 2) is created at import in `NotDue`. When the follow-up delay in Business_Days (Monday to Friday, no holiday calendar) has elapsed since the initial message was `Accepted`, a daily check sets `DueForReview` unless a blocking Outcome exists (R22.9, R14.16).
- Follow-up review screen: shows the draft, the prospect's outcomes and the warning that automatic stop-on-reply does not exist. The Operator must tick two confirmations (mailbox synchronised, replies/bounces/opt-outs recorded) before approving. Approval stores reviewer, time and content hash and sets `FollowUpApprovalExpiresAtUtc` to 23:59:59 of the recipient-local day; an expired approval returns the follow-up to `DueForReview` (R22.10 to R22.15).
- Recording an Outcome (one per action, note up to 1000 characters) writes `OutcomeRecord` and a `ProspectActivity` in one transaction, then applies cascades: replies cancel unsent follow-ups; negative reply and opt-out cancel all unsent messages for the prospect across campaigns and block further outreach; opt-out and hard bounce create suppression entries; out-of-office changes nothing automatically (R22.4 to R22.8).
- Converting a prospect to a lead or disqualifying it cancels pending follow-ups (R22.16). Convert to Lead itself is untouched.
- Done ahead of this flow (R12.13, R12.14): `ProspectService` cancels every unsent message of a prospect at once when it becomes Converted or Disqualified by any path (status action, activity form, Convert to Lead), and the working list has Exclude (Disqualified) and Restore (Research) actions. The dispatcher re-check of R12.10 stays as the safeguard.

### 10. Reporting (Phase B, R27)

Repository queries run aggregated SQL per campaign and per Evaluation_Group, always excluding `IsDryRun = 1` messages:

- Unique prospects contacted = distinct `ProspectId` with an `Accepted` message (once per campaign, once per group). Bounces, per-outcome reply counts, opt-outs from `OutcomeRecord` and `Suppression`. Attribution figures from `ProspectAttribution`; a NULL value is shown as "Unknown" and excluded from numerators.
- Conversion rate = paid subscriptions / unique prospects contacted, percent with two decimals; "Not available" when there are no contacted prospects. The observation window is shown next to it: start = UTC date of the first Accepted non-dry-run message, end = report date.
- Evaluation_Group: name unique per business, a Market, optional Region label, campaigns of the same business and Market only (a campaign may be in several groups). Membership changes and exclusion reasons (0 to 500 characters) are audited. The group report lists included campaigns, excluded candidates with reasons, per-campaign and total figures, the group conversion rate (a prospect contacted in several included campaigns counts once), and a side-by-side comparison of initial subject (or the number of distinct subjects), `EmailDailyLimit` and Effective_Daily_Limit so message wording and intensity can be reviewed. Lists use 15 rows per page with a "Showing X-Y of Z" footer.
- Existing Prospecting report views are reused where they apply; no duplicate figures.

### 11. Ask AI prompt (R9)

Extend the existing client-side Ask AI modal on `Views/Prospecting/Import.cshtml` (no server call, no AI service). A required Market selector (UK, US, FR) and research field checkboxes are added. For an Email campaign the public business email, official website, public evidence, research source and corporate legal status are mandatory and locked; named person and phone are optional. The generated prompt text adds the rules from R9.4 to R9.7 (real businesses only, source URL per mandatory field, no guessed emails or names, facts separated from hypotheses, no invented problems, omit incomplete records, calibrated scores with justification, workbook column order including the new optional columns, and for UK the corporate subscriber evidence and exclusion of sole traders). The prompt also asks the agent to write the final plain text subject and body per prospect without signature, footer, unsubscribe wording, contact details or links (the Portal adds them), to prefer role-based business addresses and exclude personal webmail, and to give the research source URL used (shown in the footer). The modal shows the rule that personal data of prospects must not be pasted into external AI tools. Generating without a Market shows a SweetAlert2 warning and keeps the modal open.

### 12. Reply mailbox, inbox reader and reviewed automatic outcomes (Phase D, R34)

**Configuration.** On the sender account screen a "Reply mailbox" section offers three options:

| Option | What the reader uses | Reply-To of outgoing mail |
|--------|----------------------|----------------------------|
| No reply mailbox | Nothing is read. Replies and bounces are recorded by hand as today. | Unchanged |
| Same as the sender | The sender's own mailbox: sender username and password, plus an IMAP host, port and security mode | Unchanged (the sender address) |
| Separate mailbox | A separate mailbox with its own IMAP host, port, security, username, encrypted write-only password and reply address; optionally also the bounce address | The reply address |

Every change puts the reply mailbox back to Pending approval, and the reader only runs once a Super_Admin approves it (R34.7). Test connection opens the folder read-only and reports the cause category only. With "Separate mailbox", the dispatcher can submit with a different envelope sender when the bounce option is on; the connection test cannot prove that MailEnable accepts it, so the first dry run is the check (R34.5).

**Reading.** Per approved mailbox, each poll lists UIDs above the last processed one for the stored UID validity, fetches headers and the structure with `BODY.PEEK`, and records an `InboundMessage` for every message it looks at. Nothing is moved, deleted or marked read, which matters most for "Same as the sender" where the folder is the founder's real inbox. Messages that match nothing are noted as Unmatched and left alone; their content is never stored (R34.9, R34.17). A UID processed twice is impossible because of the unique keys.

**Classification** (`InboundClassifier`):

1. Match a message to ours by `In-Reply-To` or `References`, or, for a delivery status report (RFC 3464 `message/delivery-status` part), by the original `Message-ID` in the returned headers, against `OutreachMessage.MessageIdHeader`. Certain.
2. If there is no such match but the sender address or domain equals a contacted prospect, the match is uncertain: it is listed for the Operator and no outcome is recorded (R34.11).
3. Certain matches become exactly one of: failed delivery report (final status 5.x.x, action failed) means an automatic hard bounce, and the reason is picked from `DeliveryFailureRule` by the enhanced code, so its action runs (suppress address, count toward the stop trigger); delayed report (4.x.x or action delayed) means an automatic temporary delivery failure with no suppression; automatic reply (`Auto-Submitted` other than `no`) means an automatic out-of-office; anything else is a Reply received (R34.12 to R34.15).
4. The text of a reply is never read to guess an outcome. Positive, question, negative and opt-out stay human decisions (R34.16).

**Effects.** A reply sets the "Reply received" flag, cancels the unsent follow-up and lifts the prospect to the top of the list. An automatic outcome has the same effects as a manual one, is stored with `IsAutoRecorded = 1` and `ReviewStatus = Pending`, and takes effect at once so that a bad address is never mailed again while nobody is looking. An inbound message that matches a message in Unknown status only flags evidence of delivery (R34.25). Dry-run messages produce no outcome (R34.18).

**Review while the founder is away.**

- An Outcome review list (15 per page) shows each pending automatic outcome with its evidence and Confirm and Reject. The assistant card shows the pending count.
- Who can act: the Super_Admin, the founder user from `OutreachOptions`, and any Operator the founder designates as an outcome reviewer in the assistant settings (`OutcomeReviewer`). Reject needs a reason, removes only the suppression that the outcome created, and does not bring back cancelled messages (R34.21, R34.22).
- Who is told (internal mail through `IOutreachAdminAlert`): a digest, at most once an hour, to the assistant's recipient list (the existing recipient override, with or without the owner) and to the designated reviewers (R34.23).
- Escalation: an outcome still pending after `OutcomeEscalationHours` triggers a reminder to the reviewers and an admin alert through the existing alert service, so review never depends on one person (R34.24). A reader that cannot connect repeatedly alerts too, and sending is unaffected (R34.26).

### 13. Delivery phases and what is built first

Phases A to C do not read any mailbox. The `ReplyMailbox` table and the sender screen section can be added at the start of phase D without touching the send path, because the only link into earlier phases is `DeliveryFailureService.Classify` and `OutcomeService`, which already exist.

### 14. Super_Admin administration and database-managed grants (R1.8 to R1.18, R2.6, R2.19, R32, R36)

**Grants are records, not a screen.** The founder creates and changes rows in `[outreach].[BusinessEnhancedModule]` directly (IsEnabled, terms acceptance, `IsPlatformSmtpAllowed`). Nothing in the Portal writes them, and no code names a particular business. A row counts as enabled only with terms acceptance recorded (R1.9). Every gate check reads the row, so a change applies on the next request and the next dispatcher cycle without a restart (R1.10). The Portal reacts to a changed row in the dispatcher cycle (flow 3):

- **Grant disabled or removed** (or plan lost): the business's Draft, Approved and Queued messages are cancelled within one cycle; Sending finishes (R1.13, R1.14).
- **Platform host withdrawn** (`IsPlatformSmtpAllowed = 0`): each sender of the business on the platform host (Pending approval, Active or Failing) is paused with the reason "Platform mail host no longer allowed" through `SenderAccountService.PauseAsync`, which cancels its unsent messages and writes the audit in one transaction per sender; a failure rolls that sender back, is logged, and is retried in the next cycle (R1.16). While withdrawn, saving or resuming a sender on the host is rejected, and `DispatchChecks` holds any message through it (temporary, R1.17). Setting it back to 1 resumes and restores nothing (R1.18).

**The page.** `/Admin/Outreach` (`OutreachAdminController`, Super_Admin only, mockup tab 10) never runs under a tenant filter: every query names the business explicitly. It shows no grants (R1.15). Its sections:

- **Senders waiting for approval.** Cross-business list of Pending approval senders with the last test result; Approve is rejected until the last connection test passed after the last connection change (R2.19). `SenderAccountService.ApproveAsync` checks the Super_Admin rule again.
- **Compliance_Policies** (task 14.4). Per business and Market: create Draft (a "new version" is a new Draft with the next version number), edit document references and note, approve with non-empty references and the launch-gate confirmation (the page shows it as three ticks: legal opinion, privacy notice, legitimate interests assessment, all required, passed to `ApproveAsync` as one confirmed flag, R32.4), suspend; approving supersedes the previous Approved version in the same transaction (R32.2). Audit per change (R32.9).
- **Outreach_Settings and the Platform_Pause** (task 14.5, flow 16).
- **Go-live items 2 to 4** are recorded on the campaign settings page (mockup tab 3), with Record and Clear buttons shown only to a Super_Admin or the `FounderUserId` (R24.4).
### 15. Email log (R35)

- `OutreachMessageRepository.GetLogPageAsync(businessId, filters, page, pageSize)`: one parameterised query over `[outreach].[OutreachMessage]` joined to `[sales].[Prospect]`, `[sales].[ProspectCampaign]` and `[outreach].[SenderAccount]` by full table names, ordered by `COALESCE([UpdatedAtUtc], [CreatedAtUtc]) DESC`, with `OFFSET/FETCH` and a count. The "last change" column is that same expression. Filters: campaign, status, sender, `IsDryRun`, date range on the last change, and a `LIKE` search on the prospect name or `RecipientAddress` (parameter, escaped wildcards).
- An index supports it: `IX_OutreachMessage_Business_LastChange` on (`BusinessId`, `UpdatedAtUtc`) is not needed for the pilot volume (tens of messages a day); add it only if the page is slow.
- Details (`AxGetEmailLogDetail`): the message, its `SendAttempt` rows ordered by attempt number, the approval user name, and for Dry_Run the campaign's test mailboxes. The opt-out token and the password are never selected; server responses are stored only in redacted form, so the page can only show the redacted text.
- Summary figures: Accepted today real and Dry_Run counted per sender local day (the same local-day logic as the quota), Approved plus Queued, Failed plus Unknown.
- Navigation: an "Email log" entry in the Opportunities section of the menu, below Prospect Activity, rendered only when the business is an Entitled_Business. The entitlement result is cached per business for 60 seconds so the menu does not query the grant and plan on every page load.

### 16. Live Outreach_Settings and Platform_Pause (R36)

- Storage reuses the existing `[dbo].[PlatformConfig]` key-value table (admin-editable settings such as `OrphanedFileGraceDays` already live there), with keys prefixed `Outreach.` (for example `Outreach.MaxDailyCap`, `Outreach.FreeMailDomains` as one value per line, `Outreach.IsSendingPaused`). No new table and no migration: a missing key means "use the configuration value".
- `OutreachSettingsProvider` (singleton, Infrastructure) returns an effective `OutreachOptions` snapshot: configuration values, overridden by valid stored values, cached for 60 seconds. The dispatcher takes one snapshot per cycle and passes it down, so one cycle never mixes two versions; request paths (eligibility, approval checks, sender validation) take the cached snapshot. Services that today receive the singleton `OutreachOptions` receive the provider instead; the fields that stay in configuration (R36.2) are always read from configuration. The opt-out rate limit stays in configuration because the ASP.NET Core rate limiter policy is built at startup.
- Validation reuses `OutreachOptions.Validate()` on the merged snapshot, plus the safe-bound rule: a stored value may not exceed the configuration value of an upper-bound setting, and `MinSpacingSeconds` may not go below its configuration value (R36.3). So the live page can tighten or relax within the configured envelope (for example the cap ramp 5, 8, 10 with a configured ceiling of 10), and widening the envelope needs a configuration change. A save that fails is rejected whole. A stored value that fails at read time falls back to configuration for that key and raises a throttled alert (R36.6).
- The lists (free webmail domains, role-based local parts, eligible legal statuses) have no bound. Adding a legal status needs legal confirmation first (Open Point 22); the page says so and the change is audited.
- Audit: one `AuditEntry` per changed key with old and new values (R36.4).
- Platform_Pause: `Outreach.IsSendingPaused` plus `Outreach.SendingPausedReason`, `...ByUserId`, `...AtUtc`. `PrepareCycleAsync` returns no accounts while it is on, so nothing is claimed and nothing is cancelled (R36.7). `EnableDispatcher` stays in configuration as the hard switch: with it off the hosted service never starts its loop, whatever is stored (R36.9).

## UI and coding standards (R29, R30)

- MyChair design system: `glass card-pad` sections, filter card with `margin-bottom:22px` above the table card, lists 15 per page, empty states inside the card, consistent pagination block.
- All Ajax uses vanilla `fetch` with the antiforgery header, `BlockUI.show` before, `BlockUI.hide` on success and error before any `Swal.fire`; destructive actions (cancel, revoke, delete, erase, pause) use a SweetAlert2 confirmation. No `alert`, `confirm` or `prompt`. Controllers return `Json(new { success, message })`. Requests that fail at the network level, time out after 30 seconds or return `success = false` always show a SweetAlert2 error.
- Antiforgery failure on a POST returns JSON `success = false` with a message.
- A stale `RowVersion` on a message save returns a SweetAlert2 warning asking the user to reload.
- Migrations: `235_CreateOutreachSchemaAndTables.sql`, `236_AlterProspectCampaignAndProspectForOutreach.sql`, `237_SeedColdOutreachModuleAndAssistant.sql` (Enterprise PlanFeature for `cold_outreach` following `Seed_PlanFeature_Sales.sql`, grant for the 3 Inventors Limited business found by name, `AssistantType` row, disabled `BusinessAssistantSetting` row, first Outreach_Profile for Chaplin Pro and 3 Inventors Limited, jurisdiction Republic of Cyprus, registered office 18 Michael Karaoli, 2108 Aglantzia, Nicosia, Cyprus, privacy URL empty until the Business Prospecting Privacy Notice is published, and a Draft UK `CompliancePolicy`; no policy is ever approved by a script). `238_CreateOutreachLookupTables.sql` adds the static reference tables and renames the coded columns to `<ReferenceTable>Id`. Numbers 239 (phase B) and 240 (phase D) are reserved; `241_AddSenderAccountLastTestPassed.sql` (task 14.1) adds `IsLastTestPassed`. Each script starts with `USE [Portal]` and `GO`, is idempotent, and is also reflected in `FullSchema_Deploy.sql`. Further scripts continue from 242. Migrations 235 to 238 must be applied to Production before the first deploy that contains this feature.

## Error handling summary

| Situation | Behaviour |
|-----------|-----------|
| Options invalid or missing at startup | Dispatcher stays off, missing key logged, admin alert for bad spacing (R14.8, R30.5) |
| Database unreadable in a cycle | Cycle skipped, nothing sent, retry next cycle (R30.4) |
| Sender or options unreadable after claim | Message returned to its prior status, nothing sent, logged (R30.7) |
| Password decryption failure | Account Failing, alert, no connection, re-enter password (R3.10, R31) |
| SMTP result ambiguous | `Unknown`, quota consumed, never retried, listed for manual reconciliation |
| Approval hash mismatch at send | Not sent, approval revoked, back to Draft, alert |
| Opt-out save failure | Rolled back, error page, no confirmation text |
| Kill switch transaction failure | Rolled back, previous state in force, error shown |
| Gate lost while a message is Sending | In-flight send finishes and is recorded, nothing new starts |
| Pausing a sender for a withdrawn platform host fails | That sender's pause and cancellations roll back, the failure is logged, the business is skipped for the cycle and retried next cycle; the claim re-check still holds its messages |
| Stored Outreach_Setting unreadable or invalid | Configuration value used for that key, throttled admin alert, sending continues (R36.6) |
| Platform_Pause on | No account processed, nothing cancelled, Queued messages wait (R36.7) |

Secrets are never logged: passwords and ciphertext, Data Protection material, SMTP response text is redacted before it is stored.

## Testing strategy

The founder asked for automated tests of the crucial operations only: the places where a mistake would send an email that should not go, send it twice, or hide a legal disclosure. Everything else is verified by the manual scenarios below.

| Area | What is proved | Kind |
|------|----------------|------|
| Composer, Content_Hash, text checks | Every footer element, exactly one product link and one opt-out link, in order; the hash ignores line-ending style and changes with any character; links and addresses in the text are always caught | FsCheck properties and unit tests |
| Failure classification | Permanent classes never retry; an unmatched reply fails safe; match priority is enhanced code, reply code, text | FsCheck properties and unit tests with the seed rules |
| SMTP outcome mapping | Anything after the data step is Unknown and never retried | FsCheck properties |
| Message state guard | No way back from Accepted, Failed, Unknown or Cancelled except the named Operator actions | FsCheck properties |
| Time, window, limits, backoff | Local day across daylight saving, window edges, effective limit is the minimum, backoff cap | Unit and property tests |
| Eligibility and approval checks | Each condition reported; webmail, legal status, suppression (not subdomains), disclosures and links block approval; follow-ups cannot be approved manually | Unit tests with Moq |
| Message builder | Message-ID domain, threading headers, List-Unsubscribe, dry-run recipients | Unit tests |
| Dispatcher guarantees | One claim per message under concurrency, quota never exceeded, unique Dispatch_Key, restart to Unknown, activity written once, suppression after queueing cancels, ambiguous outcome never retried | Integration tests against SQL Server, skippable when no server is available, own test database with migrations 235 to 238, fake SMTP sender |
| Database-managed grants, administration and settings | The gate needs an enabled row (with terms) and the plan; after a row is changed by SQL, the dispatcher cycle cancels a disabled grant's unsent messages and pauses only the senders on a withdrawn platform host (rollback per sender); the import creates no email data without the gate; sender approval needs a passed test; a stored setting past its safe bound is rejected on save and ignored on read; the Platform_Pause processes nothing and cancels nothing | Skippable SQL integration tests and unit tests |
| Opt-out | GET never writes, POST idempotent, dry-run writes nothing, uniform invalid-token result, rollback on failure | Unit tests with Moq |
| Go-live and policy, outcomes, stop trigger, Auto_Approve | The rules of R24, R32, R22, R25.11 and R11.11 to R11.15 | Unit tests with Moq |
| Phases B to D | Follow-up timing and expiry, report figures, retention keeps suppression, inbound classifier never infers a reply meaning, review reject removes only its own suppression | Unit, property and skippable integration tests |

Tests live in `Portal.Tests` under `Unit/Outreach`, `PropertyBased/Outreach` and `Integration/Outreach`, using the existing xUnit, FsCheck, Moq and `Xunit.SkippableFact` packages and the `PORTAL_TEST_SQL_CONNECTION` pattern of `MigrationScriptIdempotencyTests`. They run with `dotnet test Portal.Tests --filter FullyQualifiedName~Outreach`.

## Verification approach (manual scenarios)

Acceptance for what the tests do not cover is shown through Dry_Run and the manual scenarios below, each recorded in the campaign's go-live notes.

1. Gate: a business without a grant sees no module and the endpoints reject; the pilot business passes.
2. Sender account: wrong password, wrong security mode, certificate mismatch and a platform username are rejected with clear messages; the password never appears in a page source.
3. Dry-run with 5 test mailboxes (Gmail, Outlook): headers (Message-ID domain, List-Unsubscribe, References on follow-up), footer, opt-out link, spacing between messages, and no prospect addressed.
4. Opt-out: link scanner style GET records nothing; POST records suppression and cancels queued mail; repeat POST is idempotent; invalid token page is neutral; dry-run token writes nothing.
5. Dispatcher safety: kill switch while queued; restart while a message is Sending leaves it Unknown; two quick restarts do not double-send; Daily_Cap of 2 sends exactly 2 and the rest wait for the next local day.
6. Approval: edit after approval returns to Draft; changing the profile revokes approvals; hash tamper in the database is refused at send time.
7. Outcomes and phase B: outcome cascades (phase A); follow-up review expiry and group report with two campaigns, where a prospect in both counts once (phase B).
8. Go-live scopes: a new campaign on a verified sender needs only a dry run; changing the sender host or from address clears mail authentication; approving a message while the UK policy is Draft works but nothing is sent until the policy is Approved.
9. Auto_Approve: it stays locked until 30 manual approvals exist; a message with a link in the text or a free webmail recipient stays in the review queue with the reason; switching it off returns auto-approved unsent messages to Draft.
10. Delivery failures: a recipient the server rejects with 5.1.1 is Failed with no retry, suppressed and counted as a hard bounce; a 4.2.2 mailbox-full failure is retried once after 24 hours and then stays Failed; an authentication failure pauses the sender and sends no retry; a reply that matches no rule fails safe and appears as unclassified; a timeout during data stays Unknown whatever the rules say; Retry on a permanent failure is not offered.
11. Inbox reader (phase D): with the mode Same as the sender, a message that is not ours is left unread and untouched; a failed delivery report with status 5.1.1 produces a Pending automatic hard bounce and the address is suppressed at once; rejecting it removes the suppression but not the cancelled messages; an auto-reply produces an out-of-office; a plain human reply sets Reply received and chooses no outcome; the same UID read twice does nothing; a pending outcome older than 24 hours sends a reminder to the designated reviewer; a designated reviewer who is not an Operator of the business is refused.
12. Pacing: with two Queued messages the second goes out only after `NextSendAtUtc`; a restart between them does not shorten the gap.

## Requirement coverage

| Requirement | Where addressed |
|-------------|-----------------|
| 1 Gating | Access gating, `BusinessEnhancedModule`, seed 237 |
| 2, 3 Sender accounts and secrets | Sender accounts (flow 6), `SenderAccount`, `SenderPasswordProtector` |
| 4 Outreach profile | `OutreachProfile`, `OutreachProfileService`, footer in flow 4 |
| 5 Campaign configuration | `ProspectCampaign` columns, `CampaignOutreachService`, `CampaignLimit` |
| 6, 15 Dispatch eligibility and revalidation | Dispatcher claim transaction |
| 7, 8 Import and eligibility | Flow 1, `EligibilityService`, `ProspectEligibility` |
| 9 Ask AI prompt | Flow 11 |
| 10, 11, 12 Drafts, approval, lifecycle | Flow 2, state diagram, activity after Accepted |
| 13, 14 Concurrency, quotas | Lease, atomic claim, quota SQL |
| 16, 17 SMTP results and health | Send and result handling |
| 32 Jurisdiction compliance policy | `CompliancePolicy`, `CompliancePolicyService`, checks in approval and the claim transaction |
| 34 Reply mailbox, inbox reader, reviewed automatic outcomes | Flow 12, `ReplyMailbox`, `InboundMessage`, `OutcomeReviewer`, `InboxReaderService`, `OutcomeReviewService` |
| 33 Delivery failure log and retry policy | `SendAttempt`, `DeliveryFailureRule`, `DeliveryFailureService`, `DeliveryFailureActionService`, Delivery problems screen; phase D reader feeds the same rules |
| 18, 19 Format and headers | Flow 4 |
| 20, 21 Opt-out and suppression | Flow 5 |
| 22 Outcomes and follow-up | Flow 9 (outcomes in phase A, follow-ups in phase B) |
| 23, 24, 25 Dry-run, checklist, kill switches | Flows 7 and 8 |
| 26 Data protection tooling | Phase C: `OutreachRetentionService`, `SubjectAccessService` |
| 27 Reporting and groups | Flow 10 (Phase B) |
| 28 Assistant card | Flow 7 |
| 29, 30 UI, coding and errors | UI and coding standards, error handling |
| 31 Data Protection key ring | Flow 6, no persistence change |
| 1.8 to 1.18 Database-managed grants, gate coverage, administration page, platform host withdrawal | Access gating, flows 3 and 14, read-only `OutreachGateService`, `OutreachImportExtension`, `OutreachAdminController`, `DispatchChecks` |
| 12.13, 12.14 Cancellation on close, Exclude and Restore | Flow 9 note, `ProspectService` |
| 35 Email log | Flow 15, `OutreachMessageRepository.GetLogPageAsync` |
| 36 Live settings and Platform_Pause | Flow 16, `OutreachSettingsProvider`, `[dbo].[PlatformConfig]` |

## Design decisions and risks to confirm

1. **Random opt-out tokens instead of signed tokens.** Chosen so opt-out keeps working if the key ring is lost. Same security property, different mechanism. Say so if you prefer a signed token.
2. **New `MarketCode` column.** `ProspectCampaign.Market` is free text today, so a separate two-letter code column avoids breaking existing data.
3. **`CampaignLimit` table.** `BusinessAssistantSetting` holds one row per business and assistant, so per-campaign limits need their own table that follows the same repository pattern.
4. **No templates, no merge fields.** The research agent writes the final body and subject. The Portal adds the product link, Signature and footer. This removes a whole class of rendering errors. The Signature is plain text on the Sender_Account.
4a. **Approval is manual by default; Auto_Approve is opt-in.** It needs 30 messages approved manually in the business first, never applies to follow-ups, edited or revoked messages, and still passes every automatic check. The riskiest part of AI-written mail is a wrong or invented statement, which no automatic check can detect; this is why the first batch is always read by a person.
4b. **Compliance by Market policy, not by campaign.** A versioned Compliance_Policy per Market gates activation, approval and every send. One approved UK policy covers all UK campaigns. Until the Cyprus legal question and the other external documents are resolved, no policy can be approved and only Dry_Run to internal mailboxes works.
4c. **Reply and link opt-out together.** The footer offers both. A reply-based opt-out has no inbound integration, so the Operator records it as an Outcome the same day.
5. **Activity types (checked).** `[sales].[ActivityType]` already has 3 Email and 6 Note. Sent messages write type 3; opt-out, suppression and reply notes write type 6. No new type is needed, and the link back to the message is stored on `OutreachMessage.ProspectActivityId`, not on the shared table.
6. **Single instance assumption.** Restart recovery marks every `Sending` message claimed before process start as Unknown. The account lease protects against double sending if a second instance appears, but the restart rule is only exact with one instance.
7. **Certificate match.** Cert validation is strict by design; the account host must match the MailEnable certificate or Test connection fails.
8. **Client IP behind the proxy.** Rate limiting is only meaningful if forwarded headers are configured; verify in the first task of the opt-out work.
9. **Business days** exclude weekends only; UK bank holidays are handled by pausing manually (out of scope in the requirements).
10. **Failure reasons are data.** `DeliveryFailureRule` rows decide retries, suppression and sender pause per reason; unmatched replies fail safe and permanent classes cannot be given retries. Ambiguous results are outside the table by design.
11. **External gates remain open:** legal pages, lawyer review, key ring location and backup (Open Point 16), and the founder confirmations listed in the requirements Open Points.
12. **Go-live checks are recorded where they apply.** The legal part is the market's Compliance_Policy (computed), mail authentication and opt-out tests belong to the sender (one record serves every campaign that uses it, and is cleared automatically when the sender or profile settings change), and only the dry run is per campaign. A new campaign on a verified sender therefore needs just a dry run. The old "first batch of 30 approved" item became a computed counter that unlocks Auto_Approve, because an approved message is the only thing that can be sent anyway.
13. **Spacing is persisted.** A stored `NextSendAtUtc` replaces sleeping between sends, so cycles stay short, and kill switches, restarts and leases stay simple.
14. **Review before policy.** Messages can be approved while the legal review is open; nothing is sent until the Compliance_Policy of the Market is Approved. This lets the first 30 emails be read now.
15. **Automatic outcomes act first and are reviewed after.** Only three obvious cases are automatic (failed report, delayed report, automatic reply). Their safe effects (suppress a bad address, cancel a follow-up) apply at once, so an absent founder cannot cause a repeat mailing; review by the founder, designated reviewers and escalation catches mistakes. Reject undoes the suppression, not the cancellations.
16. **The reply mailbox is a setting per sender with three modes.** "Same as the sender" gives the reader the founder's whole inbox, so it only ever reads headers, never changes flags and stores no bodies. "Separate mailbox" isolates replies and bounces and can set Reply-To and the bounce address.
17. **Preview equals send.** `OutreachMessageComposer` builds the bodies for both the preview and the sender, so what the Operator approves is byte for byte what is sent.
18. **One action service for failure rules.** The dispatcher, a manual hard bounce and the phase D reader all apply a rule through `DeliveryFailureActionService`, so suppression, sender pause and the stop trigger behave the same on every path.
19. **Crucial operations are tested.** Pure decision logic sits in small classes without I/O (`OutreachMessageComposer`, `DeliveryFailureService.Classify`, `SmtpOutcomeClassifier`, `MessageStateGuard`, the time helpers) so it can be tested directly, and the dispatcher guarantees are tested against a real SQL Server because they depend on locking that an in-memory database cannot reproduce.
20. **Dry-run approvals carry over** to the real messages when nothing changed, with the count confirmed at the switch, so the same email is not reviewed twice (R23.11).

## Background: what was verified about the mail server

These facts shaped flow 12 and the phase D decisions.

- The MailEnable Standard edition lists SMTP, POP and IMAP (with IDLE) as included, so reading a mailbox over IMAP from the Portal works on the edition in use.
- MailEnable can also run a program on the mail server for each delivered message (a mailbox delivery event). That is a local program, not a webhook, and the mail server is not on the Portal host, so it is not used. Polling over IMAP needs nothing on the mail server and follows the same host and certificate rules as sending.
- Not verified and not relied on: reading mailbox files directly from disk and the MTA pickup event. Neither can work from another server.
- To be tested in a dry run before relying on it: that MailEnable keeps a different envelope sender (the optional bounce address of the separate reply mailbox) and delivers bounces to it.
- Bounces mostly arrive later as an email, not as the SMTP reply, which is why phase D exists and why, until then, the Operator records them by hand with a reason picked from the failure rules (R33.16).
- Verified on 15 Dec 2026 (first dry run): ports 587 and 465 both use implicit TLS (`SslOnConnect`); the certificate matches `mail.3inventors.com`; Gmail and Outlook report SPF, DKIM (d=chaplin.events) and DMARC pass for the chaplin.events sender, and the DKIM signature covers `List-Unsubscribe` and `List-Unsubscribe-Post`, which answers Open Point 11 for this domain. Outlook gave the message SCL 5 and delivered it only because the test mailbox trusts the domain, so inbox placement of a new sending domain is a go-live observation for item 4 (dry run passed), to be repeated with an Outlook mailbox that does not trust the domain.