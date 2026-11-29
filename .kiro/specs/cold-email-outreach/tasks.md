# Implementation Plan: Cold Email Outreach Pilot

## Overview

The implementation language is C# (ASP.NET Core MVC 8, EF Core, MailKit and MimeKit) plus vanilla JavaScript, as set by `design.md`. `requirements.md` and `design.md` are the source of truth wherever this file differs.

The work is split into four delivery phases, in this order:

- **Phase A, safe sending path** (tasks 1 to 17): everything needed to review, approve and send a first batch safely, including opt-out, suppression, delivery failure rules, the go-live checks, manual outcome recording and the assistant card.
- **Phase B, learning loop** (tasks 18 to 20): follow-ups and their review, attribution, campaign and regional group reports.
- **Phase C, data protection tooling** (task 21): retention job and subject access tool. Until it exists, data subject requests are handled by hand with the suppression table.
- **Phase D, inbox reader** (tasks 22 to 24): reply mailbox per sender, reply and bounce detection, reviewed automatic outcomes.

Real external sending stays impossible until a Super_Admin approves a Compliance_Policy, which depends on the external legal gates in the requirements Open Points. Dry_Run to internal test mailboxes works before that.

Database scripts are written by this plan and applied by the founder, as in earlier features: 235 to 237 for phase A, 238 for phase B and 239 for phase D. No script approves a policy or enables the assistant.

Automated tests are intentionally not part of this plan (user decision). Correctness is verified by building after each task, by code review, and by the manual scenarios in `.kiro/docs/scenarios/cold-email-outreach-testing.md` (task 17.2) which follow the Dry_Run approach of the design.

All new code follows the workspace rules: full table names with no aliases in SQL, parameters through `SqlParameter` with `?? (object)DBNull.Value`, `catch (Exception ex)` in every catch block (repositories rethrow with `throw;`), `AxGet` and `AxPost` prefixes on Ajax actions, BlockUI then SweetAlert2 on every fetch, no native `alert`, `confirm` or `prompt`, `CreatedAtUtc` on every table, `Is` or `Has` on every BIT column, and the MyChair layout rules (22px between filter and table cards, 15 rows per page).

## Tasks

- [ ] 1. Foundations
  - [ ] 1.1 Add the module key, options and enums
    - Add `PortalModules.ColdOutreach = "cold_outreach"` to `Portal.Infrastructure/Constants/PortalModules.cs` and to `All`
    - Create `OutreachOptions` (all keys of the design table, including the phase D keys) with validation that returns the list of missing or invalid keys, bind it in configuration with `EnableDispatcher` false and safe defaults, and add an `OutreachOptions` section to `appsettings.json` without any secret
    - Create the status and type enums used by the design (message status, sender account status, security mode, failure class, failure action, suppression key type and source, outcome type, review status, readiness item keys, market codes)
    - _Requirements: 1.1, 13.3, 14.7, 14.8, 30.5_

- [ ] 2. Database migrations for phase A
  - [ ] 2.1 Create migration `235_CreateOutreachSchemaAndTables.sql`
    - Create `Portal.Database/Migrations/235_CreateOutreachSchemaAndTables.sql` beginning with `USE [Portal]` and `GO`, idempotent, with the `[outreach]` schema (new business module) and the phase A tables of the design: `BusinessEnhancedModule`, `SenderAccount`, `OutreachProfile`, `CompliancePolicy`, `CampaignLimit`, `CampaignTestMailbox`, `ReadinessItem`, `ProspectEligibility`, `OutreachMessage` (with the filtered unique Dispatch_Key index, supporting indexes and `RowVersion`), `SenderDailyQuota`, `CampaignDailyQuota`, `Suppression`, `OutcomeRecord` (including the auto-recorded and review columns for phase D), `SendAttempt`, `DeliveryFailureRule` (with the check constraint that permanent classes have `RetryCount = 0`) and `AuditEntry`
    - Every table has `CreatedAtUtc DATETIME NOT NULL DEFAULT GETUTCDATE()`, BIT columns prefixed `Is` or `Has`, foreign keys named `<Table>Id`
    - _Requirements: 1.3, 2.1, 4.1, 13.6, 14.1, 21.1, 29.11, 29.12, 29.14, 32.1, 33.1, 33.2_

  - [ ] 2.2 Create migration `236_AlterProspectCampaignAndProspectForOutreach.sql`
    - Add to `[sales].[ProspectCampaign]` the columns `OutreachChannel` (default 1 Call), `SenderAccountId`, `OutreachProfileId`, `MarketCode`, `RegionLabel`, `MaxFollowUps`, `IsDryRun`, `IsOutreachPaused`, `IsAutoApprove`, `ActivatedByUserId`, `ActivatedAtUtc`, with foreign keys to the new tables, and leave the existing free-text `Market` column untouched
    - Add `NormalizedEmail` and the index `(BusinessId, NormalizedEmail)` to `[sales].[Prospect]` and back-fill it once from `Email`
    - _Requirements: 5.1, 5.3, 7.6_

  - [ ] 2.3 Create migration `237_SeedColdOutreachModuleAndAssistant.sql`
    - Idempotently add the `cold_outreach` PlanFeature to the Enterprise plan following `Seed_PlanFeature_Sales.sql`, the Business_Grant (terms not yet accepted, `IsEnabled` 0) only for the 3 Inventors Limited business found by name, the `AssistantType` row `cold_outreach` and a disabled `BusinessAssistantSetting` row for that business
    - Seed the first Outreach_Profile (Chaplin Pro, 3 Inventors Limited, Republic of Cyprus, 18 Michael Karaoli, 2108 Aglantzia, Nicosia, Cyprus, privacy URL empty), a Draft UK Compliance_Policy (no US or FR, nothing Approved), and the seven Delivery_Failure_Rules of Requirement 33 criterion 11
    - _Requirements: 1.2, 1.11, 4.3, 28.1, 28.2, 32.7, 33.11_

- [ ] 3. Entities and EF mapping
  - [ ] 3.1 Add the outreach entities and register them
    - Create entity classes under `Portal.Infrastructure/Entities/Outreach/` for every phase A table, add the new properties to `ProspectCampaign` and `Prospect`, and register the DbSets and `OnModelCreating` configuration in `PortalDbContext.cs` the way `BusinessAssistantSetting` is registered (no tenant query filter, because the dispatcher runs without a tenant)
    - Build `Portal.Infrastructure`
    - _Requirements: 29.1, 29.11_

- [ ] 4. Repositories
  - [ ] 4.1 Implement the gating, policy, profile and audit repositories
    - Create raw-SQL repositories following `BusinessAssistantSettingRepository` for `BusinessEnhancedModule`, `CompliancePolicy` (one Approved version per market), `OutreachProfile` and `AuditEntry` (insert and select only, no update or delete method)
    - Every method takes an explicit `businessId` and filters on it
    - _Requirements: 1.3, 4.1, 26.14, 32.1, 32.2, 11.9_

  - [ ] 4.2 Implement the sender account, readiness, limits and quota repositories
    - `SenderAccountRepository` (save with approval reset, status changes, lease acquire and release, `NextSendAtUtc`), `ReadinessItemRepository`, `CampaignLimitRepository` (same Get, GetAll and Upsert pattern), `CampaignTestMailboxRepository`, and the quota reserve and release SQL for `SenderDailyQuota` and `CampaignDailyQuota` exactly as in the design
    - _Requirements: 2.1, 2.14, 13.5, 14.1, 14.3, 14.4, 24.2, 28.13_

  - [ ] 4.3 Implement the message repository
    - `OutreachMessageRepository`: insert with duplicate Dispatch_Key mapped to a typed exception, every status update with the expected current status in the `WHERE` clause, the atomic Queued to Sending claim, due-message pick with `UPDLOCK, READPAST`, cancel-by-scope methods (business, campaign, sender, address, domain, prospect) used by the kill switches and opt-out, `RowVersion` checks, Unknown reconciliation and the Retry and Re-send methods
    - _Requirements: 11.2, 12.11, 13.6, 13.7, 13.8, 25.3, 30.3, 33.13_

  - [ ] 4.4 Implement the suppression, eligibility, outcome, attempt and rule repositories
    - `SuppressionRepository` (address or exact domain match, unique key), `ProspectEligibilityRepository`, `OutcomeRepository`, `SendAttemptRepository` (append only), `DeliveryFailureRuleRepository`, plus the prospect lookups needed for duplicate checks by `NormalizedEmail`
    - Build `Portal.Infrastructure`
    - _Requirements: 7.8, 7.9, 21.1, 21.3, 22.2, 33.1, 33.2_

- [ ] 5. Pure logic services
  - [ ] 5.1 Implement content, address and text helpers
    - Create the helpers with no I/O: Content_Hash (SHA-256 of subject, newline, body with normalised line endings), email normalisation and format validation, free webmail domain check, role-based or named local part classification, detection of links, web addresses and email addresses in subject or body, subject and body length limits, and the deterministic footer and message text assembly in the order of Requirement 18 criterion 4
    - _Requirements: 7.6, 8.9, 8.10, 10.4, 18.4, 18.6, 18.8_

  - [ ] 5.2 Implement `DeliveryFailureService.Classify` and rule validation
    - Match active rules first by enhanced status code, then reply code, then text pattern, highest priority first, with rules loaded once per cycle; return the matched rule or an unclassified result that fails safe with zero retries; reject saves that give a permanent class a retry count or exceed the platform maximum; parse the enhanced status code from reply text; apply the rule action (suppress address, pause sender) through the suppression and sender services
    - Ambiguous outcomes never reach this service
    - _Requirements: 33.2, 33.3, 33.4, 33.5, 33.6, 33.7, 33.8, 33.10_

  - [ ] 5.3 Implement time, window and business day helpers
    - Local date in an IANA time zone, send window check from the days mask and local start and end, effective daily limit as the lowest of the account cap, campaign limit and platform ceiling, next business day calculation (Monday to Friday, no holiday calendar), and the exponential backoff schedule
    - _Requirements: 14.5, 14.6, 14.14, 14.15, 16.4, 22.9_

- [ ] 6. Gating, senders, profile, policy and readiness services
  - [ ] 6.1 Implement the gate service and access attribute
    - `OutreachGateService.IsEntitledAsync` using the tenant-less `IsModuleInPlanAsync(businessId, module)` and the enabled grant, Super_Admin grant management with recorded terms acceptance, and `OutreachAccessAttribute` applied together with `[ModuleAccess(PortalModules.Sales)]`, returning the not-available page or a JSON failure
    - _Requirements: 1.4, 1.5, 1.6, 1.7, 1.8, 1.9, 1.10, 1.12, 29.13_

  - [ ] 6.2 Implement sender accounts, secrets and connection test
    - `SenderPasswordProtector` with the purpose string `Outreach.SenderPassword.v1` and a decrypt method used only by the mail sender and the connection test; `SenderAccountService` with all validation rules, approval, approval reset on security-relevant edits, pause and resume with reasons, the Signature field, change auditing and the clearing of readiness item 2 on sender changes; a connection test that connects, validates the certificate, authenticates and disconnects with a 30 second limit and no fallback
    - Decryption failure sets Failing, alerts administrators and aborts
    - _Requirements: 2.1 to 2.18, 3.1 to 3.10, 24.9, 31.1 to 31.5_

  - [ ] 6.3 Implement profile, compliance policy and readiness services
    - `OutreachProfileService` (validation, completeness check for activation, registration number read from `BusinessProfile`, revocation of approvals on edit, clearing readiness item 3 on opt-out related edits), `CompliancePolicyService` (create, approve with document references and confirmation, suspend, supersede, Super_Admin only, audit entries), and `ReadinessService` (four items computed per campaign, record and clear with reason, permission check for Super_Admin or the founder user)
    - _Requirements: 4.1 to 4.12, 24.1 to 24.12, 32.1 to 32.9_

  - [ ] 6.4 Checkpoint - Build
    - Build the solution and fix every compile error before continuing

- [ ] 7. Campaign configuration and import
  - [ ] 7.1 Implement campaign email configuration
    - `CampaignOutreachService`: channel, sender, profile and market validation, activation rules (Compliance_Policy of the market, profile completeness, sender Active), dry-run switch with the readiness check and approval carry-over count, test mailboxes (1 to 5, never a prospect address), campaign pause and resume, Auto_Approve rules (30 manual approvals in the business), Campaign_Limits validation against the platform ceilings, region label, and the registration number warning
    - _Requirements: 5.1 to 5.22, 23.4, 23.5, 23.9, 23.10, 23.11, 28.15, 28.16_

  - [ ] 7.2 Implement eligibility and the import extension
    - `EligibilityService` (the six conditions, free webmail block, role classification, verification with page URL, clearing verification on changes) and the import extension called by `ProspectImportService`: new columns and template, `NormalizedEmail`, recipient and company duplicates, suppression check, draft creation for sequence 1 and 2, preview columns (including link detection), re-import rules, and rejection of unreadable files
    - Preserve the existing `ExcelParser.ParseProspects` contract and the behaviour for files without the new columns
    - _Requirements: 7.1 to 7.17, 8.1 to 8.11, 21.5_

  - [ ] 7.3 Checkpoint - Build
    - Build the solution

- [ ] 8. Approval and messages
  - [ ] 8.1 Implement approval checks, message service and auto-approval
    - `ApprovalCheckService` (eligibility minus the approval itself, suppression, signature and footer elements, research source, no links or addresses, opt-out buildable, length limits), `OutreachMessageService` (edit with `RowVersion` and `IsManuallyEdited`, manual approve with audit entry and policy version, revoke, revoke on dependency change, Unknown reconciliation, Retry and Retry all eligible, correct address, re-send), and `AutoApprovalService` (initial messages only, never edited or revoked or dry-run, only when all checks pass, with the failed conditions recorded)
    - Approval does not require an Approved policy; auto-approval does
    - _Requirements: 10.1 to 10.14, 11.1 to 11.15, 12.1, 12.11, 16.8, 16.9, 33.13 to 33.15_

- [ ] 9. Message builder and mail sender
  - [ ] 9.1 Implement the message builder and mail sender
    - `OutreachMessageBuilder` in `Portal.Web/Services/Outreach` with MimeKit: multipart/alternative with one plain text part and an optional minimal HTML part, assembly in the specified order, from and Reply-To from the sender, Message-ID from the sender domain with `MimeUtils.GenerateMessageId`, follow-up In-Reply-To and References, List-Unsubscribe and List-Unsubscribe-Post, dry-run recipients and tokens
    - `OutreachMailSender` with MailKit: strict TLS and no fallback, 30 second timeouts, a connect and authenticate phase separate from the send phase, the exception classification of the design (unaccepted, rejected, ambiguous), redaction of credentials from the reply text, and a `SendAttempt` for every attempt
    - Build `Portal.Web`
    - _Requirements: 16.1 to 16.7, 16.10, 18.1 to 18.9, 19.1 to 19.7, 23.1, 23.2, 33.1_

- [ ] 10. Dispatcher
  - [ ] 10.1 Implement the dispatch service
    - `OutreachDispatchService` for one Sender_Account: lease, send window, `NextSendAtUtc` pacing, promotion of Approved messages that meet the conditions of Requirement 6, the claim transaction (all re-checks of Requirement 15 including policy and disclosure checks, quota reservation and the atomic claim in one transaction, permanent versus temporary failures), result handling by the classification table, retry scheduling with backoff and kept quota, the failure counter rule that ignores permanent recipient failures, auto-pause at the threshold, `ProspectActivity` and `Ready` to `Contacting` after Accepted, dry-run handling, and the activity log entries
    - _Requirements: 6.1 to 6.8, 12.2 to 12.10, 13.1 to 13.11, 14.1 to 14.16, 15.1 to 15.9, 16.1 to 16.7, 17.1 to 17.9, 23.7, 28.11, 30.4, 30.6, 30.7, 33.9_

  - [ ] 10.2 Implement the hosted dispatcher service
    - `OutreachDispatcherBackgroundService`: disabled unless `EnableDispatcher` and valid options, restart recovery that sets `Sending` messages claimed before process start to Unknown, parallel accounts bounded by `MaxParallelAccounts`, per-account try and catch, cancellation of unsent messages for lost entitlement, ended campaigns and paused accounts, and a clean skip when the database cannot be read
    - _Requirements: 1.13, 1.14, 2.15, 6.4, 13.2, 13.3, 13.10, 13.11, 30.4, 30.5_

  - [ ] 10.3 Checkpoint - Build
    - Build the solution

- [ ] 11. Opt-out and suppression
  - [ ] 11.1 Implement suppression, the opt-out service and the public page
    - `SuppressionService` (match, create, Super_Admin removal with reason and audit, source rules) and `OptOutService` (token lookup, one transaction for address and optional domain suppression, cancellation of unsent messages, `ProspectActivity` notes, dry-run tokens writing nothing)
    - `OptOutController` (`[AllowAnonymous]`, no cookies), GET shows the confirmation page and records nothing, POST records, repeated POST shows the same result, neutral page for every invalid token, a cookie-less time-limited confirmation nonce, and a fixed-window rate limiter per client address; standalone layout view without analytics
    - Verify that forwarded headers give the real client address behind the proxy before relying on the rate limit
    - _Requirements: 20.1 to 20.15, 21.1 to 21.13, 23.8_

- [ ] 12. Outcomes (manual recording)
  - [ ] 12.1 Implement manual outcome recording
    - `OutcomeService`: record one outcome per action with note and `ProspectActivity` in one transaction with rollback, hard bounce with the reason picked from the Permanent recipient rules and its action applied, opt-out recorded from a reply with a required reason, cascades for replies, negative replies, opt-outs and hard bounces, the 2 hard bounces in the first 20 sends campaign pause and alert (counting rule-applied hard bounces too), and cancellation of follow-ups on conversion or disqualification
    - _Requirements: 21.9, 21.10, 21.11, 22.1 to 22.8, 22.16, 22.17, 22.18, 25.11, 33.16_

- [ ] 13. Assistant card, limits and kill switches
  - [ ] 13.1 Implement the assistant card and the limits screen backend
    - `OutreachAssistantController`: card status with sent count, remaining cap, next send time and Unknown count; enable with the sender check and activity log; disable in one transaction that cancels Draft, Approved and Queued messages and rolls back on failure; limits screen save with whole-save validation, source and effective limit, one activity log entry per changed value
    - Update the existing assistants card view model so `cold_outreach` defaults to disabled and is hidden for non-entitled businesses
    - _Requirements: 14.11, 14.12, 28.1 to 28.19_

  - [ ] 13.2 Implement the kill switches
    - Pause campaign, disable assistant and pause or disable sender, each with a required reason of 1 to 500 characters, one transaction that records user, time, scope and reason and cancels unsent messages in scope, rollback on failure, the "submitted mail is not recalled" statement, and the static stop-trigger panel
    - _Requirements: 25.1 to 25.10, 17.7, 17.8_

- [ ] 14. Operator pages (phase A)
  - [ ] 14.1 Create the Outreach controller and the sender account and profile pages
    - `OutreachController` with `Ax*` actions and views under `Views/Outreach/`: sender accounts list and edit (write-only password, Signature, test connection, approve, pause with reason), outreach profile list and edit, following the mockup tabs 1 and the layout standards
    - _Requirements: 2.4, 3.1 to 3.10, 4.1 to 4.12, 29.1 to 29.10_

  - [ ] 14.2 Create the campaign email settings and go-live pages
    - Campaign email settings (channel, market, region, sender, profile, read-only limits with link, compliance policy status, Auto_Approve with the 30-approval count, dry-run, test mailboxes) and the four-item go-live checklist with scope badges, clear with reason, the DKIM note and the stop-trigger panel, following mockup tab 3
    - _Requirements: 5.1 to 5.22, 19.8, 19.9, 23.3, 24.1 to 24.12_

  - [ ] 14.3 Create the review queue and the prospect Email outreach section
    - Review queue (one message at a time with position, exact preview, Approve and next, Edit, Skip, attention list with reasons) and the prospect page partial `_EmailOutreach.cshtml` with eligibility conditions, editable draft, preview, approval state, delivery status and outcome recording, following mockup tabs 4 and 7
    - _Requirements: 8.7, 10.1 to 10.10, 11.7, 12.1, 22.1_

  - [ ] 14.4 Create the delivery problems, suppression and Super_Admin pages
    - Delivery problems list with filters, Retry, Retry all eligible, Correct address and Reconcile for Unknown; Delivery_Failure_Rule table (Super_Admin) with audit; suppression list with Super_Admin removal; grants page; Compliance_Policy page; following mockup tab 8
    - _Requirements: 1.8 to 1.12, 21.12, 21.13, 32.1 to 32.9, 33.10, 33.12 to 33.15_

  - [ ] 14.5 Extend the Ask AI prompt and the import page
    - Extend the client-side modal on `Views/Prospecting/Import.cshtml`: required Market selector, mandatory and optional research fields, the instructions of Requirement 9 (final subject and body, no signature, footer or links, role-based addresses, source URL, corporate subscriber evidence for UK), the personal data rule, the SweetAlert2 warning when no market is selected, and the new columns in the import template and preview
    - _Requirements: 7.5, 7.7, 9.1 to 9.13_

- [ ] 15. Wiring
  - [ ] 15.1 Register the components in `Program.cs`
    - Register options, repositories, services, the mail sender, the opt-out rate limiter policy and the hosted dispatcher; add the Cold Outreach entry to the navigation behind the gate; keep `EnableDispatcher` false by default
    - Build the solution
    - _Requirements: 1.4, 13.1, 20.13_

- [ ] 16. Checkpoint - Phase A build
  - Build the whole solution, fix every error, and review the diff against the requirements for the approval, claim and opt-out paths

- [ ] 17. Phase A closing
  - [ ] 17.1 Update `FullSchema_Deploy.sql`
    - Reflect migrations 235 to 237 in `Portal.Database/Migrations/FullSchema_Deploy.sql` the way earlier migrations are reflected
    - _Requirements: 29.12_

  - [ ] 17.2 Write the manual scenarios document
    - Create `.kiro/docs/scenarios/cold-email-outreach-testing.md` covering the nine Dry_Run scenarios of the design (gate, sender account, dry run with test mailboxes in Gmail and Outlook, opt-out, dispatcher safety, approval, go-live scopes, Auto_Approve, delivery failures, pacing), with the operational checks that remain open: key ring location and backup, certificate match of the mail server, forwarded headers for the rate limit, and the external legal gates
    - _Requirements: 29.12_

- [ ] 18. Phase B: follow-ups
  - [ ] 18.1 Implement follow-up due logic and review
    - Daily check that sets follow-ups to DueForReview after the delay in business days unless a blocking outcome or an Unknown message exists, the Follow_Up_Review screen with the two confirmations and the stop-on-reply warning, approval with content hash and expiry at 23:59:59 of the recipient-local day, expiry back to DueForReview, and follow-up dispatch with In-Reply-To and References
    - _Requirements: 14.16, 15.5, 22.4, 22.8 to 22.15, 19.3, 19.4_

- [ ] 19. Phase B: reporting
  - [ ] 19.1 Migration `238_CreateOutreachReportingTables.sql`
    - Idempotent script for `ProspectAttribution`, `CampaignNote`, `EvaluationGroup` and `EvaluationGroupCampaign`, with their entities, DbSet registration and repositories
    - _Requirements: 27.2, 27.10, 27.14, 27.16_

  - [ ] 19.2 Implement reports, attribution, notes and evaluation groups
    - `OutreachReportService` (campaign figures, conversion rate with window and Not available rule, dry-run exclusion), attribution entry with Unknown handling, campaign notes, Evaluation_Group create, membership with audit and exclusion reasons, group report with the once-per-group prospect count and the side-by-side comparison, pages and navigation following mockup tab 6 and reuse of existing Prospecting reports where they apply
    - _Requirements: 27.1 to 27.26_

  - [ ] 19.3 Checkpoint - Phase B build
    - Build the solution

- [ ] 20. Phase B: closing
  - [ ] 20.1 Update scenarios and schema deploy
    - Add the phase B scenarios (outcome cascades, follow-up review expiry, group report with a prospect in two campaigns) to the scenarios document and reflect migration 238 in `FullSchema_Deploy.sql`
    - _Requirements: 27.22_

- [ ] 21. Phase C: data protection tooling
  - [ ] 21.1 Implement the retention job and the subject access tool
    - `OutreachRetentionService` and a daily background service (uncontacted and contacted retention periods, engagement and hold exclusions, per-record failure handling with audit and alert, disqualified research data removal, suppression kept) and `SubjectAccessService` with its page (find by email within the business only, export without secrets, erase in one transaction with rollback, record objection with suppression and cancellation, audit entries)
    - _Requirements: 26.1 to 26.15_

- [ ] 22. Phase D: reply mailbox
  - [ ] 22.1 Migration `239_CreateOutreachInboxTables.sql`
    - Idempotent script for `ReplyMailbox`, `InboundMessage` (unique UID and message id keys) and `OutcomeReviewer`, with entities, registration and repositories. The auto-recorded and review columns of `OutcomeRecord` already exist from migration 235
    - _Requirements: 34.9, 34.17, 34.22_

  - [ ] 22.2 Implement the reply mailbox configuration
    - `ReplyMailboxService` with the three modes (none, same as the sender, add new), validation, own encrypted write-only secret for a separate mailbox, Reply-To and envelope sender behaviour, IMAP connection test that opens the folder read-only with no fallback, approval reset on change, decryption failure handling, and the section on the sender account screen from the mockup
    - _Requirements: 34.1 to 34.7, 34.27_

- [ ] 23. Phase D: inbox reader and reviewed outcomes
  - [ ] 23.1 Implement the classifier and the inbox reader
    - `InboundClassifier` (match by In-Reply-To or References, or the original Message-ID of a delivery status report; uncertain match by sender address or domain; failed, delayed, automatic reply and ordinary reply classes) and `InboxReaderService` plus `OutreachInboxReaderBackgroundService` using MailKit `ImapClient` with strict TLS, read-only folder and `BODY.PEEK` so flags never change, idempotent by UID and message id, no bodies stored, effects through `DeliveryFailureService` and `OutcomeService`, Reply received flag with follow-up cancellation, Unknown evidence flag, dry-run exclusion, and failure alerts after repeated read errors
    - _Requirements: 34.8 to 34.18, 34.25, 34.26_

  - [ ] 23.2 Implement reviewed automatic outcomes
    - `OutcomeReviewService` with the review list, Confirm and Reject (reason required, removes only the automatic suppression, never restores cancelled messages), reviewer designation and permissions, hourly digest to the assistant recipients and reviewers, 24 hour reminder and administrator alert, assistant card additions (reader status, last read, pending count), and the review page following mockup tab 9
    - _Requirements: 28.20, 34.19 to 34.24_

  - [ ] 23.3 Checkpoint - Phase D build
    - Build the solution

- [ ] 24. Final closing
  - [ ] 24.1 Update scenarios, deploy script and notes
    - Add the phase C and D scenarios (inbox reader leaves foreign mail untouched, automatic hard bounce confirmed and rejected, reminder after 24 hours, retention and subject access) to the scenarios document, reflect migration 239 in `FullSchema_Deploy.sql`, and list the remaining external launch gates for the founder
    - _Requirements: 34.9, 34.21_

  - [ ] 24.2 Final checkpoint - Build the solution
    - Build the whole solution and review the open points for items that need the founder's confirmation before go-live
