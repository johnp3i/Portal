# Implementation Plan: Cold Email Outreach Pilot

## Overview

The implementation language is C# (ASP.NET Core MVC 8, EF Core, MailKit and MimeKit) plus vanilla JavaScript, as set by `design.md`. `requirements.md` and `design.md` are the source of truth wherever this file differs.

The work is split into delivery phases, in this order:

- **Phase A1, first dry-run email** (tasks 1 to 13): the Ask AI prompt first, so research can start, then everything needed to send one approved email as a dry run to the founder's Gmail and Outlook mailboxes. This tests the risky parts early: TLS and certificate match, DKIM, headers, footer and the opt-out link.
- **Phase A2, ready for the first real batch** (tasks 14 to 20): go-live checks and the compliance policy page, the review queue, manual outcomes, kill switches and the assistant limits, delivery problems and suppression pages.
- **Phase A3, after the first 30 manual approvals** (task 21): Auto_Approve, Retry all eligible and the failure rules admin screen. None of these is usable or needed before the first batch.
- **Phase B, learning loop** (tasks 22 to 24): follow-ups and their review, attribution, campaign and regional group reports.
- **Phase C, data protection tooling** (task 25): retention job and subject access tool. Until it exists, data subject requests are handled by hand with the suppression table.
- **Phase D, inbox reader** (tasks 26 to 28): reply mailbox per sender, reply and bounce detection, reviewed automatic outcomes.

Real external sending stays impossible until a Super_Admin approves a Compliance_Policy, which depends on the external legal gates in the requirements Open Points. Dry_Run to internal test mailboxes works before that.

Database scripts are written by this plan and applied by the founder, as in earlier features. The checkpoints say when: 235 to 237 at task 3.4, 238 at task 23.2, 239 at task 26.2. No script approves a policy or enables the assistant.

Each task registers the components it adds in `Program.cs`, so every task builds and its screens can be opened as soon as it is done. Task 19.1 only checks that nothing is missing.

Automated tests cover the crucial operations only (founder decision): the pure rules that decide what is sent, the failure classification, quota and time calculations, the message state guard, the dispatcher's claim, quota and once-only guarantees against a real SQL Server, and the opt-out, outcome and auto-approval rules. Tests live in `Portal.Tests` under `Unit/Outreach`, `PropertyBased/Outreach` (FsCheck) and `Integration/Outreach`. Integration tests follow `MigrationScriptIdempotencyTests`: they use `PORTAL_TEST_SQL_CONNECTION`, create and drop their own test database, apply migrations 235 to 237, and skip cleanly with `[SkippableFact]` when no SQL Server is available. Everything else is verified by building after each task, by code review and by the manual scenarios in `.kiro/docs/scenarios/cold-email-outreach-testing.md` (task 19.3).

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
- [ ] 8. Core services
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

  - [ ] 8.6 Implement eligibility and the import extension
    - `EligibilityService` (the six conditions, free webmail block, role classification, verification with page URL, clearing verification on changes) and the import extension called by `ProspectImportService`: reading the six columns, `NormalizedEmail`, recipient and company duplicates, suppression check, draft creation for sequence 1 and 2, preview columns (including link detection), re-import rules, and rejection of unreadable files
    - Preserve the existing `ExcelParser.ParseProspects` contract and the behaviour for files without the new columns
    - In Outreach Body and Follow-up Body convert `<br>` (any case, with or without a slash) to a line break before storing, because the Ask AI prompt (task 2.1) asks for `<br>` between paragraphs when the AI returns a Markdown table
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

  - [ ] 8.9 Write tests for eligibility and approval checks
    - `Unit/Outreach/EligibilityServiceTests` and `Unit/Outreach/ApprovalCheckServiceTests` with Moq repositories: each eligibility condition missing is reported by name; a free webmail address, an unlisted legal status or a suppressed address or domain (but not a subdomain) blocks approval; a missing Signature, footer element or research source blocks approval; text with a link blocks approval; approval succeeds with a Draft UK policy and stores the policy version as empty; a follow-up cannot be approved through manual approval
    - _Requirements: 8.1, 8.3, 8.9, 8.11, 10.15, 11.1, 11.7, 11.8, 18.7, 18.8, 21.3_

  - [ ] 8.10 Checkpoint - Build and run the outreach tests

- [ ] 9. Message builder, mail sender and alerts
  - [ ] 9.1 Implement the message builder and mail sender
    - `OutreachMessageBuilder` in `Portal.Web/Services/Outreach`: a MimeKit message built from the bodies of `OutreachMessageComposer` (one plain text part and an optional minimal HTML part in multipart/alternative), from and Reply-To from the sender, Message-ID from the sender domain with `MimeUtils.GenerateMessageId`, follow-up In-Reply-To and References, List-Unsubscribe and List-Unsubscribe-Post, dry-run recipients and tokens
    - `OutreachMailSender` with MailKit: strict TLS and no fallback, 30 second timeouts, a connect and authenticate phase separate from the send phase, mapping every outcome through `SmtpOutcomeClassifier`, redaction of credentials from the reply text, and a `SendAttempt` for every attempt
    - Build `Portal.Web`
    - _Requirements: 16.1 to 16.7, 16.10, 18.1 to 18.9, 19.1 to 19.7, 23.1, 23.2, 33.1_

  - [ ] 9.2 Implement the outreach admin alert service
    - `OutreachAdminAlertService` in `Portal.Web/Services/Outreach` implementing `IOutreachAdminAlert` with the pattern of `NotificationAdminAlertService`: recipients from the PlatformConfig key `AdminNotificationRecipients`, a high-severity log entry for the SystemLogs viewer, internal email through the existing `IEmailSender` (Notifications department), and a throttle timestamp per alert key in PlatformConfig; no secret or message body in any alert
    - _Requirements: 3.10, 11.10, 14.8, 17.4, 26.13_

  - [ ] 9.3 Write tests for the message builder
    - `Unit/Outreach/OutreachMessageBuilderTests`: the Message-ID domain equals the sender's from-address domain and never the machine name; the stored Message-ID equals the header; a follow-up has In-Reply-To and References set to the initial Message-ID and the same subject, and has neither header when the initial has no Message-ID; List-Unsubscribe has exactly one https URL and one mailto and List-Unsubscribe-Post is `List-Unsubscribe=One-Click`; a dry-run message is addressed only to the test mailboxes
    - _Requirements: 19.1 to 19.5, 23.1_

- [ ] 10. Dispatcher
  - [ ] 10.1 Implement the claim transaction and quota reservation
    - In `OutreachDispatchService`: lease acquire and release, send window and `NextSendAtUtc` checks, promotion of Approved messages that meet the conditions of Requirement 6, and the claim transaction: all re-checks of Requirement 15 including policy and disclosure checks, permanent versus temporary failures, quota reservation on the account and campaign counters with the kept-quota rule for requeued messages, and the atomic Queued to Sending claim, all in one transaction
    - Dry-run messages skip the quota, the go-live items and the policy check
    - _Requirements: 6.1 to 6.8, 12.10, 13.4, 13.5, 13.8, 13.9, 14.1 to 14.9, 14.14, 14.15, 15.1 to 15.9_

  - [ ] 10.2 Implement sending and result handling
    - Decrypt, build and send through `OutreachMailSender`; map the outcome: Accepted in one atomic update; demonstrably unaccepted classified by `DeliveryFailureService.Classify` with retry scheduling by the rule's backoff and kept quota; Failed with quota release; ambiguous to Unknown with quota consumed and no retry; rule actions through `DeliveryFailureActionService`; the failure counter rule that ignores Permanent recipient failures and auto-pause at the threshold; rendering and decryption failures as in the design
    - _Requirements: 3.10, 14.3, 14.4, 16.1 to 16.7, 17.1 to 17.6, 30.6, 30.7, 33.4, 33.9, 33.18_

  - [ ] 10.3 Implement the after-acceptance writes
    - In one transaction after Accepted: the `ProspectActivity` of type 3 written only while `OutreachMessage.ProspectActivityId` is empty, the column set, and `Ready` to `Contacting` for sequence 1; retries of the activity write without resending; assistant activity log entries without body or secrets; nothing for dry-run messages
    - _Requirements: 12.2 to 12.6, 23.7, 28.11_

  - [ ] 10.4 Implement the hosted dispatcher service
    - `OutreachDispatcherBackgroundService`: disabled unless `EnableDispatcher` and valid options, restart recovery that sets `Sending` messages claimed before process start to Unknown before anything else, parallel accounts bounded by `MaxParallelAccounts` and serial per account, per-account try and catch, cancellation of unsent messages for lost entitlement, ended campaigns and paused accounts, and a clean skip when the database cannot be read
    - _Requirements: 1.13, 1.14, 2.15, 6.4, 13.1 to 13.3, 13.10, 13.11, 30.4, 30.5_

  - [ ] 10.5 Write integration tests for the dispatcher guarantees
    - `Integration/Outreach/DispatcherClaimIntegrationTests` against SQL Server (skippable, own test database with 235 to 237 applied), with the SMTP sender replaced by a fake:
      - two workers claiming the same Queued message concurrently: exactly one gets it
      - concurrent reservations never take the account or campaign counter above its limit, and the lowest limit wins
      - a second insert with the same Dispatch_Key is rejected; a dry-run row does not block the real one
      - a message left in Sending is set to Unknown by restart recovery and is never claimed again
      - after Accepted, the `ProspectActivity` exists exactly once even when the after-acceptance write runs twice
      - a message whose address was suppressed after queueing is Cancelled and never handed to the sender
      - an ambiguous fake outcome leaves the message Unknown, the quota consumed and no retry scheduled
    - _Requirements: 12.2, 13.5, 13.6, 13.8, 13.10, 14.1, 14.3, 15.1, 16.7, 21.7_

  - [ ] 10.6 Checkpoint - Build and run the outreach tests

- [ ] 11. Pages for the first dry run
  - [ ] 11.1 Create the sender account and profile pages
    - `OutreachController` with `Ax*` actions and views under `Views/Outreach/`: sender accounts list and edit (write-only password, Signature, test connection, approve, pause with reason) and outreach profile edit, following mockup tab 1 and the layout standards
    - _Requirements: 2.4, 3.1 to 3.10, 4.1 to 4.12, 29.1 to 29.10_

  - [ ] 11.2 Create the campaign email settings and the prospect Email outreach section
    - Campaign email settings (channel, market, region, sender, profile, read-only limits, compliance policy status, dry run and test mailboxes) following mockup tab 3, and the prospect page partial `_EmailOutreach.cshtml` with eligibility conditions, address verification, editable draft, exact preview from the composer, approve and revoke, and delivery status, following mockup tab 4
    - _Requirements: 5.1 to 5.19, 8.4, 8.5, 8.7, 10.1 to 10.5, 11.1 to 11.7, 23.3_

  - [ ] 11.3 Add the basic assistant enable and disable
    - The Cold Outreach card on the Digital Assistants page, hidden for non-entitled businesses and disabled by default, with enable (sender check) and disable (one transaction that cancels Draft, Approved and Queued messages); the limits screen and the full metrics come in task 17.1
    - _Requirements: 28.1 to 28.9_

- [ ] 12. Opt-out
  - [ ] 12.1 Implement the opt-out service and the public page
    - `OptOutService` using `SuppressionService` (token lookup, one transaction for address and optional domain suppression, cancellation of unsent messages, `ProspectActivity` notes of type 6, dry-run tokens writing nothing)
    - `OptOutController` (`[AllowAnonymous]`, no cookies), GET shows the confirmation page and records nothing, POST records, repeated POST shows the same result, neutral page for every invalid token, a cookie-less time-limited confirmation nonce, and a fixed-window rate limiter per client address; standalone layout view without analytics
    - Verify that forwarded headers give the real client address behind the proxy before relying on the rate limit
    - _Requirements: 20.1 to 20.15, 23.8_

  - [ ] 12.2 Write tests for the opt-out rules
    - `Unit/Outreach/OptOutServiceTests` with Moq repositories: GET never writes; POST creates one address entry and, when chosen, one domain entry; a repeated POST creates nothing new and returns the same result; a dry-run token writes nothing; an invalid or malformed token returns the same neutral result as any other invalid token; a failed save rolls back and returns the error result without the confirmation; an invalid nonce records nothing
    - _Requirements: 20.3, 20.5, 20.7, 20.11, 20.12, 20.15, 23.8_

- [ ] 13. Checkpoint - Milestone: first dry-run email
  - Build, run the outreach tests, then with the founder: create the sender account and approve it, record a test connection, set the profile, import one research row (or edit one prospect), approve its email, switch the campaign to dry run with Gmail and Outlook test mailboxes, enable the assistant and `EnableDispatcher` locally, and check the received email: TLS and certificate, DKIM and SPF results, Message-ID domain, List-Unsubscribe, footer text and the opt-out link and page
- [ ] 14. Go-live and compliance pages
  - [ ] 14.1 Create the go-live checklist, compliance policy and grant pages
    - On the campaign settings page: the four-item go-live checklist with scope badges, record and clear with reason, the DKIM note and the stop-trigger panel, following mockup tab 3; Super_Admin pages for the Compliance_Policy (create, approve with document references and confirmation, suspend, supersede) and for Business_Grants with terms acceptance
    - _Requirements: 1.8 to 1.12, 19.8, 19.9, 24.1 to 24.12, 25.10, 32.1 to 32.9_

  - [ ] 14.2 Write tests for the go-live and policy rules
    - `Unit/Outreach/ReadinessServiceTests` and `Unit/Outreach/CompliancePolicyServiceTests` with Moq repositories: the overall status is complete only when all four items are complete; item 1 follows the policy status and cannot be ticked; a sender change clears item 2 and a profile opt-out change clears item 3; only the Super_Admin or the founder user can record or clear an item; a second Approved policy for the same market supersedes the first; approval without document references is rejected; a suspended policy makes the dispatcher hold, not cancel
    - _Requirements: 24.1, 24.2, 24.4, 24.9, 24.10, 32.2, 32.4, 32.5_

- [ ] 15. Review queue
  - [ ] 15.1 Create the review queue
    - Review queue for initial messages only (one message at a time with position, exact preview from the composer, Approve and next, Edit, Skip, the attention list with failed conditions and the 30-approval counter), following mockup tab 7
    - _Requirements: 10.6 to 10.10, 10.15, 11.7, 24.12_

- [ ] 16. Outcomes (manual recording)
  - [ ] 16.1 Implement manual outcome recording
    - `OutcomeService` and the outcome form on the prospect section: record one outcome per action with note and `ProspectActivity` in one transaction with rollback, hard bounce with the reason picked from the Permanent recipient rules and its action and stop trigger applied through `DeliveryFailureActionService`, opt-out recorded from a reply with a required reason, cascades for replies, negative replies, opt-outs and hard bounces, and cancellation of follow-ups on conversion or disqualification
    - _Requirements: 21.9, 21.10, 21.11, 22.1 to 22.8, 22.16 to 22.19, 25.11, 33.16_

  - [ ] 16.2 Write tests for the outcome cascades and the stop trigger
    - `Unit/Outreach/OutcomeServiceTests` with Moq repositories: an opt-out creates the address entry and cancels every unsent message of the prospect across campaigns; a negative reply blocks further outreach; a reply cancels the unsent follow-up only; a hard bounce applies the selected rule's action; out-of-office changes nothing; a failed activity write rolls back the outcome
    - `Unit/Outreach/DeliveryFailureActionServiceTests`: the second hard bounce within the first 20 sent messages pauses the campaign and alerts, the first does not, and a hard bounce at send 21 does not; Pause sender never runs for a Permanent recipient rule; the failure counter ignores Permanent recipient failures
    - _Requirements: 17.1, 22.4, 22.5, 22.6, 22.7, 22.8, 25.11, 33.7, 33.8, 33.18_

- [ ] 17. Assistant limits and kill switches
  - [ ] 17.1 Implement the assistant card metrics and the limits screen
    - `OutreachAssistantController`: card metrics (sent today, remaining cap, next send time, Unknown count) and the limits screen with whole-save validation, source and effective limit per value, and one activity log entry per changed value, following mockup tab 2
    - _Requirements: 14.11, 14.12, 28.10 to 28.19_

  - [ ] 17.2 Implement the kill switches
    - Pause campaign (using the pause method of task 8.7), disable assistant and pause or disable sender, each with a required reason of 1 to 500 characters, one transaction that records user, time, scope and reason and cancels unsent messages in scope, rollback on failure, the "submitted mail is not recalled" statement, and resume with reason
    - _Requirements: 17.7, 17.8, 25.1 to 25.9_

- [ ] 18. Delivery problems and suppression pages
  - [ ] 18.1 Create the delivery problems page
    - Delivery problems list for Failed and Unknown messages with reason, codes, response text, attempts and filters; single Retry for Temporary failures and for messages confirmed not sent; Correct address for Permanent recipient failures; Reconcile for Unknown; following mockup tab 8 (the rules table is read-only here; editing it is task 21.3)
    - _Requirements: 16.8, 16.9, 33.12, 33.13, 33.15_

  - [ ] 18.2 Create the suppression list page
    - List with search and 15 rows per page; Super_Admin removal with a required reason and an audit entry
    - _Requirements: 21.12, 21.13, 29.10_

- [ ] 19. Phase A closing
  - [ ] 19.1 Check the registrations and add the navigation entry
    - Check that every phase A component added so far is registered in `Program.cs` (options, repositories, services, the mail sender, the alert service, the opt-out rate limiter policy and the hosted dispatcher) and add anything missing; add the Cold Outreach entry to the navigation behind the gate; keep `EnableDispatcher` false by default
    - _Requirements: 1.4, 13.1, 20.13_

  - [ ] 19.2 Update `FullSchema_Deploy.sql`
    - Reflect migrations 235 to 237 in `Portal.Database/Migrations/FullSchema_Deploy.sql` the way earlier migrations are reflected
    - _Requirements: 29.12_

  - [ ] 19.3 Write the manual scenarios document
    - Create `.kiro/docs/scenarios/cold-email-outreach-testing.md` covering the phase A scenarios of the design's verification approach that the automated tests do not cover (gate, sender account and connection test, dry run in Gmail and Outlook, opt-out page in a browser, kill switches, go-live scopes, pacing over time), and listing the operational checks that remain open: key ring location and backup, certificate match of the mail server, forwarded headers for the rate limit, and the external legal gates
    - _Requirements: 29.12_

- [ ] 20. Checkpoint - Phase A2 complete
  - Build the whole solution, run all outreach tests, and review the approval, claim and opt-out paths against the requirements before the first real batch

- [ ] 21. Phase A3: after the first 30 manual approvals
  - [ ] 21.1 Implement Auto_Approve
    - `AutoApprovalService` (initial messages only, never edited, revoked or dry-run, only when all checks pass and the market policy is Approved, failed conditions recorded) and the campaign switch with the 30-manual-approval rule and the revocation of auto-approved unsent messages when switched off
    - _Requirements: 5.20 to 5.22, 11.11 to 11.15_

  - [ ] 21.2 Implement Retry all eligible
    - Bulk Retry on the delivery problems page applying the single Retry rules to every eligible Failed message of a campaign, never to Unknown, with a requeued and skipped summary
    - _Requirements: 33.14_

  - [ ] 21.3 Implement the failure rules admin screen
    - Super_Admin create, edit, deactivate and reorder of Delivery_Failure_Rules with the validation of task 6.2, audit entries for every change, and effect from the next dispatcher cycle
    - _Requirements: 33.10_

  - [ ] 21.4 Write tests for Auto_Approve
    - `Unit/Outreach/AutoApprovalServiceTests` with Moq repositories: switching on is rejected below 30 manual approvals and accepted at 30; a follow-up, an edited message, a revoked message and a dry-run message are never auto-approved; a message with any failed check stays Draft with the failed conditions recorded; nothing is auto-approved while the market policy is not Approved; switching off revokes auto-approved messages that are not yet Sending and leaves Sending ones alone
    - _Requirements: 5.21, 5.22, 11.11, 11.13, 11.14_
- [ ] 22. Phase B: follow-ups
  - [ ] 22.1 Implement follow-up due logic and review
    - Daily check that sets follow-ups to DueForReview after the delay in business days unless a blocking outcome or an Unknown message exists, the Follow_Up_Review screen with the two confirmations and the stop-on-reply warning, approval with content hash and expiry at 23:59:59 of the recipient-local day, expiry back to DueForReview, and the dispatcher check of the follow-up approval
    - _Requirements: 14.16, 15.5, 22.8 to 22.15, 19.3, 19.4_

  - [ ] 22.2 Write tests for follow-up timing and review
    - `Unit/Outreach/FollowUpServiceTests`: a follow-up becomes due exactly after the configured business days, skipping weekends; any reply outcome, an opt-out or an Unknown message keeps it from becoming due; review approval needs both confirmations; an approval expires at 23:59:59 of the recipient-local day and the follow-up returns to DueForReview; an expired or missing review approval is Cancelled by the claim check
    - _Requirements: 15.5, 22.9, 22.11, 22.12, 22.13, 22.14_

- [ ] 23. Phase B: reporting
  - [ ] 23.1 Migration `238_CreateOutreachReportingTables.sql`
    - Idempotent script for `ProspectAttribution`, `CampaignNote`, `EvaluationGroup` and `EvaluationGroupCampaign`, with their entities, DbSet registration and repositories
    - _Requirements: 27.2, 27.10, 27.14, 27.16_

  - [ ] 23.2 Checkpoint - Apply migration 238
    - The founder applies 238 to the local database and runs it a second time to confirm idempotency

  - [ ] 23.3 Implement reports, attribution, notes and evaluation groups
    - `OutreachReportService` (campaign figures, conversion rate with window and Not available rule, dry-run exclusion), attribution entry with Unknown handling, campaign notes, Evaluation_Group create, membership with audit and exclusion reasons, group report with the once-per-group prospect count and the side-by-side comparison, pages and navigation following mockup tab 6 and reuse of existing Prospecting reports where they apply
    - _Requirements: 27.1 to 27.26_

  - [ ] 23.4 Write tests for the report figures
    - `Unit/Outreach/OutreachReportCalculatorTests` on the pure figure calculation: conversion is paid divided by unique contacted rounded to 2 decimals; zero contacted gives Not available, never 0 percent; dry-run messages are excluded from every figure; a prospect contacted in two included campaigns counts once in the group; Unknown attribution is excluded from the numerator; the observation window starts at the first Accepted non-dry-run message
    - _Requirements: 27.4 to 27.9, 27.21 to 27.24_

- [ ] 24. Phase B: closing
  - [ ] 24.1 Update scenarios and schema deploy
    - Add the phase B scenarios (follow-up review in the browser, group report with real data) to the scenarios document and reflect migration 238 in `FullSchema_Deploy.sql`
    - _Requirements: 27.22, 29.12_

  - [ ] 24.2 Checkpoint - Build and run all outreach tests

- [ ] 25. Phase C: data protection tooling
  - [ ] 25.1 Implement the retention job and the subject access tool
    - `OutreachRetentionService` and a daily background service (uncontacted and contacted retention periods, engagement and hold exclusions, per-record failure handling with audit and alert, disqualified research data removal, suppression kept) and `SubjectAccessService` with its page (find by email within the business only, export without secrets, erase in one transaction with rollback, record objection with suppression and cancellation, audit entries)
    - _Requirements: 26.1 to 26.15_

  - [ ] 25.2 Write tests for retention and erasure
    - `Unit/Outreach/OutreachRetentionServiceTests` and `Integration/Outreach/SubjectAccessIntegrationTests` (skippable): an uncontacted prospect older than the period is removed and a contacted one is kept until the period after its last Accepted message; an engaged or held prospect is never removed; erasure keeps only the Suppression_Entry so a later import of the same address is still suppressed; a search never returns another business's prospect; an export contains no password, ciphertext or token
    - _Requirements: 26.1, 26.3, 26.4, 26.6, 26.7, 26.8, 26.13, 26.14_

- [ ] 26. Phase D: reply mailbox
  - [ ] 26.1 Migration `239_CreateOutreachInboxTables.sql`
    - Idempotent script for `ReplyMailbox`, `InboundMessage` (unique UID and message id keys) and `OutcomeReviewer`, the new `OutreachMessage` columns `IsReplyReceived`, `ReplyReceivedAtUtc` and `HasDeliveryEvidence`, and the foreign key from `OutcomeRecord.InboundMessageId` to `InboundMessage`, with entities, registration and repositories. The auto-recorded and review columns of `OutcomeRecord` already exist from migration 235
    - _Requirements: 34.9, 34.17, 34.22_

  - [ ] 26.2 Checkpoint - Apply migration 239
    - The founder applies 239 to the local database and runs it a second time to confirm idempotency

  - [ ] 26.3 Implement the reply mailbox configuration
    - `ReplyMailboxService` with the three modes (none, same as the sender, add new), validation, own encrypted write-only secret for a separate mailbox, Reply-To and envelope sender behaviour, IMAP connection test that opens the folder read-only with no fallback, approval reset on change, decryption failure handling, and the section on the sender account screen from the mockup
    - _Requirements: 34.1 to 34.7, 34.27_

- [ ] 27. Phase D: inbox reader and reviewed outcomes
  - [ ] 27.1 Implement the classifier and the inbox reader
    - `InboundClassifier` (match by In-Reply-To or References, or the original Message-ID of a delivery status report; uncertain match by sender address or domain; failed, delayed, automatic reply and ordinary reply classes) and `InboxReaderService` plus `OutreachInboxReaderBackgroundService` using MailKit `ImapClient` with strict TLS, read-only folder and `BODY.PEEK` so flags never change, idempotent by UID and message id, no bodies stored, effects through `DeliveryFailureService`, `DeliveryFailureActionService` and `OutcomeService`, Reply received flag with follow-up cancellation, Unknown evidence flag, dry-run exclusion, and failure alerts after repeated read errors
    - _Requirements: 34.8 to 34.18, 34.25, 34.26_

  - [ ] 27.2 Write tests for the inbound classifier and the reader rules
    - `PropertyBased/Outreach/InboundClassifierPropertyTests` and `Unit/Outreach/InboxReaderServiceTests` with sample messages: a failed delivery status report with 5.1.1 matched by Message-ID gives an automatic hard bounce; a delayed report gives a temporary failure without suppression; `Auto-Submitted: auto-replied` gives out-of-office; any other matched message gives Reply received and never an Outcome type; for any reply text, the classifier never returns opt-out, positive, question or negative (property); a message matched only by domain is uncertain and records no outcome; the same UID processed twice changes nothing; a foreign message is never flagged, moved or deleted
    - _Requirements: 34.9 to 34.16_

  - [ ] 27.3 Implement reviewed automatic outcomes
    - `OutcomeReviewService` with the review list, Confirm and Reject (reason required, removes only the suppression the outcome created, never restores cancelled messages), reviewer designation and permissions, hourly digest to the assistant recipients and reviewers through `IOutreachAdminAlert`, 24 hour reminder and administrator alert, assistant card additions (reader status, last read, pending count), and the review page following mockup tab 9
    - _Requirements: 28.20, 34.19 to 34.24_

  - [ ] 27.4 Write tests for the outcome review
    - `Unit/Outreach/OutcomeReviewServiceTests`: Reject removes only the Suppression_Entry whose `OutcomeRecordId` is the rejected outcome and never a pre-existing one; Reject does not restore cancelled messages; a user who is not the Super_Admin, the founder user or a designated reviewer is refused; a Pending outcome older than the escalation period sends one reminder and one alert, not one per cycle
    - _Requirements: 34.21, 34.22, 34.24_

- [ ] 28. Final closing
  - [ ] 28.1 Update scenarios, deploy script and notes
    - Add the phase C and D scenarios (inbox reader against the real mailbox leaves foreign mail untouched, automatic hard bounce confirmed and rejected, reminder after 24 hours, retention and subject access) to the scenarios document, reflect migration 239 in `FullSchema_Deploy.sql`, and list the remaining external launch gates for the founder
    - _Requirements: 29.12, 34.9, 34.21_

  - [ ] 28.2 Final checkpoint - Build the solution and run all outreach tests
    - Build the whole solution, run all outreach tests including the integration tests against SQL Server, and review the open points for items that need the founder's confirmation before go-live