# Implementation Plan: Cold Email Outreach Pilot

## Overview

The implementation language is C# (ASP.NET Core MVC 8, EF Core, MailKit and MimeKit) plus vanilla JavaScript, as set by `design.md`. `requirements.md` and `design.md` are the source of truth wherever this file differs.

The work is split into delivery phases, in this order:

- **Phase A1, first dry-run email** (tasks 1 to 13): the Ask AI prompt first, so research can start, then everything needed to send one approved email as a dry run to the founder's Gmail and Outlook mailboxes. This tests the risky parts early: TLS and certificate match, DKIM, headers, footer and the opt-out link.
- **Phase A2, ready for the first real batch** (tasks 12, 14 to 20): the opt-out page, the Super_Admin administration page (grants, senders waiting, compliance policies, live settings and the Platform_Pause), go-live recording, the Email log, the review queue, manual outcomes, kill switches and the assistant limits, delivery problems and suppression pages.
- **Phase A3, after the first 30 manual approvals** (task 21): Auto_Approve, Retry all eligible and the failure rules admin screen. None of these is usable or needed before the first batch.
- **Phase B, learning loop** (tasks 22 to 24): follow-ups and their review, attribution, campaign and regional group reports.
- **Phase C, data protection tooling** (task 25): retention job and subject access tool. Until it exists, data subject requests are handled by hand with the suppression table.
- **Phase D, inbox reader** (tasks 26 to 28): reply mailbox per sender, reply and bounce detection, reviewed automatic outcomes.

Real external sending stays impossible until a Super_Admin approves a Compliance_Policy, which depends on the external legal gates in the requirements Open Points. Dry_Run to internal test mailboxes works before that.

Database scripts are written by this plan and applied by the founder, as in earlier features. The checkpoints say when: 235 to 237 at task 3.4, 238 at task 3.6, 241 at task 14.1, 239 at task 23.2, 240 at task 26.2 (239 and 240 keep their reserved numbers although 241 is applied first). No script approves a policy or enables the assistant. Production needs 235 to 238 (and 241 once 14.1 ships) before the first deploy that contains this feature.

Each task registers the components it adds in `Program.cs`, so every task builds and its screens can be opened as soon as it is done. Task 19.1 only checks that nothing is missing.

Automated tests cover the crucial operations only (founder decision): the pure rules that decide what is sent, the failure classification, quota and time calculations, the message state guard, the dispatcher's claim, quota and once-only guarantees against a real SQL Server, and the opt-out, outcome and auto-approval rules. Tests live in `Portal.Tests` under `Unit/Outreach`, `PropertyBased/Outreach` (FsCheck) and `Integration/Outreach`. Integration tests follow `MigrationScriptIdempotencyTests`: they use `PORTAL_TEST_SQL_CONNECTION`, create and drop their own test database, apply migrations 235 to 238 (and later scripts as they are added), and skip cleanly with `[SkippableFact]` when no SQL Server is available. Everything else is verified by building after each task, by code review and by the manual scenarios in `.kiro/docs/scenarios/cold-email-outreach-testing.md` (task 19.3).

All new code follows the workspace rules: full table names with no aliases in SQL, parameters through `SqlParameter` with `?? (object)DBNull.Value`, `catch (Exception ex)` in every catch block (repositories rethrow with `throw;`), `AxGet` and `AxPost` prefixes on Ajax actions, BlockUI then SweetAlert2 on every fetch, no native `alert`, `confirm` or `prompt`, `CreatedAtUtc` on every table, `Is` or `Has` on every BIT column, and the MyChair layout rules (22px between filter and table cards, 15 rows per page).

## Tasks

- [x] 1. Foundations
  - [x] 1.1 Add the module key, options, enums and the alert interface
    - Add `PortalModules.ColdOutreach = "cold_outreach"` to `Portal.Infrastructure/Constants/PortalModules.cs` and to `All`
    - Create `OutreachOptions` (all keys of the design table, including the phase D keys) with validation that returns the list of missing or invalid keys, bind it in configuration with `EnableDispatcher` false and safe defaults, and add an `OutreachOptions` section to `appsettings.json` without any secret
    - Create the status and type enums used by the design (message status, sender account status, security mode, failure class, failure action, suppression key type and source, outcome type, review status, readiness item keys, market codes)
    - Create the `IOutreachAdminAlert` interface in `Portal.Infrastructure` (raise an alert by key with a short message; send an internal digest), so services can raise alerts before its implementation in task 9.2
    - _Requirements: 1.1, 13.3, 14.7, 14.8, 30.5_

- [x] 2. Research first
  - [x] 2.1 Extend the Ask AI prompt and the import template
    - Extend the client-side modal on `Views/Prospecting/Import.cshtml`: required Market selector, mandatory and optional research fields, the instructions of Requirement 9 (final plain text subject and body, no signature, footer, unsubscribe wording or links, role-based addresses, source URL, corporate subscriber evidence for UK), the personal data rule, and the SweetAlert2 warning when no market is selected
    - Add the six new columns to the downloadable import template (`TemplateHeaders` in `ProspectImportService`) so research files can be produced in the final format now; importing them is task 8.6
    - _Requirements: 7.5, 9.1 to 9.13_

- [x] 3. Database migrations for phase A
  - [x] 3.1 Create migration `235_CreateOutreachSchemaAndTables.sql`
    - Create `Portal.Database/Migrations/235_CreateOutreachSchemaAndTables.sql` beginning with `USE [Portal]` and `GO`, idempotent, with the `[outreach]` schema (new business module) and the phase A tables of the design: `BusinessEnhancedModule`, `SenderAccount`, `OutreachProfile`, `CompliancePolicy`, `CampaignLimit`, `CampaignTestMailbox`, `ReadinessItem`, `ProspectEligibility`, `OutreachMessage` (with the filtered unique Dispatch_Key index, supporting indexes, `RowVersion` and `ProspectActivityId`), `SenderDailyQuota`, `CampaignDailyQuota`, `Suppression` (with `OutcomeRecordId`), `OutcomeRecord` (including the auto-recorded and review columns for phase D), `SendAttempt`, `DeliveryFailureRule` (with the check constraint that permanent classes have `RetryCount = 0`) and `AuditEntry`
    - Every table has `CreatedAtUtc DATETIME NOT NULL DEFAULT GETUTCDATE()`, BIT columns prefixed `Is` or `Has`, foreign keys named `<Table>Id`
    - _Requirements: 1.3, 2.1, 4.1, 13.6, 14.1, 21.1, 29.11, 29.12, 29.14, 32.1, 33.1, 33.2_

  - [x] 3.2 Create migration `236_AlterProspectCampaignAndProspectForOutreach.sql`
    - Add to `[sales].[ProspectCampaign]` the columns `OutreachChannel` (default 1 Call), `SenderAccountId`, `OutreachProfileId`, `MarketCode`, `RegionLabel`, `MaxFollowUps`, `IsDryRun`, `IsOutreachPaused`, `IsAutoApprove`, `ActivatedByUserId`, `ActivatedAtUtc`, with foreign keys to the new tables, and leave the existing free-text `Market` column untouched
    - Add `NormalizedEmail` and the index `(BusinessId, NormalizedEmail)` to `[sales].[Prospect]` and back-fill it once from `Email`
    - _Requirements: 5.1, 5.3, 7.6_

  - [x] 3.3 Create migration `237_SeedColdOutreachModuleAndAssistant.sql`
    - Idempotently add the `cold_outreach` PlanFeature to the Enterprise plan following `Seed_PlanFeature_Sales.sql`, the Business_Grant (terms not yet accepted, `IsEnabled` 0) only for the 3 Inventors Limited business found by name, the `AssistantType` row `cold_outreach` and a disabled `BusinessAssistantSetting` row for that business
    - Seed the first Outreach_Profile (Chaplin Pro, 3 Inventors Limited, Republic of Cyprus, 18 Michael Karaoli, 2108 Aglantzia, Nicosia, Cyprus, privacy URL empty), a Draft UK Compliance_Policy (no US or FR, nothing Approved), and the seven Delivery_Failure_Rules of Requirement 33 criterion 11
    - _Requirements: 1.2, 1.11, 4.3, 28.1, 28.2, 32.7, 33.11_

  - [x] 3.4 Checkpoint - Apply migrations 235 to 237
    - The founder applies 235, 236 and 237 to the local database and runs each a second time to confirm idempotency, before any task reads or writes the new tables

  - [x] 3.5 Create migration `238_CreateOutreachLookupTables.sql` (founder review of the coded columns)
    - Every coded column becomes `<LookupTable>Id` with a static reference table (`Id`, `Name`) seeded with the C# enum values and a foreign key, following migration 228: `[sales].[OutreachChannelType]` and 17 tables in `[outreach]`
    - 235 to 237 use the final names, so a new database is created correctly; on a database created before, 238 renames the old columns. Every script stays re-runnable after 238
    - The old CHECK constraints and the filtered Approved-policy index block `sp_rename`, so 238 drops them first (only where the old column still exists) and re-creates them with the current 235/236 definitions; upgraded and fresh databases end with identical constraints
    - The C# enums and property names stay; EF maps the properties to the new column names with `HasColumnName`
    - _Requirements: 29.11 (schema conventions)_

  - [x] 3.6 Checkpoint - Apply migration 238
    - The founder applies 238 to the local and staging databases and runs it a second time; the last line reports 0 old column names and 18 lookup foreign keys

- [x] 4. Entities and EF mapping
  - [x] 4.1 Add the outreach entities and register them
    - Create entity classes under `Portal.Infrastructure/Entities/Outreach/` for every phase A table, add the new properties to `ProspectCampaign` and `Prospect`, and register the DbSets and `OnModelCreating` configuration in `PortalDbContext.cs` the way `BusinessAssistantSetting` is registered (no tenant query filter, because the dispatcher runs without a tenant)
    - Build `Portal.Infrastructure`
    - _Requirements: 29.1, 29.11_

- [x] 5. Repositories
  - [x] 5.1 Implement the gating, policy, profile and audit repositories
    - Create raw-SQL repositories following `BusinessAssistantSettingRepository` for `BusinessEnhancedModule`, `CompliancePolicy` (one Approved version per market), `OutreachProfile` and `AuditEntry` (insert and select only, no update or delete method)
    - Every method takes an explicit `businessId` and filters on it
    - _Requirements: 1.3, 4.1, 11.9, 26.14, 32.1, 32.2_

  - [x] 5.2 Implement the sender account, readiness, limits and quota repositories
    - `SenderAccountRepository` (save with approval reset, status changes, lease acquire and release, `NextSendAtUtc`), `ReadinessItemRepository`, `CampaignLimitRepository` (same Get, GetAll and Upsert pattern), `CampaignTestMailboxRepository`, and the quota reserve and release SQL for `SenderDailyQuota` and `CampaignDailyQuota` exactly as in the design
    - _Requirements: 2.1, 2.14, 13.5, 14.1, 14.3, 14.4, 24.2, 28.13_

  - [x] 5.3 Implement the message repository
    - `OutreachMessageRepository`: insert with duplicate Dispatch_Key mapped to a typed exception, every status update with the expected current status in the `WHERE` clause and checked against the state guard of task 6.4, the atomic Queued to Sending claim, due-message pick with `UPDLOCK, READPAST`, cancel-by-scope methods (business, campaign, sender, address, domain, prospect) used by the kill switches and opt-out, `RowVersion` checks, Unknown reconciliation and the Retry and Re-send methods
    - _Requirements: 11.2, 12.11, 13.6, 13.7, 13.8, 25.3, 30.3, 33.13_

  - [x] 5.4 Implement the suppression, eligibility, outcome, attempt and rule repositories
    - `SuppressionRepository` (address or exact domain match, unique key), `ProspectEligibilityRepository`, `OutcomeRepository`, `SendAttemptRepository` (append only), `DeliveryFailureRuleRepository`, plus the prospect lookups needed for duplicate checks by `NormalizedEmail`
    - Build `Portal.Infrastructure`
    - _Requirements: 7.8, 7.9, 21.1, 21.3, 22.2, 33.1, 33.2_

- [x] 6. Pure decision logic
  - [x] 6.1 Implement content, address and text helpers and the composer
    - Create the helpers with no I/O: Content_Hash (SHA-256 of subject, newline, body with normalised line endings), email normalisation and format validation, free webmail domain check, role-based or named local part classification, detection of links, web addresses and email addresses in subject or body, subject and body length limits, and `OutreachMessageComposer`, the pure assembly of the plain text and minimal HTML bodies in the order of Requirement 18 criterion 4, used by both the preview and the sender
    - _Requirements: 7.6, 8.9, 8.10, 10.4, 10.5, 18.2, 18.4, 18.6, 18.8_

  - [x] 6.2 Implement `DeliveryFailureService.Classify` and rule validation
    - Match active rules first by enhanced status code, then reply code, then text pattern, highest priority first, with rules loaded once per cycle; return the matched rule or an unclassified result that fails safe with zero retries; reject saves that give a permanent class a retry count or exceed the platform maximum; parse the enhanced status code from reply text
    - Pure, no I/O; applying a rule's action is task 8.7
    - Ambiguous outcomes never reach this service
    - _Requirements: 33.2, 33.3, 33.4, 33.5, 33.6, 33.10_

  - [x] 6.3 Implement time, window, limit and backoff helpers
    - Local date in an IANA time zone, send window check from the days mask and local start and end, effective daily limit as the lowest of the account cap, campaign limit and platform ceiling, next business day calculation (Monday to Friday, no holiday calendar), and the exponential backoff schedule with its cap
    - _Requirements: 14.5, 14.6, 14.14, 14.15, 16.4, 22.9_

  - [x] 6.4 Implement the SMTP outcome classifier and the message state guard
    - `SmtpOutcomeClassifier`: a pure mapping from the step reached and the exception or reply (connect, TLS, authentication, sender, recipient, data, after data) to Accepted, demonstrably unaccepted, rejected or ambiguous, so that anything after message data started is ambiguous and never retried
    - `MessageStateGuard`: the allowed Message_Status transitions of the design's state diagram plus the explicit Operator actions (Unknown reconciliation, Retry, Re-send), used by the repository before every status update
    - _Requirements: 12.1, 12.11, 16.3, 16.4, 16.6, 16.7, 33.6_

- [x] 7. Tests for the decision logic
  - [x] 7.1 Write tests for the composer, Content_Hash and text checks
    - `PropertyBased/Outreach/OutreachComposerPropertyTests`: for any subject, body, signature and complete profile, the composed text contains every footer element of Requirement 18 criterion 6, exactly one product link and exactly one opt-out link, in the order of criterion 4, and the HTML and plain text parts carry the same links and footer text
    - Content_Hash is identical for the same text with CRLF or LF line endings and differs when one character of the subject or body changes
    - Any subject or body containing a URL, a bare domain such as `example.co.uk` or an email address is rejected by the text check; plain prose is accepted
    - Email normalisation is idempotent; free webmail domains are blocked; role-based classification of `info@`, `sales@` and named addresses is correct
    - _Requirements: 7.6, 8.9, 8.10, 18.4, 18.6, 18.8, 18.9_

  - [x] 7.2 Write tests for the failure rule classification
    - `PropertyBased/Outreach/DeliveryFailureClassifyPropertyTests`: for any rule set and any reply, a matched rule of class Permanent recipient or Permanent policy never yields a retry; a reply that matches no rule yields Failed with zero retries and the unclassified flag; an enhanced code match wins over a reply code match, which wins over a text match, and the highest priority wins within a level
    - Unit tests with the seven seed rules: 550 5.1.1 is address does not exist with Suppress address and hard bounce; 452 4.2.2 is mailbox full with one retry after 24 hours; 535 is authentication with Pause sender; 554 5.7.1 is policy with Pause sender
    - Rule validation rejects a retry count on a permanent class and a count above the platform maximum
    - _Requirements: 33.3, 33.4, 33.5, 33.11_

  - [x] 7.3 Write tests for the SMTP outcome classifier and the state guard
    - `PropertyBased/Outreach/SmtpOutcomePropertyTests`: for any failure at or after the data step, the result is ambiguous (Unknown) and no retry is produced; failures before data are demonstrably unaccepted; a successful send is Accepted
    - `PropertyBased/Outreach/MessageStateGuardPropertyTests`: from Accepted, Failed, Unknown or Cancelled no transition to Draft, Approved, Queued or Sending is allowed except the named Operator actions; Queued to Sending is the only way into Sending
    - _Requirements: 12.11, 16.3, 16.7, 33.6_

  - [x] 7.4 Write tests for time, window, limit and backoff helpers
    - The local date in Europe/London changes at local midnight, including on the two daylight saving change days; the send window accepts 09:00 and rejects 16:00 when the end is 16:00 and rejects Saturday with the Monday to Friday mask
    - The effective daily limit is always the minimum of the three values and never above the platform ceiling (property test)
    - Business days skip Saturday and Sunday; the backoff doubles from the start value and never exceeds the cap
    - _Requirements: 14.5, 14.6, 14.14, 14.15, 16.4, 22.9_

  - [x] 7.5 Checkpoint - Run the decision logic tests
    - Run `dotnet test Portal.Tests --filter FullyQualifiedName~Outreach` and fix every failure before continuing
- [x] 8. Core services
  - [x] 8.1 Implement the gate service and access attribute
    - `OutreachGateService.IsEntitledAsync` using the tenant-less `IsModuleInPlanAsync(businessId, module)` and the enabled grant, Super_Admin grant management with recorded terms acceptance, and `OutreachAccessAttribute` applied together with `[ModuleAccess(PortalModules.Sales)]`, returning the not-available page or a JSON failure
    - _Requirements: 1.4 to 1.10, 1.12, 29.13_

  - [x] 8.2 Implement sender accounts, secrets and connection test
    - `SenderPasswordProtector` with the purpose string `Outreach.SenderPassword.v1` and a decrypt method used only by the mail sender, the connection test and the phase D IMAP client; `SenderAccountService` with all validation rules, approval, approval reset on security-relevant edits, pause and resume with reasons, the Signature field, change auditing and the clearing of readiness item 2 on sender changes; a connection test that connects, validates the certificate, authenticates and disconnects with a 30 second limit and no fallback
    - Decryption failure sets Failing, alerts administrators through `IOutreachAdminAlert` and aborts
    - _Requirements: 2.1 to 2.18, 3.1 to 3.10, 24.9, 31.1 to 31.5_

  - [x] 8.3 Implement profile, compliance policy and readiness services
    - `OutreachProfileService` (validation, completeness check for activation, registration number read from `BusinessProfile`, revocation of approvals on edit, clearing readiness item 3 on opt-out related edits), `CompliancePolicyService` (create, approve with document references and confirmation, suspend, supersede, Super_Admin only, audit entries), and `ReadinessService` (four items computed per campaign, record and clear with reason, permission check for Super_Admin or the founder user)
    - _Requirements: 4.1 to 4.12, 24.1 to 24.12, 32.1 to 32.9_

  - [x] 8.4 Implement the suppression service
    - `SuppressionService`: match by normalised address or exact domain (not subdomains), create with source and optional `OutcomeRecordId`, Super_Admin removal with a reason of 1 to 500 characters and an audit entry, and the cancel-unsent-messages call for a new entry; used by approval, import, the dispatcher, opt-out and outcomes
    - _Requirements: 21.1 to 21.8, 21.12, 21.13_

  - [x] 8.5 Implement campaign email configuration
    - `CampaignOutreachService`: channel, sender, profile and market validation, activation rules (Compliance_Policy of the market, profile completeness, sender Active), dry-run switch with the readiness check and approval carry-over count, test mailboxes (1 to 5, never a prospect address), Campaign_Limits validation against the platform ceilings, region label, and the registration number warning
    - Auto_Approve is phase A3 (task 21.1); here the switch stays off and is rejected
    - _Requirements: 5.1 to 5.19, 23.4, 23.5, 23.9, 23.10, 23.11, 28.15, 28.16_

  - [x] 8.6 Implement eligibility and the import extension
    - `EligibilityService` (the six conditions, free webmail block, role classification, verification with page URL, clearing verification on changes) and the import extension called by `ProspectImportService`: reading the six columns, `NormalizedEmail`, recipient and company duplicates, suppression check, draft creation for sequence 1 and 2, preview columns (including link detection), re-import rules, and rejection of unreadable files
    - Preserve the existing `ExcelParser.ParseProspects` contract and the behaviour for files without the new columns
    - In Outreach Body and Follow-up Body convert `<br>` (any case, with or without a slash) to a line break before storing, because the Ask AI prompt (task 2.1) asks for `<br>` between paragraphs when the AI returns a Markdown table
    - Preview and confirm share one per-sequence decision (create, replace, keep, conflict, none), so the confirm writes exactly what the preview showed; the confirm runs inside the import transaction. A follow-up draft needs a first email and a campaign with `MaxFollowUps` 1. Blank eligibility cells keep the stored values
    - _Requirements: 7.1 to 7.17, 8.1 to 8.11, 21.5_

  - [x] 8.7 Implement the failure rule action service, the campaign pause and the stop trigger
    - `DeliveryFailureActionService`: apply a matched rule (Suppress address through `SuppressionService` with the hard bounce source and cancellation of the other unsent messages to the address; Pause sender through `SenderAccountService` with the rule name as reason; admin alert through `IOutreachAdminAlert`), and evaluate the "2 hard bounces in the first 20 sends" trigger
    - Create here the campaign pause method (sets `IsOutreachPaused`, records user or system, time and reason, and cancels the campaign's Draft, Approved and Queued messages in one transaction); the stop trigger and the kill switch in 17.2 both use it
    - _Requirements: 21.11, 25.3, 25.11, 33.7, 33.8_

  - [x] 8.8 Implement approval checks and the message service
    - `ApprovalCheckService` (eligibility minus the approval itself, suppression, signature and footer elements, research source, no links or addresses, opt-out buildable, length limits) and `OutreachMessageService` (edit with `RowVersion` and `IsManuallyEdited`, manual approve with audit entry and policy version, revoke, revoke on dependency change, Unknown reconciliation, single-message Retry, correct address, re-send)
    - Manual approval handles initial messages only; a follow-up is approved only through the Follow_Up_Review of task 22.1, so until then follow-ups stay Draft
    - Approval does not require an Approved policy; sending does
    - _Requirements: 10.1 to 10.15, 11.1 to 11.10, 12.1, 12.11, 16.8, 16.9, 33.13, 33.15_

  - [x] 8.9 Write tests for eligibility and approval checks
    - The decisions are pure (`EligibilityService.Evaluate`, `ApprovalCheckService.Check`), so the tests call them directly instead of mocking repositories; the empty policy version is checked on SQL (`Approve_WithoutApprovedPolicy_StoresNoPolicyVersion`) and exact-domain suppression by the existing suppression SQL test
    - `Unit/Outreach/EligibilityServiceTests` and `Unit/Outreach/ApprovalCheckServiceTests`: each eligibility condition missing is reported by name; a free webmail address, an unlisted legal status or a suppressed address or domain (but not a subdomain) blocks approval; a missing Signature, footer element or research source blocks approval; text with a link blocks approval; approval succeeds with a Draft UK policy and stores the policy version as empty; a follow-up cannot be approved through manual approval
    - _Requirements: 8.1, 8.3, 8.9, 8.11, 10.15, 11.1, 11.7, 11.8, 18.7, 18.8, 21.3_

  - [x] 8.10 Checkpoint - Build and run the outreach tests

- [x] 9. Message builder, mail sender and alerts
  - [x] 9.1 Implement the message builder and mail sender
    - `OutreachMessageBuilder` in `Portal.Web/Services/Outreach`: a MimeKit message built from the bodies of `OutreachMessageComposer` (one plain text part and an optional minimal HTML part in multipart/alternative), from and Reply-To from the sender, Message-ID from the sender domain with `MimeUtils.GenerateMessageId`, follow-up In-Reply-To and References, List-Unsubscribe and List-Unsubscribe-Post, dry-run recipients and tokens
    - `OutreachMailSender` with MailKit: strict TLS and no fallback, 30 second timeouts, a connect and authenticate phase separate from the send phase, mapping every outcome through `SmtpOutcomeClassifier`, redaction of credentials from the reply text, and a `SendAttempt` for every attempt
    - Done as: the sender decrypts the password, tracks the last step the server confirmed (sender, every recipient) so a failure is placed before or after the data, and returns `OutreachSendResult` (step, reply code, redacted text, classified outcome). The `SendAttempt` row is written by the dispatcher in 10.2, because its decision (retry scheduled, failed) and rule id come from `DeliveryFailureService`, which the sender does not know
    - Build `Portal.Web`
    - _Requirements: 16.1 to 16.7, 16.10, 18.1 to 18.9, 19.1 to 19.7, 23.1, 23.2, 33.1_

  - [x] 9.2 Implement the outreach admin alert service (done early with task 8, because Development validates DI at startup)
    - `OutreachAdminAlertService` in `Portal.Web/Services/Outreach` implementing `IOutreachAdminAlert` with the pattern of `NotificationAdminAlertService`: recipients from the PlatformConfig key `AdminNotificationRecipients`, a high-severity log entry for the SystemLogs viewer, internal email through the existing `IEmailSender` (Notifications department), and a throttle timestamp per alert key in PlatformConfig; no secret or message body in any alert
    - _Requirements: 3.10, 11.10, 14.8, 17.4, 26.13_

  - [x] 9.3 Write tests for the message builder
    - `Unit/Outreach/OutreachMessageBuilderTests`: the Message-ID domain equals the sender's from-address domain and never the machine name; the stored Message-ID equals the header; a follow-up has In-Reply-To and References set to the initial Message-ID and the same subject, and has neither header when the initial has no Message-ID; List-Unsubscribe has exactly one https URL and one mailto and List-Unsubscribe-Post is `List-Unsubscribe=One-Click`; a dry-run message is addressed only to the test mailboxes
    - _Requirements: 19.1 to 19.5, 23.1_

- [x] 10. Dispatcher
  - [x] 10.1 Implement the claim transaction and quota reservation
    - Done as: the re-checks are the pure `DispatchChecks.Evaluate` (Infrastructure), used for promotion and inside the claim; `OutreachDispatchService` lives in `Portal.Web` because it builds and sends with MimeKit. A held message records its check names in `StatusReason`; a reached daily limit also delays the next pick to the next local midnight
    - In `OutreachDispatchService`: lease acquire and release, send window and `NextSendAtUtc` checks, promotion of Approved messages that meet the conditions of Requirement 6, and the claim transaction: all re-checks of Requirement 15 including policy and disclosure checks, permanent versus temporary failures, quota reservation on the account and campaign counters with the kept-quota rule for requeued messages, and the atomic Queued to Sending claim, all in one transaction
    - Dry-run messages skip the quota, the go-live items and the policy check
    - _Requirements: 6.1 to 6.8, 12.10, 13.4, 13.5, 13.8, 13.9, 14.1 to 14.9, 14.14, 14.15, 15.1 to 15.9_

  - [x] 10.2 Implement sending and result handling
    - Build with `OutreachMessageBuilder` (an `OutreachBuildException` sets Failed with its reason and sends nothing), store the Message-ID on the row before sending, send through `OutreachMailSender` (`IsPasswordUnavailable` follows the decryption-failure path), and write one `SendAttempt` per attempt with the decision and rule id; map the outcome: Accepted in one atomic update; demonstrably unaccepted classified by `DeliveryFailureService.Classify` with retry scheduling by the rule's backoff and kept quota; Failed with quota release; ambiguous to Unknown with quota consumed and no retry; rule actions through `DeliveryFailureActionService`; the failure counter rule that ignores Permanent recipient failures and auto-pause at the threshold; rendering and decryption failures as in the design
    - _Requirements: 3.10, 14.3, 14.4, 16.1 to 16.7, 17.1 to 17.6, 30.6, 30.7, 33.4, 33.9, 33.18_

  - [x] 10.3 Implement the after-acceptance writes
    - Done as: `OutreachAfterAcceptanceService`, retried inline 3 times and again by the restart recovery; the follow-up due date (R14.16) is left to the follow-up review of task 22, which owns sequence 2
    - In one transaction after Accepted: the `ProspectActivity` of type 3 written only while `OutreachMessage.ProspectActivityId` is empty, the column set, and `Ready` to `Contacting` for sequence 1; retries of the activity write without resending; assistant activity log entries without body or secrets; nothing for dry-run messages
    - _Requirements: 12.2 to 12.6, 23.7, 28.11_

  - [x] 10.4 Implement the hosted dispatcher service
    - Done as: a disabled Cold Outreach assistant holds sending (R15.3, R25.8); the cancellation on disable belongs to the assistant switch itself (R28.7, task 11). Paused accounts are not loaded, and their messages were already cancelled by the pause
    - `OutreachDispatcherBackgroundService`: disabled unless `EnableDispatcher` and valid options, restart recovery that sets `Sending` messages claimed before process start to Unknown before anything else, parallel accounts bounded by `MaxParallelAccounts` and serial per account, per-account try and catch, cancellation of unsent messages for lost entitlement, ended campaigns and paused accounts, and a clean skip when the database cannot be read
    - _Requirements: 1.13, 1.14, 2.15, 6.4, 13.1 to 13.3, 13.10, 13.11, 30.4, 30.5_

  - [x] 10.5 Write integration tests for the dispatcher guarantees
    - Also covered: two dispatcher instances on one account send once (lease), a hard bounce at submission, a retried connection failure that keeps its quota, and a message held by a Draft market policy
    - `Integration/Outreach/DispatcherClaimIntegrationTests` against SQL Server (skippable, own test database with 235 to 238 applied by `OutreachSqlFixture`), with the SMTP sender replaced by a fake:
      - two workers claiming the same Queued message concurrently: exactly one gets it
      - concurrent reservations never take the account or campaign counter above its limit, and the lowest limit wins
      - a second insert with the same Dispatch_Key is rejected; a dry-run row does not block the real one
      - a message left in Sending is set to Unknown by restart recovery and is never claimed again
      - after Accepted, the `ProspectActivity` exists exactly once even when the after-acceptance write runs twice
      - a message whose address was suppressed after queueing is Cancelled and never handed to the sender
      - an ambiguous fake outcome leaves the message Unknown, the quota consumed and no retry scheduled
    - _Requirements: 12.2, 13.5, 13.6, 13.8, 13.10, 14.1, 14.3, 15.1, 16.7, 21.7_

  - [x] 10.6 Checkpoint - Build and run the outreach tests

- [x] 11. Pages for the first dry run
  - [x] 11.1 Create the sender account and profile pages
    - Done as: `/Outreach/Senders` (senders and profiles on one page, modals for edit), linked from the Campaigns page for entitled businesses only
    - `OutreachController` with `Ax*` actions and views under `Views/Outreach/`: sender accounts list and edit (write-only password, Signature, test connection, approve, pause with reason) and outreach profile edit, following mockup tab 1 and the layout standards
    - _Requirements: 2.4, 3.1 to 3.10, 4.1 to 4.12, 29.1 to 29.10_

  - [x] 11.2 Create the campaign email settings and the prospect Email outreach section
    - Done as: `/Outreach/Campaign/{id}` (status strip, configuration, activation, policy status, test mailboxes, dry-run switch with preview, read-only go-live checklist) and the `ProspectEmailOutreach` view component on the prospect page instead of a partial, so it loads its own data and renders nothing for call campaigns. Drafts are created by the import only; there is no "write a new email" action yet
    - Campaign email settings (channel, market, region, sender, profile, read-only limits, compliance policy status, dry run and test mailboxes) following mockup tab 3, and the prospect page partial `_EmailOutreach.cshtml` with eligibility conditions, address verification, editable draft, exact preview from the composer, approve and revoke, and delivery status, following mockup tab 4
    - _Requirements: 5.1 to 5.19, 8.4, 8.5, 8.7, 10.1 to 10.5, 11.1 to 11.7, 23.3_

  - [x] 11.3 Add the basic assistant enable and disable
    - Done as: `ColdOutreachAssistantService` (enable needs an approved active sender; disable and the cancellations in one transaction, audited with the count), card on the Digital Assistants page for entitled businesses
    - The Cold Outreach card on the Digital Assistants page, hidden for non-entitled businesses and disabled by default, with enable (sender check) and disable (one transaction that cancels Draft, Approved and Queued messages); the limits screen and the full metrics come in task 17.1
    - _Requirements: 28.1 to 28.9_

- [x] 12. Opt-out
  - [x] 12.1 Implement the opt-out service and the public page
    - Done: `OptOutService` (Infrastructure), `OptOutController` at `/o/{token}` (anonymous, no antiforgery cookie, nonce from a time-limited data protector bound to the token), standalone view `Views/OptOut/Index.cshtml` (no layout, scripts, external fonts or cookies; `no-store`, `no-referrer`, `noindex`), rate limit policy `outreach-optout` keyed on `CF-Connecting-IP` behind Cloudflare and the connection address otherwise. Decisions: the domain box never suppresses a free webmail domain; the token's own prospect always gets the timeline Note (type 6, sentiment Negative, so it shows as a stop point), plus every prospect whose unsent mail was cancelled; an expired nonce shows the form again with a fresh nonce and records nothing; the neutral page shows the configuration-only `OutreachOptions:OptOutContactEmail` (an invalid link names no business) and always the "reply to the email" instruction; a dry-run page says it records nothing
    - `OptOutService` using `SuppressionService` (token lookup, one transaction for address and optional domain suppression, cancellation of unsent messages, `ProspectActivity` notes of type 6, dry-run tokens writing nothing)
    - `OptOutController` (`[AllowAnonymous]`, no cookies), GET shows the confirmation page and records nothing, POST records, repeated POST shows the same result, neutral page for every invalid token, a cookie-less time-limited confirmation nonce, and a fixed-window rate limiter per client address; standalone layout view without analytics
    - Verify that forwarded headers give the real client address behind the proxy before relying on the rate limit
    - _Requirements: 20.1 to 20.15, 23.8_

  - [x] 12.2 Write tests for the opt-out rules
    - Done as SQL integration tests (`Integration/Outreach/OptOutIntegrationTests`), since the cascade is SQL: GET writes nothing; POST suppresses the address, cancels unsent, leaves Sending alone and notes the prospect once; a repeat creates nothing; the domain box suppresses exactly the domain (not subdomains) and notes each affected prospect; free webmail domain refused; dry-run writes nothing; every malformed and unknown token gets the same neutral result; a reason is cut to 500 characters. Not covered by an automated test: the rollback on a failed save, the nonce and the rate limit (controller level), which are in the manual check list
    - `Unit/Outreach/OptOutServiceTests` with Moq repositories: GET never writes; POST creates one address entry and, when chosen, one domain entry; a repeated POST creates nothing new and returns the same result; a dry-run token writes nothing; an invalid or malformed token returns the same neutral result as any other invalid token; a failed save rolls back and returns the error result without the confirmation; an invalid nonce records nothing
    - _Requirements: 20.3, 20.5, 20.7, 20.11, 20.12, 20.15, 23.8_

- [x] 13. Checkpoint - Milestone: first dry-run email
  - Build, run the outreach tests, then with the founder: create the sender account and approve it, record a test connection, set the profile, import one research row (or edit one prospect), approve its email, switch the campaign to dry run with Gmail and Outlook test mailboxes, enable the assistant and `EnableDispatcher` locally, and check the received email: TLS and certificate, DKIM and SPF results, Message-ID domain, List-Unsubscribe, footer text and the opt-out link and page
  - Done 15 Dec 2026 for the sending path: one dry-run email accepted at 12:48 UTC and received in Gmail and Outlook with SPF, DKIM and DMARC pass, Message-ID on chaplin.events, List-Unsubscribe with https and mailto plus One-Click. Outlook scored it SCL 5 (delivered only through the mailbox's trusted-sender list), so inbox placement for a new domain is an open go-live observation. The opt-out link and page remain for task 12
  - Done alongside (R12.13, R12.14): Exclude and Restore on the prospect working list; unsent emails are cancelled at once when a prospect becomes Disqualified or Converted; the prospect page returns to the card being edited after a reload

- [x] 14. Go-live, administration and Email log (order decided by the founder: 14.1, 14.2, 14.3, 14.4, 14.5, 14.6)
  - [x] 14.1 Create the Super_Admin administration page (senders waiting) and gate the email module on the grant records
    - Founder decision: Business_Grants are records in `[outreach].[BusinessEnhancedModule]` maintained in the database; no grant screen, no write path, no code for a particular business. `IOutreachGateService` is read-only and counts a row as enabled only with terms acceptance recorded
    - Done as: `/Admin/Outreach` (`OutreachAdminController`, `OutreachAdminService`, `Views/OutreachAdmin/Index.cshtml`, `wwwroot/js/outreach/outreach-admin.js`, "Cold Outreach" entry in the Super Admin menu) with the cross-business list of senders waiting for approval and Approve
    - Gate coverage checked (R1.12): outreach pages and endpoints, prospect email section, Campaigns page links, assistant card and actions were already gated; added the import gate (`OutreachImportExtension` writes no drafts or eligibility fields without it)
    - Dispatcher reacts to changed rows in `PrepareCycleAsync`: a disabled or missing grant cancels unsent messages (existing); a withdrawn platform host pauses the business's senders on that host through `SenderAccountService.PauseAsync` (one transaction per sender, retried next cycle on failure); resume is rejected while withdrawn; `DispatchChecks` holds messages through such a sender
    - Migration `241_AddSenderAccountLastTestPassed.sql` (`IsLastTestPassed BIT NOT NULL DEFAULT 0`, back-filled to 1 for Active accounts), the connection test stores it, a connection change clears it with the test result and time, and `ApproveAsync` requires it; 241 added to `OutreachSqlFixture`. The founder applies 241 locally and runs it twice
    - Tests: `Integration/Outreach/OutreachAdministrationIntegrationTests` (gate needs an enabled row with terms and the plan; SQL-disabled grant cancels unsent and leaves Sending; SQL-withdrawn platform host pauses only its senders, with rollback; passed-test approval), `OutreachImportSqlTests` (no email data without the gate), `Unit/Outreach/DispatchChecksPlatformHostTests`
    - _Requirements: 1.3, 1.4, 1.8 to 1.18, 2.6, 2.9, 2.10, 2.14, 2.19_
  - [x] 14.2 Record go-live items on the campaign settings page
    - Done as: `AxPostRecordGoLiveItem` and `AxPostClearGoLiveItem` on `OutreachController` (the sender items use the campaign's current sender, resolved on the server), Mark complete with an optional note and Clear with a required reason on items 2 to 4 and the DKIM note, shown only when `ReadinessService.CanRecord` is true; completed-by names, scope badges ("applies to every campaign on this sender"), and the stop-trigger panel; `outreach-campaign.js?v=4`. Tests: `Integration/Outreach/GoLiveChecklistIntegrationTests` (permission and founder user, no double completion, clear needs a reason, overall complete only with all four and item 1 from the policy, a sender host change clears item 2)
    - Record and Clear (with reason) for items 2 to 4 through the existing `ReadinessService` (task 8), shown only to a Super_Admin or `FounderUserId`, with scope badges, the DKIM note (recordable for chaplin.events, see Open Point 11) and the stop-trigger panel, following mockup tab 3; replace the "buttons come with task 14" note on the campaign page
    - _Requirements: 19.8, 19.9, 24.1 to 24.12, 25.10_

  - [x] 14.2a Show why an approved email has not been sent yet (founder decision: before 14.3)
    - Done as: `OutreachSchedule.NextWindowOpeningUtc`, the pure `OutreachWaitingReasons.Describe` (Infrastructure), `OutreachDispatchService.DescribeWaitingAsync` (loads the same check input as the claim and runs `DispatchChecks.Evaluate`, read-only), shown in the prospect email section's Delivery status for Approved and Queued messages in place of the last recorded reason. The Platform_Pause input is in place for task 14.5. Tests: `Unit/Outreach/OutreachWaitingReasonsTests` (next window across evening, weekend, early morning, inside, British summer time and no day; order and wording of the lines; permanent blockers, changed text, pending sender, held message)
    - On the prospect email section, for a message in Approved or Queued, a live "Waiting:" or "Ready" line computed on page load from current data, read-only: dispatcher switch, send window with the next opening time (sender local and UTC), sender status, assistant, campaign status, activation and pause, dry run without test mailboxes, and for real messages the market policy and the go-live checklist; every failing condition listed, most important first
    - Reuse `DispatchChecks` and `OutreachSchedule` (one service method that turns the check result plus the window and dispatcher state into ordered lines), so the page and the dispatcher never disagree; the same method feeds the Reason column of the Email log in 14.3 for Approved and Queued rows
    - Out of scope: errors that only appear while sending (they stay Failed or Unknown), and whether the dispatcher loop is actually alive (a "last cycle ran at" timestamp is a possible follow-up)
    - Unit tests on the order and wording of the lines and the next-window calculation
    - _Requirements: 6.6, 6.8, 14.6, 15.3_

  - [x] 14.3 Create the Email log
    - Done as: `/Outreach/EmailLog` (server-rendered list with query-string filters, so a filtered view can be bookmarked; instead of the planned `AxGetEmailLog`), `AxGetEmailLogDetail` for the details dialog, `EmailLogRepository` (page with count, filter options, open counts, accepted since), `Portal.Web/Services/Outreach/EmailLogService` (live reason from `OutreachDispatchService.DescribeWaitingAsync` for Approved and Queued rows, accepted today per sender local day, history from the stored timestamps), `Views/Outreach/EmailLog.cshtml`, `wwwroot/js/outreach/outreach-email-log.js`; menu entry "Email Log" below Prospect Activity with the entitlement cached 60 seconds in `ModuleNavigationViewComponent`, and an "Email log" button on the Campaigns page. Tests: `Integration/Outreach/EmailLogIntegrationTests` (business isolation, newest first, names and test mailbox count, status, type and date filters, literal search wildcards, paging, open counts)
    - `OutreachController.EmailLog`, `AxGetEmailLog` (filters, 15 rows per page) and `AxGetEmailLogDetail` (attempts, approval, history), `OutreachMessageRepository.GetLogPageAsync`, the four summary figures, and the menu entry in Opportunities below Prospect Activity for Entitled_Businesses only, with the entitlement cached for 60 seconds; following mockup tab 11
    - _Requirements: 35.1 to 35.9_

  - [x] 14.4 Create the compliance policy section of the administration page
    - Done as: a "Compliance policies" section on `/Admin/Outreach`, one table per business that has a grant row, with New policy (market, references, note; a market with a policy gets the next version), Edit (Draft), Approve (Draft or Suspended; three required ticks, checked again in `AxPostApprovePolicy`), Suspend (Approved) and Retire (Draft or Suspended, sets Superseded); `outreach-admin.js?v=3`. Approver names resolve within the Super_Admin's own business, others show "Unknown user". Test: `GoLiveChecklistIntegrationTests.PolicyRules_References_Confirmation_Supersede_AndSuspend`
    - Page over the existing `CompliancePolicyService` (task 8): per business and Market, create Draft (a new version is a new Draft), edit references and note, approve with the three ticks (all required, sent as the one launch-gate confirmation) and non-empty references, suspend; approving supersedes the previous Approved version in the same transaction; audit per change is already in the service
    - _Requirements: 32.1 to 32.9_

  - [x] 14.5 Implement live Outreach_Settings and the Platform_Pause
    - Done: `OutreachLiveSettings` (pure: definitions, bounds, merge, whole-save validation), `OutreachSettingsService` (Infrastructure: page data, save with one audit entry per changed key, pause and resume with a 1 to 500 character reason; audit EntityType "OutreachSettings", BusinessId NULL), `OutreachSettingsProvider` (Web singleton, implements `IOutreachSettingsCache`: 60 second cache, first use waits, later requests refresh in the background, a save or pause refreshes at once; an invalid stored value is ignored and raises one alert per distinct problem set; an unreadable table keeps the last good settings and retries after 15 seconds). `OutreachOptions` is now scoped from the provider; a dispatcher cycle reads one snapshot and passes it to every account scope through `OutreachOptionsSnapshot`; the background service reads its own switch, poll and parallelism from `IOptions`. `PrepareCycleAsync` returns no accounts and runs no cancellation sweep while paused; the waiting line shows the pause. Keys: `Outreach.<Property>`, `Outreach.IsSendingPaused`, `Outreach.SendingPaused{Reason,ByUserId,AtUtc}`, `Outreach.SendingResumed{Reason,ByUserId,AtUtc}`. Settings section and the pause switch on `/Admin/Outreach` (partial `_OutreachSettings`). Tests: `Unit/Outreach/OutreachLiveSettingsTests`, `Integration/Outreach/OutreachSettingsIntegrationTests`, and two pause tests in `OutreachAdministrationIntegrationTests`
    - Known limit: a cycle already running when the pause is switched on finishes with its snapshot, so each of its accounts can still submit at most one message; the next cycle sends nothing
    - `OutreachSettingsProvider` over `[dbo].[PlatformConfig]` keys `Outreach.*` (no migration; a missing key uses the configuration value), 60 second cache, one snapshot per dispatcher cycle passed down the cycle, whole-save validation with the safe bounds (upper bound, lower bound for minimum spacing), fallback plus alert for an invalid stored value, audit per changed key; the opt-out rate limit stays in configuration; the settings section and the Pause all outreach sending switch on the administration page; `PrepareCycleAsync` returns no accounts while paused
    - _Requirements: 36.1 to 36.9_

  - [x] 14.6 Write tests for the go-live, grant, policy and settings rules
    - Done as SQL integration tests where the rule lives in SQL, instead of Moq repositories (the repositories are not mockable): `Integration/Outreach/GoLiveChecklistIntegrationTests` (record and clear permissions and reasons, founder user, all four items, item 1 follows the policy, references and confirmation, supersede, suspend, sender host change clears item 2, and `ChangingTheProfileOptOutDetails_ClearsOptOutTested_ButOtherFieldsDoNot` for item 3); `Unit/Outreach/DispatchChecksPolicyTests` (a policy that is not Approved and an incomplete checklist are temporary holds, never cancellations; dry runs ignore both); settings and the Platform_Pause in 14.5
    - `Unit/Outreach/ReadinessServiceTests` and `Unit/Outreach/CompliancePolicyServiceTests` with Moq repositories: the overall status is complete only when all four items are complete; item 1 follows the policy status and cannot be ticked; a sender change clears item 2 and a profile opt-out change clears item 3; only the Super_Admin or the founder user can record or clear an item; a second Approved policy for the same market supersedes the first; approval without document references is rejected; a suspended policy makes the dispatcher hold, not cancel
    - Grants and senders: done in 14.1 (see there)
    - Settings: a stored value past its safe bound (above an upper bound, below the minimum spacing bound) is rejected on save and ignored on read; min spacing above max spacing is rejected; the Platform_Pause makes `PrepareCycleAsync` return no accounts and cancels nothing
    - _Requirements: 1.10, 1.13, 1.16, 1.17, 2.19, 24.1, 24.2, 24.4, 24.9, 24.10, 32.2, 32.4, 32.5, 36.3, 36.6, 36.7_

- [x] 15. Review queue
  - [x] 15.1 Create the review queue
    - Done: `/Outreach/Review/{campaignId}?messageId=` (email campaigns only, "Review emails" button on the campaign email settings page). Draft first emails of the campaign (dry-run drafts only in a dry-run campaign, never follow-ups), oldest first, one at a time with "N of M", the composer preview built from the same `ApprovalCheckInput` the checks use, the checks and the market policy state, and the "Needs attention" list of every draft that fails the checks (computed live, because auto-approve, which records `FailedConditions`, is not built yet). Approve and next and Edit post to `AxPostApproveOutreachMessage` / `AxPostSaveOutreachDraft` (server re-checks; a failure keeps the email in view); Edit is inline and returns to the same email; Skip is a link to the next email, wrapping. Counter "N of 30 manual approvals" from `CountManualApprovalsAsync` (`ReviewQueueService.AutoApproveUnlockCount`) and the campaign Auto-approve state (read-only). `ReviewQueueService`, `outreach-review.js`; tests `Integration/Outreach/ReviewQueueIntegrationTests`. Each page load runs the checks for every draft of the campaign (about five queries each), fine at pilot volumes
    - Review queue for initial messages only (one message at a time with position, exact preview from the composer, Approve and next, Edit, Skip, the attention list with failed conditions and the 30-approval counter), following mockup tab 7
    - _Requirements: 10.6 to 10.10, 10.15, 11.7, 24.12_

- [x] 16. Outcomes (manual recording)
  - [x] 16.1 Implement manual outcome recording
    - Done: `OutcomeService` (Infrastructure) and the "Record outcome" card with the list of recorded outcomes in the prospect email section (`AxPostRecordOutcome`, following mockup tab 4). The outcome is linked to the newest real accepted email of the prospect in the campaign; a hard bounce or a temporary delivery failure needs one. Decisions: a negative reply also creates an Objection suppression of the address, because suppression is the only way to block it in every campaign (R22.5; confirmed by the founder: outreach hooks leads, a negative reply is followed up outside the platform from the Suppression list); a "What each outcome does" help section (`oxHelpOutcomes`) explains every effect; the opt-out reason is the note (1 to 500 characters); replies use activity type Email with a sentiment (negative reply and opt-out mark a stop point), delivery outcomes use type Note; a Permanent recipient rule never pauses a sender in `DeliveryFailureActionService`, whatever its action (R17.1, R33.18); an operator-recorded hard bounce always counts toward the stop trigger, also when its rule is not marked as a hard bounce (R25.11). One audit entry per outcome. In a dry-run campaign the form warns that outcomes are real
    - `OutcomeService` and the outcome form on the prospect section: record one outcome per action with note and `ProspectActivity` in one transaction with rollback, hard bounce with the reason picked from the Permanent recipient rules and its action and stop trigger applied through `DeliveryFailureActionService`, opt-out recorded from a reply with a required reason, cascades for replies, negative replies, opt-outs and hard bounces (cancellation on conversion or disqualification is already done by `ProspectService`, R12.13; reuse it, do not add a second path)
    - _Requirements: 21.9, 21.10, 21.11, 22.1 to 22.8, 22.16 to 22.19, 25.11, 33.16_

  - [x] 16.2 Write tests for the outcome cascades and the stop trigger
    - Done as SQL integration tests (`Integration/Outreach/OutcomeIntegrationTests`), since the repositories are concrete and the cascades are SQL: opt-out needs a reason, then suppresses and cancels; negative reply cancels and blocks the address in another campaign; positive reply cancels only the follow-up; out-of-office changes nothing; hard bounce needs a real sent email and a Permanent recipient reason; the second hard bounce in the first 20 sends pauses the campaign and the first does not; a bounce at send 21 does not count; a Permanent recipient rule never pauses the sender; an overlong note writes nothing. Not automated: the rollback when the activity write fails mid-transaction
    - `Unit/Outreach/OutcomeServiceTests` with Moq repositories: an opt-out creates the address entry and cancels every unsent message of the prospect across campaigns; a negative reply blocks further outreach; a reply cancels the unsent follow-up only; a hard bounce applies the selected rule's action; out-of-office changes nothing; a failed activity write rolls back the outcome
    - `Unit/Outreach/DeliveryFailureActionServiceTests`: the second hard bounce within the first 20 sent messages pauses the campaign and alerts, the first does not, and a hard bounce at send 21 does not; Pause sender never runs for a Permanent recipient rule; the failure counter ignores Permanent recipient failures
    - _Requirements: 17.1, 22.4, 22.5, 22.6, 22.7, 22.8, 25.11, 33.7, 33.8, 33.18_

- [x] 16b. Cold Outreach Daily Report (founder request, 17 Dec 2026, mockup tab 13)
  - Done: migration 242; `ColdOutreachReportRepository` and `ColdOutreachReportService` (Outreach); `ColdOutreachDailyReportComposer`, a fan-out `IFanOutDigestComposer` (one outbox row per recipient with a recipient-scoped daily cycle key, because the digest outbox sends to one address per row) on the daily cadence of `ScheduledDigestRunner`; the card on `/Assistants` (Daily Brief shape, "Skip days with nothing to report", "Send a test now" via `AxPostSendOutreachReportTest`), hidden for businesses without the outreach entitlement. Like the other owner assistants it is on by default once migration 242 runs. Tests: `Unit/Outreach/ColdOutreachReportTests`, `Integration/Outreach/ColdOutreachReportIntegrationTests`
  - [x] 16b.1 Migration `242_SeedColdOutreachDailyReport.sql`: AssistantType 9 `cold_outreach_daily_report` (owner-facing) and `[notification].[BusinessAssistantSetting].[IsEmptyReportSkipped] BIT NOT NULL DEFAULT 0`; the entity, the EF mapping and every read and write of the setting repository carry the column
  - [x] 16b.2 `ColdOutreachReportService` (Infrastructure, raw SQL): the figures and attention items of R37.3 and R37.4 for one business-local day; `ColdOutreachDailyReportComposer` registered as an `IDigestComposer` on the daily cadence of `ScheduledDigestRunner`, returning null when the business is not entitled or (with the switch on) nothing happened
  - [x] 16b.3 The card on `/Assistants` (Daily Brief shape plus the skip switch and "Send a test now"), shown only to an Entitled_Business; every settings writer carries `IsEmptyReportSkipped` forward
  - [x] 16b.4 Tests: the figures and "nothing to report" on SQL, and the composer skip rules
  - _Requirements: 37.1 to 37.7_

- [x] 17. Assistant limits and kill switches
  - [x] 17.1 Implement the assistant card metrics and the limits screen
    - Done (founder decisions): a separate page `/Outreach/Assistant` (in `OutreachController`, which already carries the outreach gates, instead of a new controller), opened from a "Limits and activity" button on the card. Today's figures per active, paused or failing sender in its own time zone (used of cap, remaining, next scheduled send or why none, queued count) and the business Unknown count with a Reconcile link, on the page and on the card (`ColdOutreachLimitsService.GetOverviewAsync`, `NextSend` is pure). Limits screen: every open email campaign with the sender cap (edited on the first row of each sender, "shared" on the others), campaign daily limit, platform ceiling, effective limit with "limited by", follow-up delay and the source of each value; one all-or-nothing save (`AxPostSaveAssistantLimits`) that names every invalid field and range, then writes only changed values in one transaction with one audit entry each (`SenderAccountRepository.UpdateDailyCapAsync` changes the cap without touching approval). Activity log: no new table, read from `[outreach].[AuditEntry]` (assistant, campaign, sender, email results, outcomes, suppressions), filter by area, 15 per page; R28.11 was already met by `OutreachDispatchService.LogOutcomeAsync`. The Cold Outreach Daily Report keeps its own outbox log on its card. Tests `Unit/Outreach/ColdOutreachLimitsServiceTests`, `Integration/Outreach/ColdOutreachLimitsIntegrationTests`
    - `OutreachAssistantController`: card metrics (sent today, remaining cap, next send time, Unknown count) and the limits screen with whole-save validation, source and effective limit per value, and one activity log entry per changed value, following mockup tab 2
    - _Requirements: 14.11, 14.12, 28.10 to 28.19_

  - [x] 17.2 Implement the kill switches
    - Done: campaign pause/resume (task 14.5 buttons) and sender pause/resume already met R25 (reason 1 to 500, one transaction with the cancellations and the audit entry, resume with reason). Added the required reason to "Disable and cancel unsent" (`ColdOutreachAssistantService.DisableAsync(businessId, reason, userId)`, on the card and the assistant page), recorded in the audit entry and the cancellation reason. Enabling needs no reason (R25.8 covers campaign and sender resume only)
    - Pause campaign (using the pause method of task 8.7) and pause or disable sender (the service methods and the sender pause and resume actions exist from tasks 8 and 11; add what is missing, such as the campaign pause and resume buttons), and check that the disable-assistant switch built in task 11 (`ColdOutreachAssistantService`) meets the same rules; each with a required reason of 1 to 500 characters, one transaction that records user, time, scope and reason and cancels unsent messages in scope, rollback on failure, the "submitted mail is not recalled" statement, and resume with reason
    - _Requirements: 17.7, 17.8, 25.1 to 25.9_

- [x] 18. Delivery problems and suppression pages
  - [x] 18.1 Create the delivery problems page
    - Done: `/Outreach/DeliveryProblems` behind the email gate (nav entry "Delivery Problems" under Email Log, plus a button on the Email log), server-rendered with query-string filters (campaign, Failed/Unknown, rule reason or "Unclassified"), Failed and Unknown counts, 15 rows per page, the matched rule and the last `SendAttempt` (codes, redacted reply, time), dry-run rows marked DRY RUN. Row actions call the existing endpoints, which re-check everything: Reconcile (Unknown), Retry (Temporary rule or confirmed not sent), Correct address (Permanent recipient), a "sender paused" note (Permanent policy, Authentication) or "no rule" note; every row opens the prospect. The rules table is read-only; "Retry all eligible" stays with task 21.2 and "Add rule" with 21.3. `DeliveryProblemRepository`, `DeliveryProblemService` (`ActionFor`), `outreach-delivery.js`; tests `Integration/Outreach/DeliveryProblemIntegrationTests`
    - Delivery problems list for Failed and Unknown messages with reason, codes, response text, attempts and filters; single Retry for Temporary failures and for messages confirmed not sent; Correct address for Permanent recipient failures; Reconcile for Unknown; following mockup tab 8 (the rules table is read-only here; editing it is task 21.3)
    - _Requirements: 16.8, 16.9, 33.12, 33.13, 33.15_

  - [x] 18.2 Create the suppression list page
    - Done (founder request, before 15 to 17, following mockup tab 12): `/Outreach/Suppressions` behind the email gate, server-rendered with query-string filters (source group including "opt-outs", type, campaign, date range, search), four summary figures, 15 rows per page, the prospect and campaign taken from the newest email to the key (real first, the filtered campaign first), colleagues at a domain, emails cancelled by the suppression, and Super_Admin removal through `SuppressionService.RemoveAsync` (`AxPostRemoveSuppression`); nav entry "Suppression List" under Email Log. Also the campaign "Opt-outs" figure (page and reply, address entries, among prospects with a real accepted email) with a View link. `SuppressionListRepository`, `SuppressionListService`; tests `Integration/Outreach/SuppressionListIntegrationTests`
    - List with search and 15 rows per page; Super_Admin removal with a required reason and an audit entry
    - _Requirements: 21.12, 21.13, 29.10_

- [x] 19. Phase A closing
  - [x] 19.1 Check the registrations and add the navigation entry
    - Done: every phase A component is registered in `Program.cs` (options and the live settings provider, all outreach repositories and services, the mail sender, the alert service, the opt-out rate limiter policy, the hosted dispatcher); nothing was missing. Navigation behind the email gate: Email Log, Email Limits, Delivery Problems, Suppression List in the side menu, and the Email limits & activity, Email log, Email senders, Email settings and Review emails links on the Campaigns page. `OutreachOptions:EnableDispatcher` is `false` in the committed `appsettings.json` and `true` only in `appsettings.Development.json`, which is git-ignored, so it never leaves the developer machine
    - Check that every phase A component added so far is registered in `Program.cs` (options, repositories, services, the mail sender, the alert service, the opt-out rate limiter policy and the hosted dispatcher) and add anything missing; check the navigation entries behind the gate (the Email log entry of task 14.3, the Email senders and Email settings links of task 11) and add one for Delivery problems; confirm `EnableDispatcher` is `false` in `appsettings.json` and on only in the environment file where it is wanted
    - _Requirements: 1.4, 13.1, 20.13_

  - [x] 19.2 Update `FullSchema_Deploy.sql`
    - Not applicable (founder decision): `FullSchema_Deploy.sql` is obsolete. It holds only the phase-1 schema, no later migration was ever added, and the application is deployed by running the numbered migrations in order. The outreach migrations to apply (235, 236, 237, 238, 241, 242) are listed in the scenarios document's deployment checklist. The same applies to 24.1 (migration 239) and 28.1 (migration 240)
    - Reflect migrations 235 to 238 and 241 in `Portal.Database/Migrations/FullSchema_Deploy.sql` the way earlier migrations are reflected
    - _Requirements: 29.12_

  - [x] 19.3 Write the manual scenarios document
    - Done: `.kiro/docs/scenarios/cold-email-outreach-testing.md` with 11 scenarios (gate, sender account, dry run in Gmail and Outlook, opt-out page, kill switches and dispatcher safety, approval and the review queue, outcomes, go-live scopes and policy, delivery failures, pacing, limits and the Daily Report), the open operational checks and the production deployment checklist
    - Create `.kiro/docs/scenarios/cold-email-outreach-testing.md` covering the phase A scenarios of the design's verification approach that the automated tests do not cover (gate, sender account and connection test, dry run in Gmail and Outlook, opt-out page in a browser, kill switches, go-live scopes, pacing over time), and listing the operational checks that remain open: key ring location and backup, certificate match of the mail server, forwarded headers for the rate limit, and the external legal gates
    - _Requirements: 29.12_

- [x] 20. Checkpoint - Phase A2 complete
  - Done: 352 outreach tests pass with SQL Server (0 skipped).
  - Review done: approval, claim and opt-out paths checked against the requirements. One finding fixed: the emails advertise `List-Unsubscribe-Post: List-Unsubscribe=One-Click` (R19.5), but the POST handler required the confirmation-page nonce, so the mail client's own Unsubscribe button recorded nothing. `OptOutController.Confirm` now accepts an RFC 8058 one-click POST without a nonce: address only, no domain, no reason, plain-text 200, 500 on failure; a dry-run token still writes nothing; the form path still needs the nonce (founder accepted the token-only trade-off). Tests in `Integration/Outreach/OptOutIntegrationTests` (one-click records the address, a POST without nonce or one-click records nothing, dry-run one-click writes nothing); scenario 4 step 9
  - Build the whole solution, run all outreach tests, and review the approval, claim and opt-out paths against the requirements before the first real batch

- [x] 20a. Navigation and shortcuts (founder request before Phase B, mockup tab 15, option A1)
  - Side menu: an "Email outreach" label (not a clickable level) with six entries one step in behind a guide line, in a fixed order: Review emails (count of Draft first emails plus follow-ups Due for review), Delivery Problems (count of Unknown emails; Failed is not counted because it never clears on its own), Email Log, Suppression List, Limits & Activity, Sender Accounts. Collapsed sidebar: the label and line hide and a dot replaces each number. The same entries as a strip (`Views/Outreach/_OutreachStrip.cshtml`) at the top of every outreach page, replacing the ad hoc jump buttons; both read `Portal.Web.Models.Outreach.OutreachNavigation`. "Review emails" (`/Outreach/ReviewEmails`) goes straight to the queue when one campaign has something waiting, otherwise shows a chooser of open email campaigns. Campaigns page: one "Email outreach" button instead of three, and a count badge on each email campaign's "Review emails". Counts from `OutreachMessageRepository.GetReviewCountsAsync` through the scoped `OutreachNavigationService`, read once per request. Test `ReviewQueueIntegrationTests.NavigationCounts_CountDraftFirstEmailsAndDueFollowUps_InTheCampaignsMode`

- [x] 21. Phase A3: after the first 30 manual approvals
  - [x] 21.1 Implement Auto_Approve (done: `AutoApprovalService`, switch in the review queue, runs at the start of each dispatcher cycle, off by default)
    - `AutoApprovalService` (initial messages only, never edited, revoked or dry-run, only when all checks pass and the market policy is Approved, failed conditions recorded) and the campaign switch with the 30-manual-approval rule and the revocation of auto-approved unsent messages when switched off
    - _Requirements: 5.20 to 5.22, 11.11 to 11.15_

  - [x] 21.2 Implement Retry all eligible (done: `OutreachMessageService.RetryAllEligibleAsync`, button on Delivery problems with a campaign chosen)
    - Bulk Retry on the delivery problems page applying the single Retry rules to every eligible Failed message of a campaign, never to Unknown, with a requeued and skipped summary
    - _Requirements: 33.14_

  - [x] 21.3 Implement the failure rules admin screen (done: `DeliveryFailureRuleService`, `/Outreach/FailureRules`; reordering is the editable priority number)
    - Super_Admin create, edit, deactivate and reorder of Delivery_Failure_Rules with the validation of task 6.2, audit entries for every change, and effect from the next dispatcher cycle
    - _Requirements: 33.10_

  - [x] 21.4 Write tests for Auto_Approve (done as SQL tests: `AutoApprovalIntegrationTests` and `FailureRulesAndRetryAllIntegrationTests`, 536 tests pass)
    - `Unit/Outreach/AutoApprovalServiceTests` with Moq repositories: switching on is rejected below 30 manual approvals and accepted at 30; a follow-up, an edited message, a revoked message and a dry-run message are never auto-approved; a message with any failed check stays Draft with the failed conditions recorded; nothing is auto-approved while the market policy is not Approved; switching off revokes auto-approved messages that are not yet Sending and leaves Sending ones alone
    - _Requirements: 5.21, 5.22, 11.11, 11.13, 11.14_
- [x] 22. Phase B: follow-ups
  - [x] 22.1 Implement follow-up due logic and review
    - Done (founder decisions, mockup tab 14): `FollowUpScheduler`, run by the dispatcher every cycle for each entitled business (assistant on or off): sets the due date of a Not due follow-up whose first email (same Dispatch_Key and mode) was accepted, from the campaign's current follow-up delay in business days after the local day of acceptance (this also covers first emails accepted before follow-ups existed, so no backfill migration); marks it Due for review from the start of that local day unless the prospect has an Unknown email; returns expired review approvals (Approved or Queued) to Due for review. Dates and expiry use the sender's time zone (no recipient time zone is stored). `FollowUpReviewService` and `/Outreach/ReviewFollowUps/{campaignId}` (the Follow-ups side of the First emails / Follow-ups switch on the review queue): due follow-ups one at a time with the exact preview and the subject that will be sent (the first email's when it has a stored Message-ID), checks, blocking reasons (approval checks, Unknown email, a reply or opt-out outcome), first email date, outcomes, expiry, a warning when the send window does not open again today, the blocked list and the not-due list. Two confirmations ticked once per review session (kept while moving through the campaign's follow-ups, cleared on arriving from elsewhere) and required by the server on every approval (`AxPostApproveFollowUp`); approval stores hash, reviewer, time and expiry at 23:59:59 local, with an audit entry recording both confirmations. The dispatcher now returns a follow-up whose only permanent failure is the review approval to Due for review instead of cancelling it (R22.13). Prospect page follow-up pill: Not due with due date, Due for review with a link, Review approved with expiry, Cancelled with reason. Dry-run campaigns use the same review; their follow-ups go to the test mailboxes
    - Daily check that sets follow-ups to DueForReview after the delay in business days unless a blocking outcome or an Unknown message exists, the Follow_Up_Review screen with the two confirmations and the stop-on-reply warning, approval with content hash and expiry at 23:59:59 of the recipient-local day, expiry back to DueForReview, and the dispatcher check of the follow-up approval
    - Set `FollowUpDueDate` when the first email is accepted (from the current Campaign_Limits delay, R14.16); the dispatcher does not set it yet
    - The review preview must show the subject that will be sent: `OutreachMessageBuilder` reuses the first email's subject when it has a stored Message-ID (R19.3), so the follow-up's own subject is only sent when there is none (R19.4)
    - _Requirements: 14.16, 15.5, 22.8 to 22.15, 19.3, 19.4_

  - [x] 22.2 Write tests for follow-up timing and review
    - Done: `Unit/Outreach/FollowUpSchedulerTests` (due date skips weekends and uses the sender's local day, due from the start of that day, expiry at 23:59:59 local in winter and summer, unknown time zone falls back to UTC) and `Integration/Outreach/FollowUpIntegrationTests` against SQL, because the repositories are raw SQL (due date set and Due for review once due, campaign delay used, never-sent first email gives no date, Unknown keeps it waiting until reconciled, both confirmations required, expiry stored, audit entry, a question outcome blocks approval, expired approval returns to Due for review with the approval cleared, queue preview uses the first email's subject)
    - `Unit/Outreach/FollowUpServiceTests`: a follow-up becomes due exactly after the configured business days, skipping weekends; any reply outcome, an opt-out or an Unknown message keeps it from becoming due; review approval needs both confirmations; an approval expires at 23:59:59 of the recipient-local day and the follow-up returns to DueForReview; an expired or missing review approval is Cancelled by the claim check
    - _Requirements: 15.5, 22.9, 22.11, 22.12, 22.13, 22.14_

- [x] 23. Phase B: reporting
  - [x] 23.1 Migration `239_CreateOutreachReportingTables.sql`
    - Done: `[outreach].[ProspectAttribution]` (unique per prospect, counts NULL = Unknown, CHECK >= 0), `[outreach].[CampaignNote]` with the static lookup `[outreach].[CampaignNoteCategoryType]` (Objections, Reply patterns, Onboarding friction, Support requests), `[outreach].[EvaluationGroup]` (name unique per business, market UK/US/FR, optional region) and `[outreach].[EvaluationGroupCampaign]` (unique per group and campaign, IsIncluded, ExclusionNote only when excluded). Entities in `OutreachReportingEntities.cs`, `CampaignNoteCategory` enum, DbSets, repositories in `OutreachReportingRepositories.cs` registered in `Program.cs`; 239 added to the SQL test fixture
    - Idempotent script for `ProspectAttribution`, `CampaignNote`, `EvaluationGroup` and `EvaluationGroupCampaign`, with their entities, DbSet registration and repositories
    - _Requirements: 27.2, 27.10, 27.14, 27.16_

  - [x] 23.2 Checkpoint - Apply migration 239
    - Done: applied locally and run a second time without errors; the build succeeded
    - The founder applies 239 to the local database and runs it a second time to confirm idempotency

  - [x] 23.3 Implement reports, attribution, notes and evaluation groups
    - `OutreachReportService` (campaign figures, conversion rate with window and Not available rule, dry-run exclusion), attribution entry with Unknown handling, campaign notes, Evaluation_Group create, membership with audit and exclusion reasons, group report with the once-per-group prospect count and the side-by-side comparison, pages and navigation following mockup tab 6 and reuse of existing Prospecting reports where they apply
    - Done as (mockup tab 16): `OutreachReportCalculator` (pure figures), `OutreachReportRepository` (real messages only), `OutreachReportService`. The Email results card and campaign notes are on the existing campaign Overview page (`_CampaignEmailResults` partial, email campaigns of an entitled business only); the Results card (attribution) is on the prospect page once a real email was accepted; Evaluation groups is the seventh outreach menu and strip entry (`EvaluationGroups`, `EvaluationGroupEdit`, `EvaluationGroup`). A new group saves name, market and region first, then its campaigns are chosen; memberships are checked against the market being saved, so a market change can never bring in a campaign of the old market. Help: `oxHelpResults`, `oxHelpGroups`. JS `outreach-reporting.js`
    - Review follow-up (migration `243_CreateOutreachMarketTable.sql`, to be applied by the founder, also in production): the hard-coded markets (UK, US, FR) became the editable table `[outreach].[Market]` (UK, US, Australia and the 27 EU states, with `IsActive` and `SortOrder`). The three CHECK constraints became foreign keys. Campaign form, Email settings, compliance policies, evaluation groups and the import prompt helper read the table; a campaign cannot change market while it is in an evaluation group. The Campaigns list also gained a Marketer column (campaign owner, set to the creator for new campaigns) and a fixed-slot action layout
    - _Requirements: 27.1 to 27.26_

  - [x] 23.4 Write tests for the report figures
    - `Unit/Outreach/OutreachReportCalculatorTests` on the pure figure calculation: conversion is paid divided by unique contacted rounded to 2 decimals; zero contacted gives Not available, never 0 percent; dry-run messages are excluded from every figure; a prospect contacted in two included campaigns counts once in the group; Unknown attribution is excluded from the numerator; the observation window starts at the first Accepted non-dry-run message
    - Done: the unit tests above plus `ParseCount`, and `Integration/Outreach/OutreachReportIntegrationTests` (real accepted emails only, dry run and drafts never count; Not available with nobody contacted; attribution blank = Unknown, invalid rejects the whole save, audited, tenant-scoped; notes validation and order; group market fixed, exclusion reason length, every change audited; market change without campaigns; group report totals, comparison and excluded reasons). 398 tests pass
    - _Requirements: 27.4 to 27.9, 27.21 to 27.24_

- [x] 24. Phase B: closing
  - [x] 24.1 Update scenarios and schema deploy
    - Add the phase B scenarios (follow-up review in the browser, group report with real data) to the scenarios document and reflect migration 239 in `FullSchema_Deploy.sql`
    - Done as: Scenarios 12 to 15 (follow-up review, results and attribution, evaluation groups and the market list, campaign marketer) and the migration list 235 to 239, 241 to 243 in the scenarios document. `FullSchema_Deploy.sql` is obsolete and is not touched
    - _Requirements: 27.22, 29.12_

  - [x] 24.2 Checkpoint - Build and run all outreach tests
    - Done: the build succeeds and 402 outreach tests pass with none skipped (SQL Server LocalDB)

- [x] 25. Phase C: data protection tooling
  - Decisions (user): removal is anonymisation in place so the statistics stay (R26.3 updated); the retention job starts in preview mode until a Super Admin switches it on; defaults 180 / 365 days; search and export for any operator, erase and record-objection for a business owner or Super Admin only; no grace period. Mockup tab 17 to be reviewed before the page is built

  - [ ] 25.0 Migration `244_CreateProspectAnonymisation.sql`
    - Idempotent: the static lookup `[outreach].[AnonymisationReasonType]` (retention never contacted, retention contacted, disqualified research cleared, erasure request) and `[outreach].[ProspectAnonymisation]` (one row per prospect: reason, `IsIdentityRemoved`, acting user or NULL for the job). A separate table instead of columns on `[sales].[Prospect]`, so no existing raw SELECT of the prospect has to change. The retention switch is the live setting `Outreach.RetentionEnforced` in `[dbo].[PlatformConfig]` (off when missing), so it needs no column. Entity, enum, mapping, repository and the test fixture list are updated. The founder applies it and runs it twice
    - _Requirements: 26.1, 26.3_

  - Progress of 25.1 (now complete, 421 tests pass): also done are `SubjectAccessService` (search within the business, export without tokens or secrets, objection, erasure with the typed address, audit with a request reference) and the Data requests page (`/Outreach/DataRequests`, eighth entry in the menu and strip) with the retention card. Earlier: `OutreachAnonymiser` (anonymise in place, one transaction, opt-outs kept in the counts), `OutreachRetentionService` (preview mode until a Super Admin sets `Outreach.RetentionEnforced`, per-prospect failure handling with audit and alert, retention holds that create the eligibility row, disqualified research clearing) and the daily `OutreachRetentionBackgroundService` (03:30 UTC, `OutreachRetention:ScheduledTimeUtc`). The job only considers prospects of email campaigns. Still to do: `SubjectAccessService` and the Data requests page with the retention card (mockup tab 17), the menu entry, and the scenarios
  - [x] 25.1 Implement the retention job and the subject access tool
    - `OutreachRetentionService` and a daily background service (uncontacted and contacted retention periods, engagement and hold exclusions, per-record failure handling with audit and alert, disqualified research data removal, suppression kept) and `SubjectAccessService` with its page (find by email within the business only, export without secrets, erase in one transaction with rollback, record objection with suppression and cancellation, audit entries)
    - _Requirements: 26.1 to 26.15_

  - [x] 25.2 Write tests for retention and erasure
    - Done as SQL tests: `Integration/Outreach/AnonymiserIntegrationTests` (identity and content wiped, suppression kept, every report figure unchanged, an email being sent blocks it, a forced failure rolls everything back), `RetentionIntegrationTests` (uncontacted and contacted periods, a reply, a hold, a conversion, a call campaign and a dry-run-only prospect are handled as specified, preview changes nothing, one failure never stops the run, only a Super Admin switches it on), `SubjectAccessIntegrationTests` (search within the business only, export without tokens, objection, erasure with the typed address and its rollback) and `ProspectAnonymisationIntegrationTests`. Scenarios 16 and 17 added to the scenarios document
    - `Unit/Outreach/OutreachRetentionServiceTests` and `Integration/Outreach/SubjectAccessIntegrationTests` (skippable): an uncontacted prospect older than the period is removed and a contacted one is kept until the period after its last Accepted message; an engaged or held prospect is never removed; erasure keeps only the Suppression_Entry so a later import of the same address is still suppressed; a search never returns another business's prospect; an export contains no password, ciphertext or token
    - _Requirements: 26.1, 26.3, 26.4, 26.6, 26.7, 26.8, 26.13, 26.14_

- [x] 26. Phase D: reply mailbox
  - [x] 26.1 Migration `240_CreateOutreachInboxTables.sql`
    - Done: four static lookups (reply mailbox mode and status, inbound classification, match kind), `[outreach].[ReplyMailbox]` (one per sender, mode field checks, approver checks, the reader's UID cursor), `[outreach].[InboundMessage]` (no bodies, unique by folder, UID validity and UID, and by Message-ID), `[outreach].[OutcomeReviewer]`, the `IsReplyReceived`, `ReplyReceivedAtUtc` and `HasDeliveryEvidence` columns on the message and the foreign key from `OutcomeRecord.InboundMessageId`. Entities, mappings and `InboxTablesIntegrationTests` are in; 426 tests pass. Repositories come with 26.3 and 27.1
    - Idempotent script for `ReplyMailbox`, `InboundMessage` (unique UID and message id keys) and `OutcomeReviewer`, the new `OutreachMessage` columns `IsReplyReceived`, `ReplyReceivedAtUtc` and `HasDeliveryEvidence`, and the foreign key from `OutcomeRecord.InboundMessageId` to `InboundMessage`, with entities, registration and repositories. The auto-recorded and review columns of `OutcomeRecord` already exist from migration 235
    - _Requirements: 34.9, 34.17, 34.22_

  - [x] 26.2 Checkpoint - Apply migration 240
    - The founder applies 240 to the local database and runs it a second time to confirm idempotency

  - [x] 26.3 Implement the reply mailbox configuration (done, 443 tests pass: `ReplyMailboxService`, `ReplyMailboxRepository`, `ReplyMailboxPasswordProtector`, `MailKitImapConnectionTester`, section in the sender dialog, help `oxHelpReplyMailbox`, builder and sender changes, `ReplyMailboxServiceIntegrationTests`)
    - `ReplyMailboxService` with the three modes (none, same as the sender, separate mailbox), validation, own encrypted write-only secret for a separate mailbox, Reply-To and envelope sender behaviour, IMAP connection test that opens the folder read-only with no fallback, approval reset on change, decryption failure handling, and the section on the sender account screen from the mockup
    - _Requirements: 34.1 to 34.7, 34.27_

- [x] 27. Phase D: inbox reader and reviewed outcomes
  - [x] 27.1 Implement the classifier and the inbox reader (done, 514 tests pass: `InboundClassifier`, `InboxReaderService`, `MailKitInboxClient`, `OutreachInboxReaderBackgroundService` behind `OutreachOptions.EnableInboxReader`, off in `appsettings.json` and on only in the git-ignored Development file. Unrelated messages keep identifiers only, without the sender address. A class 5 report that matches no "bad recipient" rule records no outcome and raises an alert. `OutcomeService.RecordAsync` takes an `AutoOutcomeContext` for auto-recorded outcomes)
    - `InboundClassifier` (match by In-Reply-To or References, or the original Message-ID of a delivery status report; uncertain match by sender address or domain; failed, delayed, automatic reply and ordinary reply classes) and `InboxReaderService` plus `OutreachInboxReaderBackgroundService` using MailKit `ImapClient` with strict TLS, read-only folder and `BODY.PEEK` so flags never change, idempotent by UID and message id, no bodies stored, effects through `DeliveryFailureService`, `DeliveryFailureActionService` and `OutcomeService`, Reply received flag with follow-up cancellation, Unknown evidence flag, dry-run exclusion, and failure alerts after repeated read errors
    - _Requirements: 34.8 to 34.18, 34.25, 34.26_

  - [x] 27.2 Write tests for the inbound classifier and the reader rules (done as `Unit/Outreach/InboundClassifierTests` and `Integration/Outreach/InboxReaderIntegrationTests` with a fake IMAP client; the classifier has no text input, so "never infers an opt-out" holds by construction instead of by a property test)
    - `PropertyBased/Outreach/InboundClassifierPropertyTests` and `Unit/Outreach/InboxReaderServiceTests` with sample messages: a failed delivery status report with 5.1.1 matched by Message-ID gives an automatic hard bounce; a delayed report gives a temporary failure without suppression; `Auto-Submitted: auto-replied` gives out-of-office; any other matched message gives Reply received and never an Outcome type; for any reply text, the classifier never returns opt-out, positive, question or negative (property); a message matched only by domain is uncertain and records no outcome; the same UID processed twice changes nothing; a foreign message is never flagged, moved or deleted
    - _Requirements: 34.9 to 34.16_

  - [x] 27.3 Implement reviewed automatic outcomes (done: `OutcomeReviewService`, `OutcomeReviewNotifier` run by the inbox reader loop, `/Outreach/OutcomeReview` as the ninth menu entry with a pending badge, assistant card line and warning, help `oxHelpOutcomeReview`)
    - `OutcomeReviewService` with the review list, Confirm and Reject (reason required, removes only the suppression the outcome created, never restores cancelled messages), reviewer designation and permissions, hourly digest to the assistant recipients and reviewers through `IOutreachAdminAlert`, 24 hour reminder and administrator alert, assistant card additions (reader status, last read, pending count), and the review page following mockup tab 9
    - _Requirements: 28.20, 34.19 to 34.24_

  - [x] 27.4 Write tests for the outcome review (done as SQL tests in `Integration/Outreach/OutcomeReviewIntegrationTests`)
    - `Unit/Outreach/OutcomeReviewServiceTests`: Reject removes only the Suppression_Entry whose `OutcomeRecordId` is the rejected outcome and never a pre-existing one; Reject does not restore cancelled messages; a user who is not the Super_Admin, the founder user or a designated reviewer is refused; a Pending outcome older than the escalation period sends one reminder and one alert, not one per cycle
    - _Requirements: 34.21, 34.22, 34.24_

- [x] 28. Final closing
  - [x] 28.1 Update scenarios, deploy script and notes (done: scenarios 12 to 19, migration 240 in the prerequisites and the deployment list, a launch gates table for the founder. `FullSchema_Deploy.sql` is obsolete and is not touched)
    - Add the phase C and D scenarios (inbox reader against the real mailbox leaves foreign mail untouched, automatic hard bounce confirmed and rejected, reminder after 24 hours, retention and subject access) to the scenarios document, reflect migration 240 in `FullSchema_Deploy.sql`, and list the remaining external launch gates for the founder
    - _Requirements: 29.12, 34.9, 34.21_

  - [x] 28.2 Final checkpoint - Build the solution and run all outreach tests (done: outreach 536 of 536 pass with SQL, none skipped. The full suite has 35 failures, all outside outreach (payments and voiding, demo invitations, promo codes, reverse charge lines, Stripe webhooks, user admin, share pages, payslip email, bulk entry). The same suite on origin/main, before this feature, has 37 failures, so they predate it. Open points for the founder are in the launch gates table of the scenarios document)
    - Build the whole solution, run all outreach tests including the integration tests against SQL Server, and review the open points for items that need the founder's confirmation before go-live

## Backlog (outside this feature)

- [ ] B1. Reference tables for the older prospecting status columns
  - `[sales].[Prospect].[Status]` (1 Research to 6 Disqualified) and `[sales].[ProspectCampaign].[Status]` (1 Draft, 2 Active, 3 Closed) are coded columns without a reference table. Add `[sales].[ProspectStatusType]` and `[sales].[ProspectCampaignStatusType]` with the same ids and foreign keys, following migrations 228 and 238, so the relation can be checked in the database
  - The columns are read by many prospecting pages, so the column rename (to `ProspectStatusTypeId` and `ProspectCampaignStatusTypeId`) and the repository and view changes are a separate, reviewed change; the C# enums and property names can stay, as in 238

- [ ] B2. Secondary address for a prospect (founder idea, 17 Dec 2026)
  - When the first address hard-bounces (for example johnny@), let the prospect carry a second address (for example mike@) and email it instead. The second address needs its own eligibility (published by the company, verified, not webmail, not suppressed) and a fresh approval, because it is a different person; today the path is Correct address on the failed email

- [ ] B3. Sender rotation (founder idea, 17 Dec 2026)
  - Let one campaign use several approved sender accounts of the business in turn, so the daily volume is spread across mailboxes. Each account keeps its own daily cap, send window, spacing, failure counter and go-live items 2 and 3; the dispatch key and the follow-up must stay on the sender of the first email (In-Reply-To), and pausing one account must not pause the others

- [ ] B4. Several recipients for the other owner assistants (known limitation, labelled on the cards 17 Dec 2026)
  - The weekly digests, the Daily Brief and the VAT reminder send to the first "Send to" address only: `DigestRecipientResolver` resolves the extra addresses and the owner as CCs, but the outbox row has one recipient and the CCs are never sent. The New Payment Received alert ignores "Send to" and always goes to the owner. Fix by fanning out one outbox row per recipient, as `ColdOutreachDailyReportComposer` does, so the "Also send to owner" switch works too
