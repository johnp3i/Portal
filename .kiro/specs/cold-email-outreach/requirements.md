# Requirements Document

## Introduction

This feature adds a controlled, personalised, low-volume B2B cold email pilot to the Portal Prospecting module (Sales). The first product is Chaplin Pro (https://pro.chaplin.events, 14-day free trial, no card). The audience is UK corporate subscribers (limited companies, LLPs and similar) in event management and video production. The pilot runs only inside the internal 3 Inventors Limited tenant. The sender is the founder mailbox john@pro.chaplin.events on the existing MailEnable server, which the founder monitors in Outlook. The commercial target of 2 percent of unique contacted prospects converting to paid subscriptions is a hypothesis, not a forecast.

Source brief: `.kiro/docs/features/cold-outreach/3I_Cold_Outreach_KIRO_Brief_v1.0.md`. Where the brief and the founder decisions differ, the decisions apply. Key differences: a new `[outreach]` schema, a dedicated sender, one campaign per sender account, two-layer gating, a dry-run mode, a go-live checklist, a public opt-out page, and the exclusion of the Mixed channel.

Sender and controller: 3 Inventors Limited (registered in the Republic of Cyprus) is the organisation conducting the direct marketing and the data controller for prospecting data. Chaplin Pro is the product being promoted. The capability is reusable for later products, so legal identity, privacy notice and suppression belong to the business and the Outreach_Profile, not to a single product. Real external dispatch stays blocked for a Market until a Compliance_Policy for that Market is approved. Dry_Run to internal test mailboxes is always permitted.

The research agent (an external AI tool, not integrated) writes the final subject and body of each email in the import file. The Portal never calls an AI service. The Portal adds the signature, the product link and the legal footer deterministically.

### Why a new schema and a new sender

The existing notification stack cannot be reused for cold outreach. These are the verified reasons:

- `EmailSender` sets `ServerCertificateValidationCallback` to accept every certificate, and falls back through SslOnConnect, StartTls, Auto and finally unencrypted SMTP.
- `EmailSender` sends HTML only, cannot set custom headers, does not expose the SMTP response or the Message-ID, and uses the shared platform SMTP configuration, so outreach reputation would affect transactional mail.
- The platform mail uses the machine hostname in generated Message-IDs, which harms deliverability.
- The notification dispatcher (`NotificationDispatcherBackgroundService`) claims due rows without an atomic claim and retries after any exception. Its statuses are only Pending, Sent and Failed, and its cycle key index is not unique. This is unsafe for outreach where an ambiguous SMTP result must never be resent.

Therefore the feature uses new tables in the `[outreach]` schema, a new sender built on MimeKit and MailKit, and a new dispatcher. The existing Digital Assistants area is reused for the assistant card, settings and activity log.

### Scope

Out of scope for this feature:

- Inbound mail reading in delivery phases A to C. Reading a reply and bounce mailbox, reply and bounce detection and the reviewed automatic Outcomes are specified in Requirement 34 and delivered in phase D, after the pilot send path. Classifying the meaning of a reply text (positive, question, negative, opt-out) is never automated.
- Tracking pixels, link shorteners and attachments.
- AI API calls and automated research.
- The Mixed channel.
- Running US or France campaigns. Only a Compliance_Policy record can exist for them; with no approved policy no real sending is possible.
- Cross-tenant outreach for tenants other than 3 Inventors Limited.
- Advanced attribution.
- Automatic UK holiday handling (the operator pauses manually).
- Automated tests beyond the crucial operations. Automated tests cover the rules that decide what is sent and the dispatcher guarantees, as listed in the testing strategy of the design; everything else is verified by dry-run and manual scenarios.

Legal pages, the Business Prospecting Privacy Notice, the legitimate-interests assessment, processor agreements, the UK PECR and GDPR review and the legal opinion on Cyprus electronic communications law (Law 112(I)/2004, section 106) for cross-border unsolicited corporate email are external launch gates. This document references them only as gates, through the Compliance_Policy of a Market.

### Conflicts with existing architecture

- The company registration number already exists as `CompanyRegistrationNumber` in `[portal].[BusinessProfile]`; the Outreach_Profile reads it and does not store a copy.
- `ProspectImportService` reads the sheet named `30 Prospects` through `ExcelParser.ParseProspects`, which also resolves any `{N} Prospects` sheet. The import contract is preserved; the new columns are added as optional header aliases.
- The existing `Prospect.Email` is documented as a plain research field. A new normalised email column is added for deduplication and suppression; the existing field keeps its meaning.
- `PlanFeature` rows are keyed by plan, so a plan-level key alone cannot restrict a module to one tenant. The per-business grant table is therefore required in addition to the plan feature.
- `IPlanCheckService.IsModuleInPlanAsync(int businessId, string module)` exists as a tenant-less overload. Workers use it.

## Glossary

- **Portal**: The ASP.NET Core MVC 8 web application, including its controllers, services, repositories and hosted background services.
- **Outreach_Module**: The portal module with key `cold_outreach`, covering all pages, endpoints and workers of this feature.
- **Plan_Gate**: The check that `cold_outreach` is an included PlanFeature of the business's plan, using `IPlanCheckService.IsModuleInPlanAsync`.
- **Business_Grant**: A row in `[outreach].[BusinessEnhancedModule]` giving a business access to a module, granted by a super admin.
- **Entitled_Business**: A business that passes both the Plan_Gate and the Business_Grant check.
- **Super_Admin**: A platform user with the super admin role.
- **Operator**: A tenant user with Sales module access who manages outreach.
- **Sender_Account**: A row in `[outreach].[SenderAccount]` describing one SMTP mailbox used to send outreach.
- **Platform_Email_Account**: Any account in the existing `appsettings` email configuration (Notifications, NoReply and similar).
- **Outreach_Options**: The `OutreachOptions` configuration section holding platform ceilings (maximum daily cap, maximum campaign email daily limit, maximum follow-up delay, minimum and maximum permitted send spacing) and operational thresholds. Platform ceilings cap every value an Operator can configure.
- **Outreach_Profile**: A row in `[outreach].[OutreachProfile]` holding the sender and data controller identity and wording used by the footer and the opt-out page: legal entity, registration jurisdiction, registered office, platform (product) name, privacy notice URL (the Business Prospecting Privacy Notice), contact email, product URL and opt-out wording. The company registration number is not stored on it; it is read from the Business_Profile.
- **Outreach_Campaign**: A `ProspectCampaign` whose OutreachChannel is Email.
- **Call_Campaign**: A `ProspectCampaign` whose OutreachChannel is Call.
- **Outreach_Message**: A row in `[outreach].[OutreachMessage]` representing one initial or follow-up email to one prospect.
- **Message_Sequence**: The ordinal of a message for a prospect: 1 for the initial message, 2 for the follow-up.
- **Dispatch_Key**: The unique logical key made of business, campaign, prospect and Message_Sequence.
- **Dispatcher**: The single hosted worker that sends approved Outreach_Messages.
- **Cold_Outreach_Assistant**: The Digital Assistant card that enables or disables the Dispatcher for a business.
- **Eligible_Prospect**: A prospect that meets all email eligibility rules in Requirement 8.
- **Approval**: The recorded approval of an exact message, manual by an Operator or automatic under Auto_Approve, binding the Content_Hash, recipient, Sender_Account and campaign, and recording the Compliance_Policy version in force at that moment, if any.
- **Content_Hash**: A SHA-256 hash of the subject and body of a message exactly as stored (the final text written by the research agent or edited by the Operator). No merge fields or templates are applied.
- **Signature**: A plain text block (1 to 500 characters) stored on the Sender_Account, such as name, role, company and website, appended by the Portal after the body and the product link.
- **Auto_Approve**: A per-campaign setting, off by default, that lets the Portal approve clean initial messages automatically. It is available only after an Operator has manually approved at least 30 messages in the business.
- **Review_Queue**: The per-campaign screen that presents Draft messages one at a time, exactly as the recipient will see them, with Approve, Edit and Skip actions.
- **Suppression_Entry**: A row in `[outreach].[Suppression]` blocking contact with a normalised address or a domain.
- **Opt_Out_Token**: A non-guessable per-message token identifying one message in the public opt-out URL.
- **Dry_Run**: A campaign mode in which every message is rendered as in production but delivered only to configured test mailboxes.
- **Go_Live_Checklist**: The per-campaign view of the four launch conditions of Requirement 24: the Compliance_Policy of the Market is Approved (computed), mail authentication and opt-out tests recorded once per Sender_Account, and a Dry_Run pass recorded per campaign. It must be complete before the first real send of a campaign.
- **Compliance_Policy**: A versioned record in `[outreach].[CompliancePolicy]` per business and Market code with status Draft, Approved, Suspended or Superseded, approved by, approved at and document references (legitimate interests assessment, legal opinion, privacy notice). Real sending to a Market requires an Approved Compliance_Policy for that Market. It is checked at activation, at automatic approval and immediately before dispatch.
- **Send_Window**: The permitted days of week and start and end time, in an IANA timezone. The Send_Window of a campaign is the Send_Window of its Sender_Account; no per-campaign override exists.
- **Business_Profile**: The row in `[portal].[BusinessProfile]` edited on the existing Business Profile page, which holds `CompanyRegistrationNumber`.
- **Campaign_Limits**: The per-campaign values EmailDailyLimit and follow-up delay in Business_Days only, stored through the `BusinessAssistantSetting` pattern and edited on the Cold_Outreach_Assistant settings screen.
- **Effective_Daily_Limit**: The number of messages a campaign may send per local day, equal to the lowest of the Sender_Account Daily_Cap, the campaign EmailDailyLimit and the platform ceiling in Outreach_Options, reduced by quota already consumed on that Sender_Account that day.
- **Data_Protection_Key_Ring**: The set of ASP.NET Core Data Protection keys used to encrypt and decrypt protected data, including Sender_Account passwords and the Stripe API keys. It remains persisted as it is today (the current default, on disk).
- **Daily_Cap**: The maximum number of messages accepted per Sender_Account per local day.
- **Message_Status**: One of Draft, Approved, Queued, Sending, Accepted, Failed, Unknown, Cancelled.
- **Unknown_Status**: The Message_Status for an ambiguous SMTP result or a crash after submission. Such messages are quarantined and never retried.
- **Follow_Up_Review**: The explicit Operator review that makes a DueForReview follow-up eligible for dispatch.
- **Outcome**: A manually recorded result: positive reply, question, neutral reply, negative reply, opt-out, hard bounce, temporary delivery failure, out-of-office, or no response observed.
- **Business_Day**: Monday to Friday.
- **Admin_Alert_Service**: The existing `NotificationAdminAlertService` pattern for alerting administrators.
- **Retention_Job**: The scheduled job that removes prospect records without engagement after the applicable retention period: one period for never-contacted prospects and one for contacted prospects without engagement.
- **Subject_Access_Tool**: The find-by-email tool for access, erasure and objection requests.
- **Region**: The combination of a campaign Market code and an optional free-text Region label (for example a sub-region of the UK) used to group campaigns for evaluation.
- **Evaluation_Group**: A named set of Outreach_Campaigns of one business and one Market, chosen by an Operator, that is evaluated together against the conversion hypothesis.
- **Group_Report**: The report of an Evaluation_Group showing the figures of Requirement 27 per included campaign and in total.
- **Reply_Mailbox**: The optional per-Sender_Account setting (No reply mailbox, Same as the sender, Separate mailbox) that tells the Inbox_Reader which mailbox receives replies and bounces.
- **Inbox_Reader**: The hosted worker of delivery phase D that reads an Approved Reply_Mailbox over IMAP, matches inbound messages to sent messages and records automatic Outcomes.
- **Auto_Recorded_Outcome**: An Outcome recorded by the Inbox_Reader in an obvious error case (a failed delivery status report, a delayed one or an automatic reply). It takes effect at once and stays Pending until a reviewer confirms or rejects it.
- **DKIM_Header_Verification**: A recorded, non-gating per-Sender_Account verification that the mail server DKIM signature covers the List-Unsubscribe headers.
- **Send_Attempt**: A row in `[outreach].[SendAttempt]` recording one attempt to submit an Outreach_Message to SMTP, with its SMTP reply, enhanced status code, matched rule and decision.
- **Delivery_Failure_Rule**: A row in `[outreach].[DeliveryFailureRule]` that maps an SMTP reply (enhanced status code, reply code or text pattern) to a failure class, a retry count, a backoff and an action. It never applies to an Unknown_Status outcome.
- **Outreach_Settings**: The operational subset of Outreach_Options that a Super_Admin can change without a restart (Requirement 36). The configuration file value is the default and, for limits, the ceiling.
- **Platform_Pause**: The Super_Admin switch of Requirement 36 that stops all outreach sending of every business without cancelling anything.

## Requirements

### Requirement 1: Two-layer gating

**User Story:** As a Super_Admin, I want outreach restricted to explicitly granted tenants on an eligible plan, so that only 3 Inventors Limited can send cold email during the pilot.

#### Acceptance Criteria

1. THE Portal SHALL define the module key `cold_outreach` in `PortalModules`.
2. THE Portal SHALL provide a seed script that adds `cold_outreach` as an included PlanFeature of the Enterprise plan, following the pattern of `Seed_PlanFeature_Sales.sql`, and running the script any number of times SHALL result in exactly one `cold_outreach` PlanFeature row for that plan and no error.
3. THE Portal SHALL store Business_Grants in `[outreach].[BusinessEnhancedModule]` with BusinessId, ModuleKey, IsEnabled, GrantedByUserId, GrantedAtUtc, TermsAcceptedAtUtc and TermsAcceptedByUserId, and SHALL permit at most one row per BusinessId and ModuleKey combination.
4. WHEN a request for an outreach page or endpoint is received, THE Portal SHALL allow it only if the Sales module access check, the Plan_Gate and an enabled Business_Grant all pass.
5. WHEN a Dispatcher cycle starts, THE Dispatcher SHALL process a business only if the tenant-less overload `IsModuleInPlanAsync(businessId, module)` returns true and an enabled Business_Grant exists for that business.
6. IF a request fails the Plan_Gate or the Business_Grant check, THEN THE Portal SHALL deny the request without executing the requested action, SHALL NOT change any outreach data, and SHALL display a message indicating the module is not available for the business, or return the same message for an Ajax request with a success value of false.
7. IF a request fails the Sales module access check, THEN THE Portal SHALL deny the request without executing the requested action and SHALL NOT change any outreach data.
8. THE founder SHALL maintain Business_Grants directly as records in `[outreach].[BusinessEnhancedModule]` (create, enable, disable, terms acceptance, platform host permission), and THE Portal SHALL provide no page, endpoint or code path that creates or changes a Business_Grant, and SHALL contain no code that names a particular business.
9. THE Portal SHALL treat a Business_Grant as enabled only when IsEnabled is true and both TermsAcceptedAtUtc and TermsAcceptedByUserId are set; the database enforces this with the check constraint `CK_BusinessEnhancedModule_TermsBeforeEnable`, so a direct edit that enables a row without terms acceptance is refused, and the gate checks the same rule again.
10. THE Portal SHALL read the Business_Grant on every gate check from the database, so that a change of a record takes effect on the next request and the next Dispatcher cycle without an application restart.
11. WHEN the grant is created by the seed or migration for the pilot, THE Portal SHALL create it only for the 3 Inventors Limited business and SHALL create no Business_Grant for any other business.
12. THE Portal SHALL apply the gate of criterion 4 to every email-related part of the module: the outreach pages and endpoints, the email section of the prospect page, the email links of the Campaigns page, the Cold Outreach assistant card and its actions on the Digital Assistants page, the email part of the prospect import (no email drafts or eligibility fields for a business that fails the gate), the Email log and its menu entry, and the Dispatcher. The prospecting module itself remains available according to the plan.
13. WHEN a Business_Grant is disabled or removed, or the Plan_Gate stops passing for a business, THE Dispatcher SHALL set every Outreach_Message of that business with Message_Status Draft, Approved or Queued to Cancelled within one Dispatcher cycle, and SHALL NOT submit any message of that business to SMTP after the change.
14. IF an Outreach_Message of a business is in Message_Status Sending at the moment its gate stops passing, THEN THE Dispatcher SHALL let the in-flight submission complete, record its actual result, and SHALL NOT cancel it.
15. THE Portal SHALL provide the Super_Admin administration of this module (Sender_Accounts waiting for approval across businesses, Compliance_Policies of Requirement 32 and the Outreach_Settings of Requirement 36) on one page in the existing admin area, visible and usable only by a Super_Admin, and SHALL NOT show or edit Business_Grants on it.
16. WHEN the platform SMTP host permission (`IsPlatformSmtpAllowed`) of a Business_Grant is false, THE Dispatcher SHALL, within one Dispatcher cycle, set every Sender_Account of that business whose host equals the platform transactional SMTP host (compared case-insensitively) and whose status is Pending approval, Active or Failing to Paused with the reason "Platform mail host no longer allowed", and set every Outreach_Message of those accounts with Message_Status Draft, Approved or Queued to Cancelled with the same reason, one transaction per account; messages in Sending, Accepted, Failed and Unknown SHALL remain unchanged, and IF the transaction of an account fails, THEN THE Dispatcher SHALL roll back that account's changes, log the failure and try again in the next cycle.
17. WHILE the platform SMTP host permission of a Business_Grant is false, THE Portal SHALL reject the save (Requirement 2 criterion 9) and the resume of a Sender_Account on the platform host with a message stating that the platform mail host is not permitted for this business, and THE Dispatcher SHALL NOT submit any message through such an account, as a re-check before submission in addition to criterion 16.
18. WHEN the platform SMTP host permission is set to true again, THE Portal SHALL NOT resume any paused Sender_Account or restore any cancelled message automatically.
### Requirement 2: Sender accounts

**User Story:** As an Operator, I want to register the founder mailbox as a dedicated sender account, so that outreach never uses the platform transactional mail.

#### Acceptance Criteria

1. THE Portal SHALL store each Sender_Account with host (1 to 255 characters), port (integer 1 to 65535), security mode, username (1 to 255 characters), encrypted password, from address (valid email address, maximum 254 characters), display name (1 to 100 characters), reply-to address (optional, valid email address, maximum 254 characters), Daily_Cap (integer 1 to the maximum daily cap in Outreach_Options), Send_Window days (one or more of Monday to Sunday), Send_Window start and end (local time with minute precision), IANA timezone (which also defines the local day for quota counting), status, pause reason (maximum 500 characters), consecutive failure count (integer 0 or greater), last test result and last test time (UTC).
2. THE Portal SHALL support exactly the Sender_Account statuses Pending approval, Active, Paused and Failing.
3. IF the submitted security mode is anything other than SslOnConnect or StartTls, THEN THE Portal SHALL reject the save with an error message identifying the security mode field and SHALL leave the stored Sender_Account unchanged.
4. THE Portal SHALL allow several Sender_Accounts per business and SHALL provide list, add, edit, test, approve and pause actions for them.
5. WHEN a Sender_Account is created, THE Portal SHALL set its status to Pending approval.
6. WHEN a Super_Admin approves a Sender_Account in Pending approval status, THE Portal SHALL set its status to Active and record the approver and a UTC timestamp.
7. WHILE a Sender_Account status is Pending approval, THE Dispatcher SHALL not send any message through it.
8. IF the submitted username equals the username of any Platform_Email_Account (compared case-insensitively), THEN THE Portal SHALL reject the save with an error message stating that platform mail accounts cannot be used for outreach and SHALL leave the stored Sender_Account unchanged.
9. IF the submitted host equals the platform transactional SMTP host (compared case-insensitively) and the Business_Grant does not explicitly allow it, THEN THE Portal SHALL reject the save with an error message stating that the platform SMTP host is not permitted for this business and SHALL leave the stored Sender_Account unchanged.
10. WHERE the Business_Grant explicitly allows the platform host (`IsPlatformSmtpAllowed`, set by the founder in the database; during the pilot only on the 3 Inventors Limited row), THE Portal SHALL accept a Sender_Account on the platform SMTP host.
11. IF the submitted Daily_Cap is less than 1 or exceeds the maximum daily cap in Outreach_Options, THEN THE Portal SHALL reject the save with an error message stating the permitted range and SHALL leave the stored Sender_Account unchanged.
12. IF saving a new Sender_Account would make the number of Active and Pending approval Sender_Accounts of the business exceed the maximum active accounts per business in Outreach_Options, THEN THE Portal SHALL reject the save with an error message stating the maximum and SHALL leave the stored data unchanged.
13. IF the submitted IANA timezone is not a valid timezone identifier, or the Send_Window end is not later than its start, or no Send_Window day is selected, THEN THE Portal SHALL reject the save with an error message identifying each invalid field and SHALL leave the stored Sender_Account unchanged.
14. WHEN an Operator saves an edit that changes the host, port, security mode, username, password or from address of a Sender_Account, THE Portal SHALL set its status to Pending approval and clear the recorded approver and approval timestamp.
15. WHEN a Sender_Account is paused or disabled, THE Dispatcher SHALL set all unsent messages (Message_Status Draft, Approved or Queued) of campaigns using that account to Cancelled within one Dispatcher cycle and SHALL leave messages in Sending, Accepted, Failed and Unknown status unchanged.
16. THE Portal SHALL keep the Daily_Cap, the Send_Window and the IANA timezone as single stored values on the Sender_Account, and an edit of the Daily_Cap on the Cold_Outreach_Assistant settings screen under Requirement 28 SHALL write to that same Sender_Account value and SHALL be validated by criteria 11 and 13.
17. WHEN a Sender_Account Daily_Cap, Send_Window or IANA timezone is changed, THE Portal SHALL record the user, the previous value, the new value and the UTC time, and THE Dispatcher SHALL apply the new value from its next cycle without an application restart.
18. THE Portal SHALL store a Signature (plain text, 1 to 500 characters) on each Sender_Account, SHALL append it to every message sent through that account, SHALL block Approval of a message whose Sender_Account has no Signature, and WHEN the Signature is edited SHALL revoke the Approvals of unsent messages of campaigns using that account under Requirement 11.
19. IF a Super_Admin approves a Sender_Account whose last connection test did not succeed, or was not run after the last change of host, port, security mode, username, password or from address, THEN THE Portal SHALL reject the approval with a message asking for a successful Test connection and SHALL leave the account in Pending approval.

### Requirement 3: Sender account secrets and connection test

**User Story:** As an Operator, I want the mailbox password stored safely and testable, so that credentials are never exposed.

#### Acceptance Criteria

1. WHEN an Operator saves a Sender_Account with a non-empty password, THE Portal SHALL encrypt the password with ASP.NET Core Data Protection using a purpose string dedicated to outreach sender accounts, following the pattern of `StripeKeyEncryptionService`, and SHALL store only the ciphertext.
2. THE Portal SHALL exclude the Sender_Account password and its ciphertext from every page, response, log entry, audit entry and export.
3. WHEN an Operator saves a Sender_Account with an empty password field, THE Portal SHALL keep the stored encrypted password unchanged.
4. WHEN an Operator selects Test connection, THE Portal SHALL connect with the stored settings, validate the server certificate, authenticate, disconnect without sending any message, and store the pass or fail result and a UTC timestamp on the Sender_Account.
5. WHEN an Operator selects Test connection, THE Portal SHALL end the attempt and record a failure indicating a timeout if the connect, authenticate and disconnect sequence does not complete within 30 seconds.
6. IF the server certificate fails validation or the server does not offer the configured security mode, THEN THE Portal SHALL fail the test, display the failure reason to the Operator, store the failed result and UTC timestamp, and SHALL NOT retry with a weaker security mode.
7. IF authentication fails or the server is unreachable during Test connection, THEN THE Portal SHALL fail the test, display an error indicating the cause category (authentication or connectivity) without including the password, and store the failed result and UTC timestamp.
8. THE Portal SHALL keep certificate validation enabled for every Sender_Account operation.
9. THE Portal SHALL use an encrypted connection for every Sender_Account operation.
10. IF decryption of a stored password fails, THEN THE Portal SHALL set the Sender_Account status to Failing, record an error entry that contains no secret values, raise an alert through the Admin_Alert_Service, and abort the operation that required the password without attempting a connection.

### Requirement 4: Outreach profile

**User Story:** As an Operator, I want one profile holding the sender's legal identity, so that the email footer and the opt-out page always agree.

#### Acceptance Criteria

1. THE Portal SHALL store each Outreach_Profile with profile name (1 to 100 characters), platform name (the product promoted, 1 to 100 characters), legal entity name (the sender and data controller, 1 to 200 characters), registration jurisdiction (1 to 100 characters, for example Republic of Cyprus), registered office address (1 to 500 characters), privacy notice URL (absolute https URL, up to 2048 characters, the Business Prospecting Privacy Notice), contact and objection email (valid email address, up to 254 characters), product and trial URL (absolute https URL, up to 2048 characters), and opt-out page wording (1 to 2000 characters).
2. THE Portal SHALL NOT store a company registration number on the Outreach_Profile, and WHEN the footer or the opt-out page is rendered, THE Portal SHALL read `CompanyRegistrationNumber` from the Business_Profile of the campaign's business at render time, SHALL display it only when its trimmed value is non-empty, and SHALL NOT generate, default or invent a value.
3. THE Portal SHALL provide a first Outreach_Profile with platform name Chaplin Pro, legal entity 3 Inventors Limited, registration jurisdiction Republic of Cyprus and registered office 18 Michael Karaoli, 2108 Aglantzia, Nicosia, Cyprus, and SHALL leave the privacy notice URL empty until the Business Prospecting Privacy Notice is published, so that the profile cannot be assigned to an activated campaign before then.
4. IF a save of an Outreach_Profile contains a value that is empty where a value is required, exceeds its maximum length, or is not a valid URL or email address, THEN THE Portal SHALL reject the save, SHALL retain the previously stored values, and SHALL display an error message identifying each invalid field.
5. WHEN the footer of an email is rendered, THE Portal SHALL build it under Requirement 18 from the campaign's Outreach_Profile, and the registration number from the Business_Profile under criterion 2.
6. WHEN the opt-out page is rendered, THE Portal SHALL take legal entity, privacy URL and wording from the same Outreach_Profile as the footer of the message, and the registration number from the Business_Profile under criterion 2.
7. THE Portal SHALL require every Outreach_Campaign to reference exactly one Outreach_Profile.
8. IF an Outreach_Profile lacks a legal entity name, registration jurisdiction, registered office address, privacy notice URL or contact email, THEN THE Portal SHALL reject its assignment to an Outreach_Campaign that is being activated and SHALL display an error message listing the missing fields.
9. WHEN an Outreach_Profile is edited or the `CompanyRegistrationNumber` of the Business_Profile is edited, THE Portal SHALL apply the new values to all messages not yet sent and SHALL leave the stored content of already sent messages unchanged.
10. WHEN an Outreach_Profile is edited while Approved messages exist for campaigns using it, THE Portal SHALL invalidate those Approvals, SHALL return those messages to a state requiring a new Approval, and SHALL display to the Operator the number of Approvals invalidated.
11. WHEN the `CompanyRegistrationNumber` of the Business_Profile is edited, THE Portal SHALL leave existing Approvals valid, because the Content_Hash covers only the subject and body.
12. WHEN an Operator opens the Go_Live_Checklist or activates an Outreach_Campaign and the `CompanyRegistrationNumber` of the Business_Profile is empty, THE Portal SHALL show a SweetAlert2 warning that the registration number is empty and will be omitted from the footer and opt-out page, SHALL NOT block the activation because of it, and SHALL link to the Business Profile page.


### Requirement 5: Campaign configuration

**User Story:** As an Operator, I want to configure an email campaign, so that sending limits, sender, profile and follow-up policy are explicit.

#### Acceptance Criteria

1. THE Portal SHALL add to `ProspectCampaign` the fields OutreachChannel, SenderAccountId, maximum follow-ups, Market code, OutreachProfileId, IsDryRun, IsAutoApprove, and a Region label (optional, 1 to 100 characters), and SHALL store the EmailDailyLimit and the follow-up delay in Business_Days as Campaign_Limits in the per-campaign Cold_Outreach_Assistant settings under Requirement 28, and SHALL show those values read-only on the campaign page with a link to the assistant settings screen.
2. THE Portal SHALL support the OutreachChannel values Call and Email only.
3. WHEN the schema migration runs, THE Portal SHALL set OutreachChannel to Call for all existing campaigns and SHALL leave all other existing data unchanged.
4. THE Portal SHALL fix the maximum number of follow-ups at 1 and the default follow-up delay in the Campaign_Limits at 7 Business_Days.
5. IF an Operator submits Campaign_Limits with a follow-up delay below 1 or above the maximum follow-up delay in Outreach_Options (platform ceiling, default 30 Business_Days), THEN THE Portal SHALL reject the save with a message stating the permitted range and SHALL retain the previously saved values.
6. THE Portal SHALL require an Outreach_Campaign to reference exactly one Sender_Account, and SHALL allow one Sender_Account to serve several campaigns that share its single Daily_Cap.
7. THE Portal SHALL not provide sender pools or rotation.
8. WHILE a campaign has OutreachChannel Email, THE Portal SHALL label its target as a weekly outreach target and SHALL show email units.
9. WHILE a campaign has OutreachChannel Call, THE Portal SHALL keep the existing weekly call target labels and semantics.
10. THE Portal SHALL treat the weekly outreach target as a planning metric only, SHALL NOT block or delay any send because the target is reached or exceeded, and SHALL enforce the Effective_Daily_Limit.
11. IF an Operator submits an Outreach_Campaign with an end date before the start date, THEN THE Portal SHALL reject the save with a message naming each invalid field and SHALL retain the previously saved values.
12. IF the selected Sender_Account does not belong to the Operator's business, THEN THE Portal SHALL reject the save with an error message and SHALL retain the previously saved values.
13. THE Portal SHALL support the Market codes UK, US and FR.
14. IF the Compliance_Policy of the campaign Market is not Approved, THEN THE Portal SHALL block activation and sending for that campaign and SHALL show a message stating that the Compliance_Policy of that Market is not approved (Requirement 32).
15. IF an Operator activates an Outreach_Campaign while the Compliance_Policy of its Market is not Approved, THEN THE Portal SHALL reject the activation, SHALL leave the campaign inactive, and SHALL show a message stating that the Compliance_Policy is not approved. Dry_Run needs no approved policy.
16. WHEN a campaign is activated for email, THE Portal SHALL record the activating user and a UTC timestamp.
17. THE Portal SHALL not alter the product of any existing campaign. The inconsistency of the campaign Chaplin-Pro-30-Cyprus-Prospects showing Business Portal as its product SHALL be reported in the Open Points and left unchanged.
18. IF an Operator submits a Region label that is non-empty and longer than 100 characters or consists only of whitespace, THEN THE Portal SHALL reject the save with a message stating the permitted length and SHALL retain the previously saved values.
19. THE Portal SHALL display guidance on the Outreach_Campaign page that a campaign contains about 30 prospects, as in the existing import convention, and SHALL NOT enforce a prospect count limit.
20. THE Portal SHALL provide an Auto_Approve setting on each Outreach_Campaign, off by default, with the behaviour defined in Requirement 11.
21. IF an Operator switches Auto_Approve on while fewer than 30 messages in the business have been approved manually by an Operator (Message_Sequence 1, not dry-run, counted by approval record), THEN THE Portal SHALL reject the change, keep Auto_Approve off, and show a message stating the current count and that 30 manual approvals are needed first.
22. WHEN Auto_Approve is switched on or off, THE Portal SHALL record the user, the previous value and the UTC time, and WHEN it is switched off, THE Portal SHALL revoke under Requirement 11 the Approval of every auto-approved message of that campaign that is not yet in Sending.

### Requirement 6: Campaign dispatch eligibility

**User Story:** As an Operator, I want sending to depend on explicit conditions, so that an Active badge alone never causes a send.

#### Acceptance Criteria

1. WHERE the Cold_Outreach_Assistant is enabled for the business, the campaign status is Active, the current date is within the campaign start date and end date inclusive, and the message has a valid Approval, THE Dispatcher SHALL be permitted to submit the message.
2. WHERE the Compliance_Policy of the campaign Market is Approved and the campaign has a complete Go_Live_Checklist, THE Dispatcher SHALL be permitted to submit the message.
3. WHERE the Sender_Account status is Active and the Sender_Account is approved, THE Dispatcher SHALL be permitted to submit the message.
4. WHEN the current date passes a campaign end date, THE Dispatcher SHALL set every message of that campaign with Message_Status Draft, Approved or Queued to Cancelled within 15 minutes, and SHALL leave messages in Sending, Accepted, Failed or Unknown_Status unchanged.
5. WHILE a campaign is in Dry_Run mode, THE Dispatcher SHALL apply Requirement 23 instead of sending to prospects.
6. IF any condition in criteria 1 to 3 is not met at the moment of submission, THEN THE Dispatcher SHALL not submit the message, SHALL leave the message in its current Message_Status, and SHALL record on the message each failed condition by name together with the UTC time of the check.
7. IF the Approval is no longer valid because the Content_Hash, recipient, Sender_Account or campaign differs from the approved values, THEN THE Dispatcher SHALL not submit the message and SHALL record the Approval mismatch on the message.
8. WHEN a message submission is blocked under criterion 6 or 7, THE Dispatcher SHALL make the recorded failed conditions visible to the Operator on the message detail view.

### Requirement 7: Import contract and new columns

**User Story:** As an Operator, I want the existing workbook import extended with outreach columns, so that call imports keep working.

#### Acceptance Criteria

1. THE Portal SHALL preserve the existing import contract: sheet resolution through `ExcelParser.ParseProspects`, header row 1, data from row 2, and header-based matching with case-insensitive aliases.
2. THE Portal SHALL accept the columns Outreach Subject, Outreach Body, Corporate Legal Status and Eligibility Evidence URL (needed for email eligibility), and the optional columns Follow-up Subject and Follow-up Body.
3. WHEN an import file lacks the outreach columns, THE Portal SHALL import the prospects as before, SHALL mark them as not email-eligible, and SHALL create no Outreach_Message for them.
4. WHEN an import is performed, THE Portal SHALL recompute the qualification total and priority and SHALL ignore the workbook values of Total and Priority, as today.
5. THE Portal SHALL include the six columns listed in criterion 2 in the downloadable import template.
6. THE Portal SHALL store a normalised email value on each Prospect, equal to the address with leading and trailing whitespace removed and converted to lower case, and SHALL populate it on import and on edit.
7. WHEN the import preview is generated, THE Portal SHALL show for each row: the list of invalid or missing required fields, any recipient or company-level duplicate flag, whether a draft will be created (a non-empty subject and body for Message_Sequence 1), and whether the subject or body contains a link or web address (which blocks Approval under Requirement 18).
8. IF a row's normalised email matches a prospect of the same business in any campaign, THEN THE Portal SHALL flag the row as a recipient duplicate and SHALL not create a second prospect for that recipient.
9. IF a row's email domain matches a prospect of a different recipient in the same business, THEN THE Portal SHALL flag the row as a company-level duplicate for Operator review and SHALL still import it unless it is also a recipient duplicate.
10. WHILE a company domain has an active outreach contact (a prospect with an Outreach_Message in Queued, Sending or Accepted status, or a Follow_Up_Review pending), THE Portal SHALL block approval of messages to other contacts of that domain until the Operator overrides with a recorded reason. THE override record SHALL contain the Operator identity, the timestamp and a reason of 1 to 500 characters.
11. WHEN an existing prospect is re-imported, THE Portal SHALL leave its activity, suppression, conversion and dispatch history unchanged.
12. WHEN a re-import carries a changed subject or body for a message whose Message_Status is Draft, THE Portal SHALL replace the draft content and SHALL invalidate any existing Approval for that message.
13. IF a re-import carries changed content for a message whose Message_Status is Approved, Queued, Sending, Accepted, Failed or Unknown, THEN THE Portal SHALL keep the existing content, flag the difference in the preview, and apply the new content only after an explicit Operator action.
14. THE Portal SHALL not send or queue any message as a result of an import.
15. IF a row has an invalid email format, THEN THE Portal SHALL import the row as not email-eligible and show the reason in the preview.
16. IF an import file cannot be read as a workbook or contains no data rows, THEN THE Portal SHALL reject the whole file, create no prospects, and show an error indicating the cause.
17. THE Portal SHALL store the imported Outreach Subject and Outreach Body as the final text of the message, and SHALL NOT apply templates or merge fields to them.

### Requirement 8: Email eligibility rules

**User Story:** As an Operator, I want clear eligibility rules, so that only verified corporate recipients receive email.

#### Acceptance Criteria

1. THE Portal SHALL treat a prospect as an Eligible_Prospect only while all of the following conditions are true: (a) the prospect has a public business email address of at most 254 characters that matches the format local-part@domain, (b) the prospect has an evidence or source URL of at most 2,048 characters, (c) an Operator has verified the address against the company's public page, (d) the Corporate Legal Status is on the eligible list, (e) the prospect has an Approval whose Content_Hash matches the current rendered message, and (f) no Suppression_Entry exists for the normalised address or its domain.
2. THE Portal SHALL maintain the eligible Corporate Legal Status list in configuration, with initial values limited company and LLP, and SHALL allow further values (for example PLC) to be added in configuration only after the legal review confirms them.
3. IF the Corporate Legal Status is empty, uncertain, sole trader, ordinary partnership, or any value not on the eligible list, THEN THE Portal SHALL mark the prospect not email-eligible and SHALL exclude it from dispatch.
4. WHEN an Operator marks the address as verified, THE Portal SHALL record the Operator, a UTC timestamp and the page URL.
5. IF an Operator marks the address as verified and the page URL is empty or is not a valid absolute http or https URL of at most 2,048 characters, THEN THE Portal SHALL reject the verification, display an error indicating the missing or invalid page URL, and leave the existing verification state unchanged.
6. IF the email address, the Corporate Legal Status or the verified page URL of a prospect is changed after verification, THEN THE Portal SHALL clear the address verification and mark the prospect not email-eligible until an Operator verifies the address again.
7. WHEN an Operator opens the prospect page, THE Portal SHALL display each of the six eligibility conditions in criterion 1 as either met or missing.
8. THE Portal SHALL not treat public availability of an address as authorisation to send.
9. IF the email domain of a prospect is on the configured list of free webmail domains (for example gmail.com, outlook.com, yahoo.com, hotmail.com), THEN THE Portal SHALL mark the prospect not email-eligible, because the subscriber status cannot be verified as corporate.
10. THE Portal SHALL classify the local part of each prospect address as role-based (for example info, sales, hello, contact, enquiries, office, admin, team, from a configured list) or named, and SHALL show the classification on the prospect page as information that does not block eligibility, noting that a named address is personal data in a corporate context.
11. WHEN eligibility is evaluated in order to approve a message, THE Portal SHALL evaluate conditions (a) to (d) and (f) of criterion 1 only, because condition (e) is the result of the approval.

### Requirement 9: Ask AI prompt generator

**User Story:** As an Operator, I want the research prompt to request the fields email outreach needs, so that research output imports cleanly.

#### Acceptance Criteria

1. WHEN an Operator opens the Ask AI for prospects modal on the Prospecting import page, THE Portal SHALL offer these research fields for inclusion in the generated prompt: public business email, official website, public contact or role, phone, public evidence, research source and corporate legal status.
2. WHEN an Operator generates a prompt for an Email campaign, THE Portal SHALL mark public business email, official website, public evidence, research source and corporate legal status as mandatory in the generated prompt, and the Operator SHALL be unable to deselect them.
3. THE Portal SHALL mark named person and phone as optional in the generated prompt for an Email campaign.
4. WHEN the Portal generates a prompt, THE Portal SHALL include instructions that tell the external tool to:
   - return only real businesses with a verified public address and a source URL for each mandatory field;
   - not guess or construct email addresses or personal names;
   - label each statement as either fact or hypothesis;
   - not invent internal problems of the business.
5. WHEN the Portal generates a prompt, THE Portal SHALL include instructions that tell the external tool to omit any record with a missing mandatory field, and to score each record on the scale used by the import workbook with a per-record justification, without assigning the maximum score by default.
6. WHERE the campaign Market is UK, THE Portal SHALL include in the generated prompt an instruction to provide evidence of corporate subscriber status for each record, and an instruction to exclude sole traders and any record whose corporate subscriber status is uncertain.
7. WHEN the Portal generates a prompt, THE Portal SHALL include an instruction that output uses the column names and order of the import workbook, including the new optional columns defined in the import requirements.
8. THE Portal SHALL make zero calls to any AI service when generating a prompt, and SHALL only produce prompt text for the Operator to copy.
9. WHEN the Ask AI for prospects modal is displayed, THE Portal SHALL show the operating rule that personal data (names and email addresses of prospects) must not be pasted into external AI tools, and that the research agent returns the final email text per prospect while the Portal adds the signature, product link and legal footer.
10. IF the Operator generates a prompt without a selected campaign Market, THEN THE Portal SHALL block generation, keep the modal open with the Operator's selections retained, and show a SweetAlert2 warning indicating that a Market must be selected.
11. WHEN the Portal generates a prompt for an Email campaign, THE Portal SHALL include instructions that tell the external tool to write for each prospect a final plain text subject (at most 200 characters) and body (at most 10,000 characters), to omit any signature, sign-off name, company footer, unsubscribe wording, contact details and links or web addresses (the Portal appends them), and to personalise only from facts that appear in the public evidence and research source columns.
12. WHEN the Portal generates a prompt for an Email campaign, THE Portal SHALL include instructions that tell the external tool to prefer role-based business addresses (such as info or sales) published by the company, to exclude personal webmail addresses, and to state for any named-person address where it was published.
13. WHEN the Portal generates a prompt for an Email campaign, THE Portal SHALL include an instruction to give for each record the research source URL from which the contact details were taken, because the Portal discloses that source in the email footer.

### Requirement 10: Drafts, review queue and preview

**User Story:** As an Operator, I want to review each AI-written email exactly as the recipient will see it, edit it if needed and approve it, so that nothing reaches a prospect unreviewed unless I have chosen Auto_Approve.

#### Acceptance Criteria

1. WHEN an Operator opens a prospect page for an Outreach_Campaign, THE Portal SHALL display an Email outreach section showing the recipient address, the Sender_Account, the subject, the body, an editable draft, a preview, the Approval state (not approved, manually approved or auto-approved), the Message_Status, the next follow-up date and the manual Outcome actions.
2. THE Portal SHALL treat the subject and body imported from the workbook as the final text of the message, SHALL NOT apply templates or merge fields to them, and SHALL send them exactly as stored after any Operator edit.
3. WHEN an Operator saves an edited draft, THE Portal SHALL persist the subject and body, recompute the Content_Hash, clear any existing Approval of that message, and mark the message as manually edited so that Auto_Approve does not approve it again.
4. IF an edited draft has a subject longer than 200 characters or is empty, or has a body longer than 10,000 characters or is empty, THEN THE Portal SHALL reject the save, retain the previously saved draft, and show an error indicating which limit was violated.
5. WHEN an Operator requests a preview of a draft, THE Portal SHALL show the subject, body, product link, Signature, footer and opt-out link exactly as production sending would build them under Requirement 18.
6. THE Portal SHALL provide a Review_Queue for each Outreach_Campaign that lists the Draft initial messages (Message_Sequence 1) awaiting approval in a stable order, shows one message at a time as the recipient will see it with its position (for example "3 of 18"), and offers the actions Approve, Edit and Skip.
7. WHEN an Operator selects Approve in the Review_Queue, THE Portal SHALL apply the checks of Requirement 11, and IF they pass THEN THE Portal SHALL approve the message and show the next message, and IF they fail THEN THE Portal SHALL keep the message in view and show each unmet condition.
8. WHEN an Operator selects Skip in the Review_Queue, THE Portal SHALL leave the message in Draft status and show the next message, and the skipped message SHALL remain in the Review_Queue.
9. WHEN an Operator selects Edit in the Review_Queue, THE Portal SHALL let the Operator change the subject and body under criteria 3 and 4 and return to the same message in the queue.
10. WHILE no Draft message awaits approval in a campaign, THE Portal SHALL show an empty state in the Review_Queue stating that nothing needs review.
11. THE Portal SHALL keep the Message_Status of an Outreach_Message separate from the prospect status, so that a change to one does not change the other.
12. THE Portal SHALL store the initial message and the follow-up as separate Outreach_Messages, with Message_Sequence 1 and 2 respectively.
13. WHEN an Operator requests to read or modify a prospect or Outreach_Message, THE Portal SHALL authorise the request by business id.
14. IF a requested prospect or Outreach_Message belongs to a different business than the requesting user's business, THEN THE Portal SHALL reject the request, make no change to any data, and return a response indistinguishable from a not-found response.
15. THE Portal SHALL approve a follow-up (Message_Sequence 2) only through the Follow_Up_Review of Requirement 22, and SHALL NOT list it in the Review_Queue or approve it through criterion 7 or Requirement 11 criterion 1.

### Requirement 11: Approval

**User Story:** As an Operator, I want approvals bound to exact content, so that a changed message is never sent unreviewed.

#### Acceptance Criteria

1. WHEN an Operator approves a Draft message, THE Portal SHALL store the Content_Hash, recipient, Sender_Account, campaign, the version of the Approved Compliance_Policy of the campaign Market when one exists, approving user and a UTC timestamp, and SHALL set the Message_Status to Approved. Approval does not require an Approved Compliance_Policy, so that messages can be reviewed while the legal review is in progress; sending does.
2. WHEN an Operator edits the subject or body of an Approved message, THE Portal SHALL revoke the Approval, set the Message_Status to Draft and record the revocation in the audit trail.
3. WHEN the recipient, Sender_Account, campaign or Outreach_Profile of an Approved message changes, THE Portal SHALL revoke the Approval, set the Message_Status to Draft and record the revocation in the audit trail.
4. WHEN an Operator revokes an Approval, THE Portal SHALL set the Message_Status to Draft and record the revocation in the audit trail.
5. WHEN an Approval is revoked and the message is Queued and not yet in Sending, THE Portal SHALL set the Message_Status to Cancelled before the Dispatcher can submit it.
6. IF an Approval is revoked while the message is in Sending, Accepted or Unknown_Status, THEN THE Portal SHALL keep the Message_Status unchanged, record the revocation in the audit trail and show the Operator a notice that the message was already submitted.
7. IF the prospect does not meet the eligibility conditions evaluated for approval under Requirement 8 criterion 11 at the time of approval, THEN THE Portal SHALL reject the Approval, leave the Message_Status as Draft and show the Operator each unmet eligibility condition.
8. WHEN an Operator approves a message, THE Portal SHALL check the recipient address and domain against Suppression_Entry rows, and IF a match exists, THEN THE Portal SHALL reject the Approval, leave the Message_Status as Draft and show the Operator that the recipient is suppressed.
9. WHEN an Approval is created or revoked, THE Portal SHALL append an audit trail entry containing the acting user, a UTC timestamp, the Content_Hash and the action type (approved or revoked), and SHALL NOT permit that entry to be edited or deleted through the application.
10. WHEN the Dispatcher prepares to submit a message, THE Dispatcher SHALL recompute the Content_Hash of the rendered content, and IF it differs from the approved Content_Hash, THEN THE Dispatcher SHALL NOT send the message, SHALL revoke the Approval, SHALL set the Message_Status to Draft and SHALL raise an Admin_Alert_Service alert.
11. WHERE Auto_Approve is on for the campaign, THE Portal SHALL approve a Draft initial message (Message_Sequence 1) automatically, when the message is created by an import or when a Dispatcher cycle finds it, only if the prospect passes the eligibility evaluation of Requirement 8 criterion 11, no Suppression_Entry matches, the Compliance_Policy of the Market is Approved, the Sender_Account has a Signature, the Outreach_Profile footer elements and the research source are present, and the subject and body pass the checks of Requirement 18 criteria 8 to 9.
12. WHEN the Portal approves a message automatically, THE Portal SHALL store the same values as for a manual approval, SHALL mark the Approval as automatic with the id of the user who switched Auto_Approve on, and SHALL write an audit trail entry with action type auto-approved.
13. IF any condition in criterion 11 fails, THEN THE Portal SHALL leave the message in Draft status, SHALL record each failed condition on the message, and SHALL show the message in the Review_Queue together with the failed conditions.
14. THE Portal SHALL NOT auto-approve a follow-up (Message_Sequence 2), a message that an Operator edited or whose Approval an Operator revoked, or a message of a campaign in Dry_Run mode; these need manual approval.
15. THE Portal SHALL treat a message that was approved automatically in the same way as a manually approved message for every later rule: revocation on edit, Content_Hash check before sending, and all re-checks of Requirement 15.

### Requirement 12: Message lifecycle and prospect status

**User Story:** As an Operator, I want the message lifecycle to be consistent with the prospect lifecycle, so that the pipeline stays accurate.

#### Acceptance Criteria

1. THE Portal SHALL restrict the Message_Status of every Outreach_Message to exactly one of Draft, Approved, Queued, Sending, Accepted, Failed, Unknown and Cancelled at any time.
2. WHEN an initial message (Message_Sequence 1) becomes Accepted, THE Portal SHALL record exactly one ProspectActivity of type Email for that message, using an idempotent write keyed by the message id, so that repeating the status transition or retrying the write creates no second ProspectActivity.
3. IF the ProspectActivity write in criterion 2 fails, THEN THE Portal SHALL keep the message in Accepted status, log the failure for administrators, and retry the write at most 3 times so that the message is not sent again.
4. WHEN an initial message becomes Accepted and the prospect status is Ready, THE Portal SHALL change the prospect status to Contacting in the same database transaction as the ProspectActivity write.
5. WHEN an initial message becomes Accepted and the prospect status is not Ready, THE Portal SHALL leave the prospect status unchanged.
6. WHEN a follow-up message (Message_Sequence 2) becomes Accepted, THE Portal SHALL record exactly one ProspectActivity of type Email for that message using the idempotent write in criterion 2 and SHALL leave the prospect status unchanged.
7. THE Portal SHALL not convert a prospect to a lead automatically for any reply, Outcome or Message_Status.
8. THE Portal SHALL keep the existing explicit Convert to Lead action unchanged in behaviour and permissions.
9. THE Portal SHALL keep the meaning of the existing prospect statuses Research, Ready, Contacting, Engaged, Converted and Disqualified unchanged, and SHALL not add, remove or rename any of them.
10. IF the prospect status is Converted or Disqualified when the Dispatcher is about to send a Queued message, THEN THE Dispatcher SHALL set the message to Cancelled, SHALL not submit it to SMTP, and SHALL record the reason for cancellation on the message.
11. IF a message is in Accepted, Failed, Unknown or Cancelled status, THEN THE Portal SHALL reject any attempt to change it back to Draft, Approved, Queued or Sending, and SHALL leave the message unchanged, except the explicit Operator actions defined in Requirement 16 criteria 8 and 9 and Requirement 33 criteria 13 to 15.
12. THE Portal SHALL list in the Open Points the UI wording question of whether Converted is described as customer or as conversion to lead, without redefining the status.
13. WHEN a prospect status is set to Converted or Disqualified by any path (the status action on the prospect page, the activity form, Convert to Lead, or the Exclude action of the working list), THE Portal SHALL set every Outreach_Message of that prospect with Message_Status Draft, Approved or Queued to Cancelled at once, with the reason "Prospect converted" or "Prospect excluded (disqualified)", SHALL leave messages in Sending, Accepted, Failed and Unknown unchanged, and criterion 10 SHALL remain as the safeguard at send time.
14. THE Portal SHALL provide on the prospect working list an Exclude action for prospects in Research, Ready, Contacting or Engaged, which after a SweetAlert2 confirmation sets the status to Disqualified, and a Restore action for Disqualified prospects, which sets the status to Research and does not restore cancelled messages.

### Requirement 13: Dispatcher structure and concurrency

**User Story:** As an Operator, I want one safe worker for all mailboxes, so that no mailbox sends concurrently and no message is sent twice.

#### Acceptance Criteria

1. THE Portal SHALL run exactly one hosted Dispatcher service per application instance.
2. WHEN a Dispatcher cycle starts, THE Dispatcher SHALL load the Sender_Accounts that are enabled, approved and Active and that belong to Entitled_Businesses.
3. THE Dispatcher SHALL process different Sender_Accounts in parallel, with the number of Sender_Accounts processed at the same time limited to a maximum configured in Outreach_Options (integer from 1 to 50).
4. THE Dispatcher SHALL process the messages of one Sender_Account strictly one at a time, with at most 1 message in the Sending status per Sender_Account at any moment.
5. THE Dispatcher SHALL enforce the limit of one in-flight send per Sender_Account across all running application instances, using a database-level lock or an atomic claim.
6. THE Portal SHALL enforce a database unique index on the Dispatch_Key.
7. IF an insert would create a second Outreach_Message with the same Dispatch_Key, THEN THE Portal SHALL reject the insert, keep the existing Outreach_Message unchanged and report a duplicate error to the caller.
8. WHEN the Dispatcher claims a message, THE Dispatcher SHALL use a single atomic database update that moves the message from Queued to Sending and returns the claimed row to exactly one worker.
9. IF a worker cannot obtain the claim because the update affects 0 rows, THEN THE Dispatcher SHALL skip the message, leave its status unchanged, and not record an error.
10. WHEN the Dispatcher starts after a restart, THE Dispatcher SHALL set every message left in Sending with no recorded SMTP outcome to Unknown_Status before processing any Queued message.
11. IF an unhandled exception occurs while processing one Sender_Account, THEN THE Dispatcher SHALL log the error without secrets, leave any message of that account that has no recorded SMTP outcome in Sending until the restart rule in criterion 10 applies, and continue processing the other Sender_Accounts in the same cycle.

### Requirement 14: Quotas and pacing

**User Story:** As an Operator, I want strict daily limits and natural spacing, so that the sender's reputation is protected.

#### Acceptance Criteria

1. WHEN the Dispatcher is about to submit an Outreach_Message, THE Dispatcher SHALL atomically reserve one unit of quota against the Sender_Account Daily_Cap, the campaign EmailDailyLimit and the platform ceiling in Outreach_Options before submission, such that two concurrent reservations never together exceed any of them, and the lowest of the three SHALL win.
2. THE Dispatcher SHALL count initial messages (Message_Sequence 1) and follow-ups (Message_Sequence 2) against the same Daily_Cap and the same campaign EmailDailyLimit, and the Daily_Cap SHALL be shared by all campaigns that use the same Sender_Account.
3. THE Dispatcher SHALL count a message with Unknown_Status as consumed quota for the local day in which it was reserved, and SHALL NOT release that unit.
4. IF a message becomes Failed with a definite outcome in which the server accepted nothing (Requirements 16 and 33), THEN THE Dispatcher SHALL release the unit reserved for it within the same local day, and WHILE a retry is scheduled THE Dispatcher SHALL keep the unit reserved.
5. IF the reservation would exceed the Sender_Account Daily_Cap, the campaign EmailDailyLimit or the platform ceiling for the current local day in the Sender_Account's IANA timezone, THEN THE Dispatcher SHALL NOT submit the message, SHALL leave it in Queued status, and SHALL consider it again no earlier than the next local day.
6. WHILE the current time in the IANA timezone of the Sender_Account falls outside the Send_Window days and start-to-end times of the Sender_Account, THE Dispatcher SHALL NOT submit any message and SHALL leave Queued messages in Queued status.
7. WHEN the Dispatcher submits a message inside the Send_Window, THE Dispatcher SHALL wait a randomly chosen interval before the next submission from the same Sender_Account, where the interval is between the minimum and maximum spacing in seconds defined in Outreach_Options, and the minimum SHALL be at least 1 second and no greater than the maximum.
8. IF the Outreach_Options minimum spacing is greater than the maximum spacing or either value is missing or non-positive, THEN THE Dispatcher SHALL NOT send and SHALL raise an alert through the Admin_Alert_Service.
9. THE Dispatcher SHALL NOT send additional messages beyond the configured Daily_Cap and campaign EmailDailyLimit to compensate for messages not sent on a previous day or Send_Window (no catch-up bursts).
10. THE Portal SHALL default the pilot Send_Window to Monday to Friday, 09:00 to 16:00 in Europe/London, with a Daily_Cap of 5 and a campaign EmailDailyLimit of 5.
11. WHEN an authorised user changes the Daily_Cap or any Campaign_Limits value, THE Portal SHALL apply the change, record the user, the previous value, the new value and the UTC time of change, and make the Dispatcher use the new value from its next cycle without an application restart; IF the new value is outside its permitted range (a whole number from 1 to the platform ceiling in Outreach_Options for a cap or limit), THEN THE Portal SHALL reject the change, retain the previous value, and display an error message indicating the allowed range.
12. IF a change to the Daily_Cap or a Campaign_Limits value is attempted by a user who is not authorised, THEN THE Portal SHALL reject the change and retain the existing value.
13. THE Portal SHALL NOT allow the weekly outreach target to raise any Daily_Cap, campaign EmailDailyLimit or Send_Window limit, or to cause a send that those limits would otherwise block.
14. WHEN the local day boundary (00:00) passes in the Sender_Account's IANA timezone, THE Dispatcher SHALL start counting Daily_Cap and campaign EmailDailyLimit quota from zero for the new local day, including on days when the UTC offset changes for daylight saving.
15. THE Portal SHALL NOT allow any Campaign_Limits value to raise the Sender_Account Daily_Cap or the platform ceiling, and WHEN a campaign EmailDailyLimit is greater than the Sender_Account Daily_Cap, THE Portal SHALL accept it and SHALL display the resulting Effective_Daily_Limit.
16. WHEN the Dispatcher computes the follow-up due date, THE Dispatcher SHALL use the follow-up delay in Business_Days from the Campaign_Limits current at that moment.

### Requirement 15: Revalidation before submission

**User Story:** As an Operator, I want every send to re-check the current state, so that a revoked or blocked message never leaves.

#### Acceptance Criteria

1. WHEN the Dispatcher is about to submit an Outreach_Message, THE Dispatcher SHALL re-check each of the following against current stored state: (a) no Suppression_Entry matches the normalised recipient address or its domain, (b) the prospect status still permits contact under Requirement 8, (c) the Outreach_Campaign status is active and the current date is within the campaign start and end dates, (d) the Sender_Account Daily_Cap and the Outreach_Options platform ceilings are not exceeded, (e) the current time is inside the Send_Window in the Sender_Account's IANA timezone, (f) an Approval exists and its bound Content_Hash equals the Content_Hash recomputed from the current subject and body, (g) the business is still an Entitled_Business, (h) the Cold_Outreach_Assistant is enabled for the business, and (i) the Sender_Account status is active.
2. IF a re-check in criterion 1 fails for a permanent reason (a matching Suppression_Entry, an ineligible prospect status, a Content_Hash mismatch, a revoked Approval, an ended or cancelled Outreach_Campaign, or loss of entitlement), THEN THE Dispatcher SHALL NOT submit the message, SHALL set its Message_Status to Cancelled, and SHALL record the failed check name and the UTC time of the failure.
3. IF a re-check in criterion 1 fails for a temporary reason (Daily_Cap or platform ceiling reached, time outside the Send_Window, Cold_Outreach_Assistant disabled, Outreach_Campaign paused, or Sender_Account temporarily unavailable), THEN THE Dispatcher SHALL NOT submit the message, SHALL leave its Message_Status as Queued, and SHALL record the failed check name and the UTC time of the failure.
4. IF more than one re-check in criterion 1 fails for the same message, THEN THE Dispatcher SHALL treat the message as permanently failed when at least one failure is permanent, and SHALL record every failed check name.
5. WHEN the message has Message_Sequence 2, THE Dispatcher SHALL additionally verify that a Follow_Up_Review Approval exists for that message and that it has not expired, and IF either condition is false, THEN THE Dispatcher SHALL NOT submit the message and SHALL set its Message_Status to Cancelled with the failed check name recorded.
6. THE Dispatcher SHALL perform the re-checks in criteria 1 and 5 and the Daily_Cap quota reservation inside one database transaction that also sets the Message_Status to Sending.
7. IF the transaction in criterion 6 fails or is rolled back, THEN THE Dispatcher SHALL NOT submit the message, SHALL leave the Message_Status unchanged, and SHALL retain the quota unreserved.
8. WHEN the Dispatcher is about to submit an Outreach_Message, THE Dispatcher SHALL additionally re-check that the Compliance_Policy of the campaign Market is Approved, and IF it is Draft or Suspended, THEN THE Dispatcher SHALL treat the failure as temporary under criterion 3, SHALL leave the message Queued and SHALL record the check name. A campaign-level setting SHALL NOT override a Suspended or Superseded policy.
9. WHEN the Dispatcher is about to submit an Outreach_Message, THE Dispatcher SHALL additionally re-check from current data that the Sender_Account has a Signature, that every footer element of Requirement 18 criterion 6 is present, that the research source of the prospect is present, and that the opt-out link can be built, and IF any is missing, THEN THE Dispatcher SHALL NOT submit the message, SHALL revoke the Approval, SHALL set the Message_Status to Draft, and SHALL record each missing element.

### Requirement 16: SMTP result handling

**User Story:** As an Operator, I want SMTP outcomes recorded without blind retries, so that no message is sent twice.

#### Acceptance Criteria

1. WHEN the SMTP server accepts the message, THE Dispatcher SHALL set the Message_Status to Accepted and record the SMTP response text truncated to a maximum of 500 characters, the Message-ID, the UTC timestamp and the attempt count, in a single atomic update.
2. THE Portal SHALL display SMTP acceptance as acceptance by the server and SHALL NOT describe it as inbox delivery.
3. IF the connection fails or authentication fails before any message data is transmitted, THEN THE Dispatcher SHALL classify the failure as demonstrably unaccepted and SHALL record the failure reason and the attempt count.
4. IF a failure is demonstrably unaccepted, THEN THE Dispatcher SHALL classify it with the Delivery_Failure_Rules of Requirement 33, SHALL retry only as many times as the matched rule allows (never more than the maximum attempts in Outreach_Options, default 3, permitted range 1 to 5), using exponential backoff that starts at the backoff of the rule and doubles on each attempt, and SHALL set the Message_Status to Failed when the retries are exhausted or the rule allows none.
5. IF an authentication failure occurs before any message data is transmitted, THEN THE Dispatcher SHALL apply the matched Delivery_Failure_Rule (default: Failed without retry, Sender_Account marked as requiring attention, administrators alerted through the Admin_Alert_Service).
6. IF the SMTP server returns a permanent rejection (5xx) of the recipient or message, THEN THE Dispatcher SHALL apply the matched Delivery_Failure_Rule (default for an unmatched rejection: Failed without retry) and SHALL record the SMTP response text truncated to a maximum of 500 characters.
7. IF the outcome is ambiguous (timeout after data transmission, connection lost after data transmission, or the Dispatcher restarts while a message is in Sending status), THEN THE Dispatcher SHALL set the Message_Status to Unknown_Status, SHALL NOT retry the message automatically, and SHALL record the reason for the ambiguity.
8. WHILE a message has Unknown_Status, THE Portal SHALL list the message to the Operator for manual reconciliation and SHALL block creation and dispatch of any follow-up for that prospect until the Operator records the resolution (one of: confirmed sent, confirmed not sent), the resolver's identity and the UTC timestamp.
9. WHEN the Operator resolves an Unknown_Status message as confirmed not sent, THE Portal SHALL set its Message_Status to Failed and SHALL keep the original Dispatch_Key, so that the message is re-sent only through an explicit Operator action.
10. THE Portal SHALL NOT store or log credentials, passwords or authentication tokens that appear in provider responses or error text, and SHALL redact them before persisting any SMTP response text.
11. THE Portal SHALL document that exactly-once SMTP delivery cannot be guaranteed.

### Requirement 17: Sender account health and auto-pause

**User Story:** As an Operator, I want a failing mailbox to stop itself and alert me, so that errors do not accumulate.

#### Acceptance Criteria

1. WHEN an attempt through a Sender_Account ends with Message_Status Failed for any reason other than a Permanent recipient failure under Requirement 33 (an address the recipient server refuses, which is not a fault of the sender), THE Dispatcher SHALL increment that Sender_Account's consecutive failure counter by 1, and for a Permanent recipient failure THE Dispatcher SHALL leave the counter unchanged, so that bad prospect addresses never pause a healthy sender.
2. WHEN an attempt through a Sender_Account ends with Message_Status Accepted, THE Dispatcher SHALL reset that Sender_Account's consecutive failure counter to 0.
3. WHEN an attempt through a Sender_Account ends with Message_Status Unknown, THE Dispatcher SHALL leave that Sender_Account's consecutive failure counter unchanged.
4. WHEN a Sender_Account's consecutive failure counter reaches the failure threshold defined in Outreach_Options, THE Dispatcher SHALL set the Sender_Account status to Paused, record the pause reason as consecutive failures, and raise an alert through the Admin_Alert_Service pattern within 60 seconds.
5. WHEN a Sender_Account is set to Paused by the Dispatcher, THE Dispatcher SHALL set every Outreach_Message for that Sender_Account with Message_Status Approved or Queued to Cancelled, and SHALL leave messages with Message_Status Sending, Accepted, Failed or Unknown unchanged.
6. WHILE a Sender_Account has status Paused, THE Dispatcher SHALL NOT submit any Outreach_Message through that Sender_Account.
7. WHEN an Operator resumes a Paused Sender_Account, THE Portal SHALL require a resume reason of 1 to 500 characters, set the Sender_Account status to Active, and reset the consecutive failure counter to 0.
8. IF an Operator submits a resume request with an empty reason, a reason consisting only of whitespace, or a reason longer than 500 characters, THEN THE Portal SHALL reject the request with an error message indicating the reason requirement, and SHALL leave the Sender_Account status and failure counter unchanged.
9. WHEN a Sender_Account is paused or resumed, THE Portal SHALL write one activity-log entry recording the Sender_Account, the action (pause or resume), the reason, the actor (Dispatcher or Operator identity) and the UTC timestamp.

### Requirement 18: Message format

**User Story:** As an Operator, I want a plain, compliant email format that the Portal assembles deterministically, so that mandatory disclosures never depend on the research agent.

#### Acceptance Criteria

1. WHEN the Portal builds an Outreach_Message, THE Portal SHALL use MimeKit to produce a multipart/alternative message containing exactly one plain text part and at most one HTML part.
2. WHERE an HTML part is included, THE Portal SHALL limit the HTML part to text, paragraph, line break and anchor elements, and SHALL ensure the HTML part carries the same product link, opt-out link, Signature and footer text as the plain text part.
3. THE Portal SHALL include no tracking pixels, no remote images, no attachments and no link shorteners in any Outreach_Message.
4. THE Portal SHALL assemble each Outreach_Message from, in this order: the stored subject and body, exactly one product link line built from the Outreach_Profile product URL, the Signature of the Sender_Account, and the footer under criterion 6 including exactly one opt-out link, and SHALL NOT take the product link, Signature, footer or opt-out link from the imported text or from any AI tool.
5. THE Portal SHALL set the from address, display name and reply-to address of each Outreach_Message from the Sender_Account used for that message.
6. THE Portal SHALL build the footer deterministically with these elements: the legal entity, its registration jurisdiction and registered office address; the company registration number from the Business_Profile when present; a statement that the message is a commercial introduction to the platform name of the Outreach_Profile; a statement that the business contact details were obtained from publicly available business information at the research source of the prospect; an opt-out statement offering both the opt-out link and the option to reply to the email, and stating that opt-outs are honoured immediately; the privacy notice URL (the Business Prospecting Privacy Notice); and the contact email.
7. IF the Outreach_Profile lacks any footer element of criterion 6, or the prospect has no research source, THEN THE Portal SHALL block Approval and SHALL show an error indicating which footer elements are missing.
8. IF the subject or the body contains a link, web address or email address, THEN THE Portal SHALL block Approval (manual and automatic), SHALL show each offending text, and SHALL leave the Message_Status unchanged.
9. IF an Outreach_Message does not contain exactly one opt-out link whose Opt_Out_Token is valid for that message, THEN THE Portal SHALL block Approval and SHALL show an error indicating the opt-out link is missing or invalid.
10. THE Portal SHALL treat the final footer wording as pending legal review (see Open Points).

### Requirement 19: Message headers and threading

**User Story:** As an Operator, I want correct headers and real threading, so that messages are authentic and follow-ups group with the original.

#### Acceptance Criteria

1. WHEN the Portal builds an Outreach_Message for submission, THE Portal SHALL generate a Message-ID that is unique across all Outreach_Messages and whose right-hand side (the part after "@") equals the sending domain of the Sender_Account, and SHALL not include the machine hostname in it.
2. WHEN the Portal submits an Outreach_Message to the SMTP server, THE Portal SHALL store the generated Message-ID against that Outreach_Message, and the stored value SHALL equal the Message-ID header value sent.
3. WHEN a follow-up (Message_Sequence 2) is built and the initial Outreach_Message of the same Dispatch_Key has a stored Message-ID, THE Portal SHALL set In-Reply-To to that Message-ID, set References to that Message-ID only, and reuse the subject of the initial message unchanged, with no added prefix.
4. IF a follow-up is built and the initial Outreach_Message has no stored Message-ID, THEN THE Portal SHALL send the follow-up with no In-Reply-To header and no References header, with the subject rendered from the follow-up's own subject, and SHALL not generate a substitute value.
5. WHEN the Portal builds an Outreach_Message, THE Portal SHALL add a List-Unsubscribe header containing exactly one https URL (the Opt_Out_Token URL for that message) and exactly one mailto address, and SHALL add a List-Unsubscribe-Post header with the value `List-Unsubscribe=One-Click`.
6. IF the https URL or the mailto address for List-Unsubscribe cannot be built (for example the Outreach_Profile is missing the required value), THEN THE Portal SHALL not submit the Outreach_Message, SHALL set its Message_Status to Failed, and SHALL show the Operator an error indicating the missing opt-out value.
7. THE Portal SHALL treat the footer opt-out link as the primary opt-out mechanism, because the mail server's DKIM signature does not currently cover the List-Unsubscribe headers.
8. WHILE the DKIM_Header_Verification is not recorded for a Sender_Account, THE Portal SHALL display on the campaign page of each campaign that uses it a known-limitation notice stating that the DKIM signature may not cover the List-Unsubscribe headers and that the footer opt-out link is the primary mechanism.
9. WHEN an Operator records the DKIM_Header_Verification for a Sender_Account, THE Portal SHALL record who verified it and when (UTC), and SHALL remove the known-limitation notice for the campaigns that use that account.
10. THE Portal SHALL treat the DKIM_Header_Verification as a non-blocking verification that is not a gating item of the Go_Live_Checklist, and SHALL NOT block activation or sending because it is not recorded.

### Requirement 20: Public opt-out page

**User Story:** As a recipient, I want to opt out in one step without logging in, so that I am not contacted again.

#### Acceptance Criteria

1. THE Portal SHALL serve the opt-out page at a public route of the form `/o/{token}` on the Portal host, with no login, no cookies set and no analytics scripts.
2. THE Portal SHALL generate one non-guessable Opt_Out_Token per Outreach_Message, containing no personal data in the URL, with no expiry, and resolvable without any key that could be lost or rotated.
3. WHEN a GET request for a valid token is received, THE Portal SHALL display a confirmation page with the Outreach_Profile legal identity, the privacy notice link and a single Confirm button, and SHALL not record an opt-out.
4. WHEN a POST request confirming a valid token is received, THE Portal SHALL record the opt-out as a Suppression_Entry for the normalised recipient address with source opt-out page and a UTC timestamp, and SHALL do so within 5 seconds of receiving the request.
5. WHEN a repeated POST for the same token is received, THE Portal SHALL display the same confirmation message as for the first POST and SHALL not create a duplicate Suppression_Entry.
6. WHEN an opt-out is recorded, THE Portal SHALL display a message that the recipient will not be contacted again.
7. WHERE the recipient selects the checkbox to not contact anyone at their company, THE Portal SHALL record an additional domain-level Suppression_Entry for the recipient's email domain, in the same operation as the address-level Suppression_Entry.
8. WHERE the recipient selects a reason, THE Portal SHALL store the reason with the Suppression_Entry, truncated to a maximum of 500 characters.
9. WHEN an opt-out is recorded, THE Portal SHALL set every unsent Outreach_Message (Message_Status Draft, Approved or Queued) to the recipient address to Cancelled and, for a domain opt-out, every unsent Outreach_Message to any address at the domain, and SHALL add a ProspectActivity to each affected prospect noting the opt-out.
10. IF a message is in Message_Status Sending when the opt-out is recorded, THEN THE Portal SHALL still record the Suppression_Entry and SHALL prevent any later Message_Sequence to that address or domain from being dispatched.
11. IF the token is invalid or malformed, THEN THE Portal SHALL display a neutral page with the Outreach_Profile contact email, SHALL return the same page content for every invalid or malformed token, and SHALL not reveal whether the token ever existed.
12. IF the Suppression_Entry cannot be saved, THEN THE Portal SHALL roll back all changes from that request, display an error page asking the recipient to retry or to contact the Outreach_Profile contact email, and SHALL not display the message that the recipient will not be contacted again.
13. THE Portal SHALL rate limit the opt-out endpoints per client address using limits defined in Outreach_Options, and WHEN a limit is exceeded THE Portal SHALL reject the request with a page asking the recipient to try again later and SHALL not record an opt-out.
14. THE Portal SHALL take the opt-out base URL from configuration so that moving to another domain is a settings change that requires no code change.
15. THE Portal SHALL protect the POST endpoint against cross-site request forgery with a token that does not require cookies or a login, and IF the token is missing or invalid, THEN THE Portal SHALL reject the request and SHALL not record an opt-out.

### Requirement 21: Suppression registry

**User Story:** As an Operator, I want a tenant-wide suppression list, so that no one who objected is contacted again.

#### Acceptance Criteria

1. THE Portal SHALL store each Suppression_Entry in `[outreach].[Suppression]` keyed by business and either a normalised address or a domain, together with a reason, a source and a UTC timestamp, and SHALL reject a second entry with the same business and key.
2. THE Portal SHALL apply a Suppression_Entry to every campaign and channel of the business that owns it, and SHALL NOT apply it to any other business.
3. WHEN a Suppression_Entry exists for a domain, THE Portal SHALL treat every address at exactly that domain as suppressed, and SHALL NOT treat addresses at its subdomains as suppressed unless a separate entry exists for the subdomain.
4. WHEN a prospect is imported, approved, or about to be dispatched, THE Portal SHALL check the prospect's normalised address and domain against the business's Suppression_Entries.
5. IF a Suppression_Entry matches the recipient at import, THEN THE Portal SHALL mark the prospect as not email-eligible and SHALL NOT create an Outreach_Message for it.
6. IF a Suppression_Entry matches the recipient at approval, THEN THE Portal SHALL reject the Approval and SHALL display an error to the Operator indicating the recipient is suppressed.
7. IF a Suppression_Entry matches the recipient immediately before dispatch, THEN THE Dispatcher SHALL set the Outreach_Message to Cancelled without submitting it to SMTP and SHALL record the cancellation reason as suppression.
8. WHEN a prospect list is re-imported, THE Portal SHALL leave every existing Suppression_Entry unchanged, SHALL NOT delete, clear or modify it, and SHALL still evaluate suppression for the re-imported rows.
9. WHEN an Operator records an opt-out received by reply, THE Portal SHALL require a non-empty reason of at most 500 characters, and SHALL create a Suppression_Entry storing the Operator, UTC timestamp and note.
10. IF an Operator submits an opt-out without a reason, THEN THE Portal SHALL reject the submission, SHALL display an error indicating the reason is required, and SHALL NOT create a Suppression_Entry.
11. WHEN a hard bounce Outcome is recorded, or a Delivery_Failure_Rule with the action Suppress address is applied, THE Portal SHALL create a Suppression_Entry for the address with the source set to hard bounce, unless an entry for that address already exists.
12. WHEN a Super_Admin removes a Suppression_Entry, THE Portal SHALL require a non-empty reason of at most 500 characters, and SHALL write an audit record containing the Super_Admin, UTC timestamp, removed key and reason.
13. IF a user who is not a Super_Admin attempts to remove a Suppression_Entry, THEN THE Portal SHALL deny the request, SHALL leave the entry unchanged, and SHALL display an error indicating the user is not authorised.
14. IF a prospect has a negative stop point, or a Call_Campaign contact for that prospect has a negative stop point, THEN THE Portal SHALL treat the prospect as not email-eligible.
15. WHEN the Retention_Job removes prospect data for an address that has a Suppression_Entry, THE Retention_Job SHALL delete all prospect data for it except the Suppression_Entry's key, reason, source and UTC timestamp.

### Requirement 22: Manual outcomes and follow-up review

**User Story:** As an Operator, I want to record reply outcomes and approve follow-ups manually, so that nobody gets a follow-up after replying or objecting.

#### Acceptance Criteria

1. THE Portal SHALL allow the Operator to record exactly one Outcome per recording action, chosen from: positive reply, question, neutral reply, negative reply, opt-out, hard bounce, temporary delivery failure, out-of-office and no response observed.
2. WHEN an Outcome is recorded, THE Portal SHALL store the Outcome, a note of 0 to 1000 characters, a UTC timestamp and the Operator, and SHALL add a ProspectActivity in the same transaction.
3. IF the Outcome cannot be stored or the ProspectActivity cannot be added, THEN THE Portal SHALL roll back both, show an error indication to the Operator, and leave the prospect's messages and follow-up status unchanged.
4. WHEN a positive reply, question, neutral reply or negative reply is recorded, THE Portal SHALL set every unsent follow-up for that prospect (Message_Status Draft, Approved or Queued) to Cancelled and SHALL block unattended follow-up for that prospect.
5. WHEN a negative reply or opt-out is recorded, THE Portal SHALL set every unsent Outreach_Message for that prospect (Message_Status Draft, Approved or Queued) to Cancelled and SHALL block all further outreach to that prospect across all Outreach_Campaigns of the business.
6. WHEN an opt-out is recorded, THE Portal SHALL create a Suppression_Entry for the prospect's normalised address.
7. WHEN a hard bounce is recorded, THE Portal SHALL create a Suppression_Entry for the prospect's normalised address and SHALL set every unsent Outreach_Message for that prospect to Cancelled.
8. WHEN an out-of-office is recorded, THE Portal SHALL keep the follow-up in DueForReview or its current pre-review status, and SHALL not change its scheduled date automatically.
9. WHEN the follow-up delay, measured in Business_Days, has elapsed since the initial message reached Accepted, THE Portal SHALL set the follow-up status to DueForReview unless an Outcome blocking follow-up exists for the prospect.
10. THE Portal SHALL not make a follow-up eligible for dispatch unless a valid Follow_Up_Review Approval exists for it.
11. WHEN an Operator starts a Follow_Up_Review, THE Portal SHALL require the Operator to confirm both that the mailbox is synchronised and that replies, bounces and opt-outs have been recorded, and SHALL not allow approval until both confirmations are given.
12. WHEN an Operator approves a follow-up, THE Portal SHALL record the reviewer, the review time in UTC and the approved Content_Hash, and SHALL set the approval expiry to 23:59:59 of the recipient-local sending day.
13. IF a follow-up Approval has expired before dispatch, THEN THE Dispatcher SHALL not send the follow-up, THE Portal SHALL set its status back to DueForReview, and THE Portal SHALL require a new Follow_Up_Review.
14. IF the prospect has an Outcome of positive reply, question, neutral reply, negative reply or opt-out, or has any Outreach_Message in Unknown_Status, THEN THE Portal SHALL block follow-up approval and SHALL show an indication of the blocking reason to the Operator.
15. THE Portal SHALL display on the follow-up review screen that automatic stop-on-reply is not available and that a reply arriving after review remains a residual race.
16. WHEN a prospect is converted to a lead or disqualified, THE Portal SHALL set every pending follow-up for that prospect to Cancelled.
17. THE Portal SHALL store no personal data for an Outcome beyond the Operator, the timestamp and the note.
18. WHERE an Outcome was recorded automatically by the Inbox_Reader (Requirement 34), THE Portal SHALL show it as auto-recorded with its review status, and SHALL keep the manual recording of Outcomes available at all times.
19. WHEN an Operator records a hard bounce Outcome, THE Portal SHALL apply Requirement 33 criterion 16: the Operator selects the reason from the active Permanent recipient rules and the action of that rule is applied.

### Requirement 23: Dry-run mode

**User Story:** As an Operator, I want to rehearse a campaign without contacting prospects, so that I can verify formatting and headers safely.

#### Acceptance Criteria

1. WHILE an Outreach_Campaign has IsDryRun set, THE Dispatcher SHALL deliver every Outreach_Message only to the configured test mailboxes and SHALL NOT deliver any Outreach_Message to a prospect address.
2. WHILE an Outreach_Campaign has IsDryRun set, THE Portal SHALL render each Outreach_Message with the same footer, headers, Message-ID rules and opt-out link as a production message.
3. WHILE an Outreach_Campaign has IsDryRun set, THE Portal SHALL display a visible "Dry run" indicator on the campaign page and on every prospect page of that campaign, and SHALL mark each log entry and activity entry for that campaign as dry-run.
4. WHEN an Operator saves test mailbox addresses, THE Portal SHALL accept between 1 and 5 addresses per campaign, each of at most 254 characters.
5. IF a test mailbox address is not a syntactically valid email address, is a duplicate within the list, or equals the normalised address of any prospect in the business, THEN THE Portal SHALL reject the save, display an error identifying the offending address, and keep the previously saved test mailbox addresses unchanged.
6. WHILE an Outreach_Campaign has IsDryRun set, THE Dispatcher SHALL send to test mailboxes without requiring the test mailbox to have whitelisted the Sender_Account.
7. WHILE an Outreach_Campaign has IsDryRun set, THE Portal SHALL NOT create a ProspectActivity, SHALL NOT change a prospect status, SHALL NOT count the message toward the Daily_Cap of the Sender_Account, and SHALL NOT create a real Suppression_Entry.
8. WHILE an Outreach_Campaign has IsDryRun set, THE Portal SHALL issue Opt_Out_Tokens marked as dry-run, and WHEN a dry-run Opt_Out_Token is confirmed, THE Portal SHALL show the normal confirmation page and SHALL NOT create a Suppression_Entry.
9. IF an Operator attempts to change IsDryRun from true to false while the Go_Live_Checklist is incomplete, THEN THE Portal SHALL reject the change, keep IsDryRun true, and display an error listing each incomplete checklist item.
10. WHEN IsDryRun is changed from true to false, THE Portal SHALL keep all dry-run Outreach_Messages flagged as dry-run, SHALL exclude them from sent-message counts, Dispatch_Key uniqueness checks and follow-up eligibility, and SHALL create new Outreach_Messages for the real send.
11. WHEN IsDryRun is changed from true to false, THE Portal SHALL carry over the manual Approval of each dry-run message to its new real message only when the Content_Hash, recipient, Sender_Account and campaign are unchanged, SHALL show the Operator the number of Approvals that will carry over before the change is confirmed, and SHALL record the carry-over in the audit trail.

### Requirement 24: Go-live checklist

**User Story:** As a founder, I want each launch condition recorded once at the level where it applies (market, sender or campaign), so that every new campaign needs only the checks that are specific to it.

#### Acceptance Criteria

1. THE Portal SHALL show on each Outreach_Campaign a Go_Live_Checklist of exactly 4 gating items: (1) the Compliance_Policy of the campaign Market is Approved, which covers the published legal pages, the Business Prospecting Privacy Notice, the legitimate interests assessment and the legal opinion through its document references; (2) mail authentication verified for the sending domain of the Sender_Account (SPF, DKIM signing with d= the sending domain, DMARC alignment, PTR and blocklist check); (3) opt-out tested for the Sender_Account and Outreach_Profile (the opt-out page and the reply-based route); (4) Dry_Run passed in Gmail and Outlook for the campaign.
2. THE Portal SHALL compute item 1 from the Compliance_Policy status and SHALL NOT let a user tick it, SHALL record items 2 and 3 once per Sender_Account so that the record applies to every campaign that uses that account, and SHALL record item 4 per campaign.
3. WHEN a recorded item is completed, THE Portal SHALL record the completing user, a UTC timestamp, and an optional note or reference of at most 500 characters.
4. IF a user other than a Super_Admin or the founder user designated in Outreach_Options attempts to complete or clear a recorded item, THEN THE Portal SHALL reject the action, SHALL leave the item state unchanged, and SHALL show an error message indicating the user is not permitted.
5. IF a recorded item is already completed and a user attempts to complete it again, THEN THE Portal SHALL reject the action and SHALL keep the original user, timestamp, and note unchanged.
6. WHILE any of the 4 items is not complete for an Outreach_Campaign, THE Dispatcher SHALL not send any real message for that campaign, and Dry_Run messages delivered to the configured test mailboxes SHALL remain permitted.
7. WHEN an authorised user clears a completed recorded item, THE Portal SHALL require a reason of 1 to 500 characters, SHALL record the user, a UTC timestamp, and the reason, SHALL mark the item as not completed, and SHALL stop the Dispatcher from sending real messages that depend on it before its next send attempt.
8. IF a user clears a recorded item without providing a reason, THEN THE Portal SHALL reject the action, SHALL leave the item completed, and SHALL show a validation message indicating a reason is required.
9. WHEN the host, port, security mode, from address or sending domain of a Sender_Account is changed, THE Portal SHALL clear item 2 for that account, and WHEN the opt-out base URL or the privacy notice URL or opt-out wording of an Outreach_Profile is changed, THE Portal SHALL clear item 3 for the accounts and campaigns that use it, recording in each case the reason "settings changed" and the UTC time.
10. THE Portal SHALL show on the campaign page the status of each of the 4 items (complete or not complete), the user and UTC timestamp of each recorded item, the scope of each item (market, sender or campaign), and an overall status of complete only when all 4 items are complete.
11. THE Portal SHALL treat the DKIM_Header_Verification as a separate non-gating verification and SHALL NOT include it in the overall status.
12. THE Portal SHALL show on the campaign page the number of messages approved manually in the business against the 30 needed to unlock Auto_Approve, and SHALL NOT treat that count as a Go_Live_Checklist item.

### Requirement 25: Kill switches and escape plan

**User Story:** As an Operator, I want immediate stop controls, so that a problem can be contained within one cycle.

#### Acceptance Criteria

1. THE Portal SHALL provide an action to pause an Outreach_Campaign, an action to disable the Cold_Outreach_Assistant, and an action to pause or disable a Sender_Account, each available to an Operator of an Entitled_Business.
2. WHEN an Operator performs a kill switch action, THE Portal SHALL require a reason of 1 to 500 characters, and SHALL reject the action with a validation message and leave all state unchanged if the reason is empty or longer than 500 characters.
3. WHEN a kill switch action is accepted, THE Portal SHALL, in a single transaction, record the acting user, the UTC timestamp, the scope and the reason, and set every Outreach_Message in scope whose Message_Status is Draft, Approved or Queued to Cancelled.
4. WHEN a kill switch action is accepted, THE Portal SHALL leave Outreach_Messages with Message_Status Sending, Accepted, Failed or Unknown unchanged.
5. IF the kill switch transaction fails, THEN THE Portal SHALL roll back all changes, display an error message to the Operator, and leave the previous state in effect.
6. THE Portal SHALL display on every kill switch confirmation and result a statement that mail already submitted to the SMTP server is not recalled.
7. WHEN a kill switch is recorded, THE Dispatcher SHALL stop submitting messages in the affected scope no later than the end of the Dispatcher cycle that is running at that moment, and SHALL NOT submit any message in scope whose submission starts after the switch was recorded.
8. WHILE a campaign is paused, a Sender_Account is paused or disabled, or the Cold_Outreach_Assistant is disabled, THE Dispatcher SHALL NOT submit any Outreach_Message in the affected scope, and a paused campaign or Sender_Account SHALL resume only through an explicit Operator resume action that records the user, timestamp and reason.
9. THE Portal SHALL read the sender domain, from address, link domain, opt-out base URL and Outreach_Profile from settings stored on the Sender_Account, Outreach_Campaign or Outreach_Profile, and SHALL NOT define any of them as a code constant.
10. THE Portal SHALL display an operator checklist of documented stop triggers containing exactly these items: any spam complaint, 2 hard bounces in the first 20 sends, a provider block message, a blocklist listing, and a lawyer objection.
11. WHEN a hard bounce is recorded by the Operator or applied by a Delivery_Failure_Rule marked as a hard bounce, and the number of hard bounces among the first 20 sent messages of an Outreach_Campaign reaches 2, THE Portal SHALL pause the campaign, cancel its unsent messages as in criterion 3 with the reason "2 hard bounces in first 20 sends", and raise an alert through the Admin_Alert_Service.

### Requirement 26: Data protection features

**User Story:** As a data controller, I want retention, access and erasure tools, so that the pilot respects data subject rights.

#### Acceptance Criteria

1. WHEN the Retention_Job runs on its schedule, THE Retention_Job SHALL remove (anonymise, as in criterion 3) each prospect record that has no engagement when either the prospect has never been contacted (no Accepted message) and its age since creation exceeds the uncontacted retention period (proposed default 180 days), or the prospect was contacted and the time since its last Accepted message exceeds the contacted retention period (proposed default 365 days), where each retention period is configured in Outreach_Options as a whole number of days from 1 to 3650.
2. IF a Retention_Job run fails to remove a prospect record, THEN THE Retention_Job SHALL leave that record unchanged, continue with the remaining records, record an audit entry for the failure, and alert administrators through the Admin_Alert_Service.
3. WHEN the Portal removes, erases or anonymises a prospect, THE Portal SHALL keep a Suppression_Entry containing the normalised address or domain, reason, source and timestamp, and SHALL delete or blank every item that identifies the person or reveals message content (name, address, phone, website, contact, notes, research data, evidence, message subject, body, recipient address, Message_ID, opt-out token and every free-text note). THE Portal SHALL keep the prospect, message, outcome and attribution rows as anonymous statistical facts (campaign, status, dates, counts, outcome types), marked as anonymised with the UTC time, so that every report figure of R27 stays unchanged. Before blanking a recipient address that is suppressed by the opt-out page or by reply, THE Portal SHALL record an opt-out Outcome so that the opt-out is still counted.
4. THE Portal SHALL treat a prospect as engaged when at least one of the following exists: a reply Outcome, a conversion, or a manual retention hold.
5. WHEN an Operator searches by email address in the Subject_Access_Tool, THE Portal SHALL match the address case-insensitively within the Operator's business only, and SHALL show the matched prospect's data, messages and activity.
6. IF the Subject_Access_Tool finds no prospect for the email address within the business, THEN THE Portal SHALL display a message stating that no match was found and SHALL NOT reveal whether the address exists in another business.
7. WHEN an Operator requests an export in the Subject_Access_Tool, THE Portal SHALL provide the matched prospect's data in a downloadable file that contains no password, ciphertext or token secret, and SHALL record an audit entry with user, time and request reference.
8. WHEN an Operator confirms erasure in the Subject_Access_Tool, THE Portal SHALL delete or anonymise the prospect data and message content, retain a minimal Suppression_Entry, and record an audit entry with user, time and request reference.
9. IF erasure fails part-way, THEN THE Portal SHALL roll back all changes for that request, display an error to the Operator, and keep the prospect data intact.
10. WHEN an Operator records an objection in the Subject_Access_Tool, THE Portal SHALL create a Suppression_Entry and set every unsent Outreach_Message of that prospect (Draft, Approved or Queued) to Cancelled in the same transaction.
11. THE Portal SHALL record an audit entry for every approval (user, time, Content_Hash), go-live check, grant, suppression removal and erasure.
12. THE Portal SHALL store all outreach timestamps in UTC.
13. THE Portal SHALL ensure that no log, audit entry or export contains a password, ciphertext or token secret.
14. THE Portal SHALL filter every outreach query by business id so that no Operator can read or change another business's outreach data.
15. WHEN a prospect becomes Disqualified, THE Retention_Job SHALL delete the research data that is not needed to prevent renewed contact, and SHALL keep the Suppression_Entry, within the contacted or uncontacted period applicable to that prospect.

### Requirement 27: Reporting

**User Story:** As a founder, I want pilot results measured against the contacted cohort, so that I can judge the 2 percent hypothesis.

#### Acceptance Criteria

1. WHEN an Operator opens the report for an Outreach_Campaign, THE Portal SHALL display the following figures for that campaign: unique prospects contacted, Outreach_Messages in Message_Status Accepted, known bounces (Outcome hard bounce or temporary delivery failure, and Failed messages matched to a Delivery_Failure_Rule marked as a hard bounce), replies counted separately for each reply Outcome (positive reply, question, neutral reply, negative reply), opt-outs, trial registrations, activated trials and paid subscriptions.
2. WHEN an Operator saves a trial registration, activated trial or paid subscription for a prospect, THE Portal SHALL store the entered value with an optional note of at most 1,000 characters and SHALL record the Operator and the UTC timestamp of the entry.
3. IF an Operator enters a negative number or a non-integer count for a trial registration, activated trial or paid subscription, THEN THE Portal SHALL reject the entry, SHALL display an error message indicating which field is invalid, and SHALL retain the previously stored value.
4. IF no attribution has been entered for a prospect, THEN THE Portal SHALL display the attribution figures for that prospect as "Unknown" and SHALL exclude that prospect from the numerator and from any zero count of those figures.
5. WHEN the Portal computes the conversion rate for an Outreach_Campaign, THE Portal SHALL calculate it as paid subscriptions divided by unique prospects contacted, expressed as a percentage rounded to 2 decimal places.
6. IF unique prospects contacted is 0, THEN THE Portal SHALL display the conversion rate as "Not available" and SHALL not display 0 percent.
7. WHEN the Portal displays a conversion rate, THE Portal SHALL display the observation window start date and end date alongside it, where the start date is the UTC date of the first Accepted non-Dry_Run Outreach_Message of the campaign and the end date is the report generation date.
8. THE Portal SHALL count a prospect as contacted once per Outreach_Campaign, regardless of the number of Outreach_Messages with Message_Status Accepted sent to that prospect.
9. THE Portal SHALL exclude Outreach_Messages sent in Dry_Run mode from every report figure.
10. WHEN an Operator saves a campaign note on objections, reply patterns, onboarding friction or support requests, THE Portal SHALL store the note of 1 to 4,000 characters with its category, the Operator and the UTC timestamp.
11. WHERE an existing Prospecting reporting view applies to an Outreach_Campaign, THE Portal SHALL reuse that view and SHALL not duplicate its figures in a separate report.
12. WHEN a report list contains more than 15 rows, THE Portal SHALL display 15 rows per page with pagination controls and a "Showing X-Y of Z" total.
13. THE Portal SHALL judge the conversion hypothesis per Region across several Outreach_Campaigns through an Evaluation_Group, and SHALL keep the campaign-level report of criteria 1 to 12 unchanged and available.
14. WHEN an Operator creates an Evaluation_Group, THE Portal SHALL store a name of 1 to 100 characters, the Market, an optional Region label of 1 to 100 characters, the Operator and the UTC timestamp, and SHALL require the name to be unique within the business.
15. IF an Operator submits an Evaluation_Group with an empty name, a name or Region label longer than 100 characters, or a name already used in the business, THEN THE Portal SHALL reject the save, SHALL display an error naming each invalid field, and SHALL retain the previously stored values.
16. WHEN an Operator selects campaigns for an Evaluation_Group, THE Portal SHALL offer only Outreach_Campaigns of the Operator's business whose Market equals the Evaluation_Group Market, and SHALL allow one campaign to belong to several Evaluation_Groups.
17. WHEN an Operator adds a campaign to or removes a campaign from an Evaluation_Group, THE Portal SHALL apply the change to the next Group_Report, SHALL record the Operator, the UTC timestamp and the action, and SHALL leave every campaign-level report unchanged.
18. WHEN an Operator excludes a campaign that is a candidate under criterion 16, THE Portal SHALL accept a reason note of 0 to 500 characters and SHALL reject a longer note with an error message and retain the previous note.
19. WHEN an Operator opens a Group_Report, THE Portal SHALL list the included campaigns, and SHALL list the candidate campaigns that are excluded together with their reason notes.
20. WHEN an Operator opens a Group_Report, THE Portal SHALL display the figures of criterion 1 for each included campaign and for the group total, with dry-run Outreach_Messages excluded under criterion 9.
21. THE Portal SHALL calculate the group conversion rate as paid subscriptions across the included campaigns divided by unique prospects contacted across the included campaigns, expressed as a percentage rounded to 2 decimal places.
22. THE Portal SHALL count a prospect once per Evaluation_Group as contacted, and SHALL count the attribution entries of that prospect once per Evaluation_Group, even when the prospect was contacted in several included campaigns.
23. IF unique prospects contacted across the included campaigns is 0, THEN THE Portal SHALL display the group conversion rate as "Not available" and SHALL NOT display 0 percent.
24. WHEN the Portal displays a group conversion rate, THE Portal SHALL display the observation window start date and end date alongside it, where the start date is the UTC date of the earliest first Accepted non-Dry_Run Outreach_Message among the included campaigns and the end date is the report generation date.
25. WHEN an Operator opens the Group_Report comparison, THE Portal SHALL display side by side for each included campaign the subject of its initial message (or the number of distinct subjects when more than one is in use), its EmailDailyLimit and its Effective_Daily_Limit, so that the Operator can review the message and the intensity.
26. WHEN an Operator opens the list of Evaluation_Groups or a Group_Report list with more than 15 rows, THE Portal SHALL apply criterion 12.

### Requirement 28: Cold Outreach assistant card

**User Story:** As an Operator, I want to control sending from the Digital Assistants area, so that enabling and pausing follows the existing pattern.

#### Acceptance Criteria

1. THE Portal SHALL add a Cold Outreach card in the Digital Assistants area, registered as a row in `[notification].[AssistantType]` and using the existing `BusinessAssistantSetting` pattern for settings and the existing activity-log pattern.
2. THE Portal SHALL set the Cold_Outreach_Assistant to disabled by default for every business, including businesses created after deployment and businesses with no existing `BusinessAssistantSetting` row for the assistant.
3. IF a business is not an Entitled_Business, THEN THE Portal SHALL omit the Cold_Outreach_Assistant card from the Digital Assistants area and SHALL reject any enable, disable or settings request for the assistant from that business with an error indicating the module is not available.
4. THE Portal SHALL store in the assistant settings a reference to the Sender_Account and SHALL store no secrets, where secrets are SMTP passwords, API keys and Opt_Out_Token values.
5. WHEN an Operator enables the assistant, THE Portal SHALL set the assistant to enabled and record the user and a UTC timestamp in the activity log.
6. IF an Operator enables the assistant and the settings contain no reference to a Sender_Account, or the referenced Sender_Account does not exist, THEN THE Portal SHALL keep the assistant disabled, SHALL display an error indicating that a valid Sender_Account is required, and SHALL write no enable entry to the activity log.
7. WHEN an Operator disables or pauses the assistant, THE Portal SHALL, within a single transaction, set the assistant to disabled, change every Outreach_Message of the business that is in Draft, Approved or Queued status to Cancelled, and record the user, a UTC timestamp and the number of cancelled messages in the activity log.
8. IF the cancellation in criterion 7 fails, THEN THE Portal SHALL roll back the transaction, leave the assistant state and all Message_Status values unchanged, and display an error indicating that the pause did not complete.
9. WHEN the Dispatcher finds an Outreach_Message already in Sending status at the time the assistant is disabled, THE Dispatcher SHALL allow that submission to finish and SHALL record its resulting Message_Status without starting any further sends for the business.
10. WHEN the Cold_Outreach_Assistant card is loaded or refreshed, THE Portal SHALL display the current local day's sent count and remaining Daily_Cap (both computed in the Sender_Account's timezone), the next scheduled send time in that timezone or an indication that none is scheduled, and the number of messages in Unknown_Status.
11. WHEN an Outreach_Message reaches Accepted, Failed or Unknown_Status, THE Portal SHALL write one activity-log entry for that message containing the message identifier, the Message_Sequence, the resulting Message_Status and a UTC timestamp, and containing no secrets and no message body.
12. THE Portal SHALL provide on the Cold_Outreach_Assistant settings screen, for each Outreach_Campaign of the business, editable fields for the EmailDailyLimit and the follow-up delay in Business_Days, and for the referenced Sender_Account an editable Daily_Cap.
13. THE Portal SHALL store the Campaign_Limits of each campaign through the existing `BusinessAssistantSetting` pattern, keyed by business, assistant and campaign, and SHALL store the Daily_Cap on the Sender_Account under Requirement 2 criterion 16.
14. THE Portal SHALL show on the settings screen, for each value, its source (Sender_Account, Campaign_Limits, Outreach_Options default or platform ceiling), and SHALL show the resulting Effective_Daily_Limit, being the lowest of the Sender_Account Daily_Cap, the campaign EmailDailyLimit and the platform ceiling.
15. WHEN an Operator saves settings, THE Portal SHALL validate each value against Requirement 14 criterion 11 and Requirement 2 criterion 11, and the follow-up delay against Requirement 5 criterion 5.
16. IF any submitted value is invalid or exceeds its platform ceiling, THEN THE Portal SHALL reject the whole save, SHALL retain every previously saved value, and SHALL show a SweetAlert2 error naming each invalid field and its permitted range.
17. WHEN a setting value changes, THE Portal SHALL write one activity-log entry per changed value containing the setting name, the campaign (when applicable), the previous value, the new value, the acting user and the UTC timestamp.
18. WHEN settings are saved, THE Dispatcher SHALL use the new values from its next cycle without an application restart, and SHALL NOT alter any message already in Sending.
19. WHERE no Campaign_Limits are saved for a campaign, THE Portal SHALL use the defaults of Requirement 14 criterion 10 and a follow-up delay of 7 Business_Days.
20. WHEN delivery phase D is enabled, THE Portal SHALL show on the Cold_Outreach_Assistant card the Reply_Mailbox status, the time of the last read, the number of Pending auto-recorded Outcomes, and SHALL provide in the assistant settings the designated outcome reviewers, the notification recipients and the escalation period of Requirement 34, with changes recorded in the activity log.

### Requirement 29: User interface and coding standards

**User Story:** As a developer, I want the feature to follow workspace conventions, so that it fits the existing code.

#### Acceptance Criteria

1. THE Portal SHALL implement every Outreach_Module feature as Controller to Service to Repository, with all SQL execution located in repository classes and no SQL statements or DbContext calls in controllers or services.
2. THE Portal SHALL execute every Outreach_Module SQL statement through `SqlParameter` objects, SHALL pass `DBNull.Value` for every null parameter value, SHALL reference tables by full table name, and SHALL not use table aliases.
3. THE Portal SHALL declare every catch block in the Outreach_Module as `catch (Exception ex)`, and every repository catch block SHALL rethrow with `throw;`.
4. THE Portal SHALL prefix the name of every Outreach_Module controller action called by Ajax with `AxGet` for GET requests or `AxPost` for POST requests.
5. IF a POST request to an Outreach_Module action lacks a valid antiforgery token, THEN THE Portal SHALL reject the request, SHALL not execute the action, and SHALL return a JSON response with `success` set to false and a `message` value.
6. WHEN an Outreach_Module page issues an Ajax request, THE Portal SHALL use vanilla `fetch` with no jQuery, SHALL call `BlockUI.show` before the request, and SHALL call `BlockUI.hide` on both the success path and the error path before showing any SweetAlert2 dialog.
7. IF an Outreach_Module Ajax request fails or returns `success` set to false, THEN THE Portal SHALL show a SweetAlert2 dialog with the error icon and a message describing the failure, and SHALL leave the page data unchanged.
8. THE Portal SHALL display Outreach_Module user feedback and confirmations only with SweetAlert2, and SHALL not call native `alert`, `confirm` or `prompt`.
9. WHEN an Operator or Super_Admin starts a cancel, revoke, delete, erase or pause action, THE Portal SHALL show a SweetAlert2 confirmation dialog with a cancel button and SHALL send the request only after the user selects the confirm button.
10. THE Portal SHALL render Outreach_Module pages with the MyChair design system, with each content section in a glass card-pad card, with 22px bottom margin between a filter card and a table card, and with 15 rows per page in list tables.
11. THE Portal SHALL create every new Outreach_Module table with a `CreatedAtUtc` column of type DATETIME NOT NULL with default `GETUTCDATE()`, SHALL prefix every BIT column with `Is` or `Has`, and SHALL name every foreign key column as the referenced table name followed by `Id`.
12. THE Portal SHALL provide Outreach_Module SQL scripts numbered consecutively starting at 235 with no gaps, each beginning with `USE [Portal]` followed by `GO`, and each producing no error and no data change when run a second time against the same database.
13. THE Portal SHALL apply `[ModuleAccess(PortalModules.Sales)]` to every Outreach_Module controller, in addition to the Requirement 1 checks.
14. THE Portal SHALL create all Outreach_Module tables in the `[outreach]` schema and none in `[dbo]`.

### Requirement 30: Error states

**User Story:** As an Operator, I want clear errors, so that I can act when something fails.

#### Acceptance Criteria

1. IF an AJAX request to the Portal fails at the network level, returns a non-success HTTP response, or returns success false, THEN THE Portal SHALL hide BlockUI within 500 milliseconds of receiving the outcome and SHALL show a SweetAlert2 error with the icon type error, using the returned message when one is present and a generic error message otherwise.
2. IF an AJAX request receives no response within 30 seconds, THEN THE Portal SHALL treat the request as failed under criterion 1 and SHALL leave the Operator's unsaved form input unchanged.
3. IF a concurrent edit changes an Outreach_Message between load and save, THEN THE Portal SHALL reject the save, SHALL leave the stored message unchanged, and SHALL show a SweetAlert2 warning asking the Operator to reload.
4. IF the Dispatcher cannot read the database, THEN THE Dispatcher SHALL skip the current cycle without sending any Outreach_Message, SHALL leave every Message_Status unchanged, SHALL log the error, and SHALL retry at the next scheduled cycle.
5. IF a required Outreach_Options value is missing at startup, THEN THE Portal SHALL log the missing key name and SHALL keep the Dispatcher disabled until the Portal is restarted with the value present.
6. IF a rendering error occurs for an Outreach_Message, THEN THE Dispatcher SHALL set its Message_Status to Failed, SHALL record the error reason, SHALL not submit any part of the message to SMTP, and SHALL not retry that message.
7. IF the Dispatcher cannot read the Sender_Account or Outreach_Options values needed to send a message after it has been claimed, THEN THE Dispatcher SHALL return the message to its prior Message_Status, SHALL not send it, and SHALL log the error.

### Requirement 31: Data Protection key ring handling

**User Story:** As a platform owner, I want the outreach feature to use Data Protection without changing how the key ring is persisted, so that existing encrypted data is unaffected and a lost key ring is handled safely.

#### Acceptance Criteria

1. THE Portal SHALL keep the persistence of the Data_Protection_Key_Ring exactly as it is today (the current default, on disk) and SHALL NOT add custom key storage, key import or a switch-over for this feature.
2. THE Portal SHALL protect Sender_Account passwords with a purpose string dedicated to outreach and SHALL NOT change the purpose strings or the application name of any existing Data Protection consumer, including `StripeApiKeys.v1`.
3. THE Portal SHALL NOT write key material to any log, audit entry, alert, response or export.
4. IF decryption of a Sender_Account password fails (for example because the key ring was lost), THEN THE Portal SHALL apply Requirement 3 criterion 10: the account becomes Failing, an alert is raised and nothing is sent through it.
5. WHILE a Sender_Account has status Failing because decryption of its password failed, THE Portal SHALL display on the Sender_Account screen a message telling the Operator that the password must be re-entered.

### Requirement 32: Jurisdiction compliance policy

**User Story:** As a founder, I want sending to each Market to depend on one approved, versioned compliance policy, so that real dispatch cannot start before the legal review of that Market is complete and a campaign cannot override it.

#### Acceptance Criteria

1. THE Portal SHALL store Compliance_Policies in `[outreach].[CompliancePolicy]` per business and Market code, each with a version number, a status (Draft, Approved, Suspended or Superseded), approved by, approved at, document references (up to 1,000 characters, for example the legitimate interests assessment, the legal opinion and the privacy notice) and a note.
2. THE Portal SHALL allow at most one Approved Compliance_Policy per business and Market code, and WHEN a new version is approved, THE Portal SHALL set the previously Approved version to Superseded.
3. THE Portal SHALL allow only a Super_Admin to create, approve, suspend or supersede a Compliance_Policy.
4. IF a Super_Admin approves a Compliance_Policy with empty document references or without confirming that the external launch gates in the Open Points are complete, THEN THE Portal SHALL reject the approval, keep the status unchanged, and show a message naming the missing item.
5. WHEN a Compliance_Policy is suspended, THE Dispatcher SHALL stop submitting messages for that Market within one Dispatcher cycle, SHALL keep Queued messages Queued, and the campaign pages of that Market SHALL show a notice that the policy is suspended.
6. THE Portal SHALL check the Compliance_Policy status at campaign activation, at automatic approval and immediately before dispatch under Requirement 15, and SHALL NOT allow any campaign setting to override a Draft, Suspended or Superseded policy. Manual approval does not require an Approved policy.
7. THE Portal SHALL create by seed a Draft Compliance_Policy for Market UK, SHALL create none for US and FR, and SHALL NOT approve any policy by seed or migration.
8. WHILE no Compliance_Policy of a Market is Approved, THE Portal SHALL still permit Dry_Run to the configured test mailboxes for campaigns of that Market, so that the mechanism can be tested with internal addresses.
9. WHEN a Compliance_Policy is created, approved, suspended or superseded, THE Portal SHALL write an audit entry with the user, the UTC time, the previous status, the new status and the version.

### Requirement 33: Delivery failure log, classification and retry policy

**User Story:** As an Operator, I want every failed send logged with its reason and a configurable retry rule per reason, so that permanent failures such as an address that does not exist are never retried, and temporary failures can be retried safely.

#### Acceptance Criteria

1. THE Portal SHALL record every attempt to submit an Outreach_Message as a Send_Attempt with the message id, the attempt number, the UTC time, the step reached (connect, authenticate, sender, recipient, data, accepted), the SMTP reply code, the enhanced status code when the server returned one, the response text redacted and truncated to 500 characters, the id of the matched Delivery_Failure_Rule or none, and the decision (accepted, retry scheduled, failed, unknown).
2. THE Portal SHALL store Delivery_Failure_Rules with a reason name (1 to 100 characters), an optional enhanced status code (for example 5.1.1), an optional SMTP reply code, an optional response text pattern (up to 200 characters), a class (Permanent recipient, Permanent policy, Temporary or Authentication), a retry count (0 or more), an initial backoff in seconds, an action (None, Suppress address or Pause sender), an indicator whether it counts as a hard bounce, a priority and an active flag.
3. WHEN the Dispatcher classifies a definite failure, THE Dispatcher SHALL match the active rules first on the enhanced status code, then on the SMTP reply code, then on the response text pattern, SHALL use the highest priority rule at the first level that matches, and SHALL record the matched rule on the Send_Attempt.
4. IF no active rule matches a definite failure, THEN THE Dispatcher SHALL set the Message_Status to Failed without retry, SHALL mark the Send_Attempt as unclassified, and SHALL show it in the Delivery problems list so that an Operator can add a rule.
5. THE Portal SHALL NOT allow a rule of class Permanent recipient or Permanent policy to have a retry count above 0, SHALL NOT allow any retry count above the maximum attempts in Outreach_Options, and SHALL reject such a save with an error message naming the limit and keeping the stored rule unchanged.
6. THE Dispatcher SHALL apply the retry count of a rule only to outcomes where the server has demonstrably not accepted the message, and SHALL set an ambiguous outcome to Unknown_Status without retry whatever rules exist.
7. WHEN a rule with the action Suppress address is applied, THE Portal SHALL create a Suppression_Entry for the normalised address with the source hard bounce when none exists, SHALL cancel the other unsent messages to that address, and SHALL count the failure toward the stop trigger of Requirement 25 criterion 11 when the rule is marked as a hard bounce.
8. WHEN a rule with the action Pause sender is applied, THE Portal SHALL pause the Sender_Account under Requirement 17 with the rule name as the pause reason, SHALL cancel the unsent messages of that account, and SHALL raise an alert through the Admin_Alert_Service.
9. WHEN a retry is scheduled, THE Dispatcher SHALL wait at least the backoff of the rule, doubled on each further attempt, SHALL send only inside the Send_Window of the Sender_Account, and SHALL keep the quota reserved for the message under Requirement 14.
10. THE Portal SHALL allow only a Super_Admin to create, edit, deactivate or reorder Delivery_Failure_Rules, SHALL write an audit entry with the user, time, previous and new values for each change, and SHALL apply a change from the next Dispatcher cycle without a restart.
11. THE Portal SHALL provide by seed, idempotently, these active rules: address does not exist (enhanced 5.1.1, reply 550 with text such as user unknown or does not exist; Permanent recipient; 0 retries; Suppress address; hard bounce); bad destination domain (5.1.2; Permanent recipient; 0; Suppress address; hard bounce); mailbox disabled (5.2.1; Permanent recipient; 0; Suppress address; hard bounce); mailbox full (4.2.2 and 5.2.2; Temporary; 1 retry after 24 hours; None); temporary server problem (reply 421, 450, 451 and 452; Temporary; 3 retries; None); blocked or policy refusal (5.7.1 and reply 554; Permanent policy; 0; Pause sender); authentication failed (reply 535; Authentication; 0; Pause sender).
12. THE Portal SHALL provide a Delivery problems list for Outreach_Messages in Failed or Unknown_Status showing the recipient, campaign, reason (rule name or unclassified), SMTP reply and enhanced codes, response text, attempt count and last attempt time, with filters by campaign, reason and status, at 15 rows per page.
13. WHEN an Operator selects Retry for a Failed message whose matched rule has the class Temporary (including one whose retries were exhausted), or that was resolved as confirmed not sent under Requirement 16 criterion 9, THE Portal SHALL, after a SweetAlert2 confirmation, return the message to Queued with the same Dispatch_Key and the attempt count continuing, only if its Approval is still valid, the prospect is still an Eligible_Prospect, no Suppression_Entry exists, and the Compliance_Policy of the Market is Approved, and SHALL otherwise reject the action and list each unmet condition, notwithstanding Requirement 12 criterion 11.
14. WHEN an Operator selects Retry all eligible, THE Portal SHALL apply criterion 13 to every Failed message of the selected campaign that is eligible under criterion 13 (never a message in Unknown_Status) and report how many were requeued and how many were skipped with the reasons.
15. IF the matched rule of a Failed message has the class Permanent recipient, Permanent policy or Authentication, THEN THE Portal SHALL NOT offer Retry for it, and for a Permanent recipient failure SHALL offer instead the action to correct the address, which sets the prospect back to not verified under Requirement 8 criterion 6 and requires a new Approval before anything is sent.
16. WHEN an Operator records a hard bounce Outcome (Requirement 22), THE Portal SHALL require the Operator to select the reason from the active rules of class Permanent recipient, SHALL apply the action of that rule, and SHALL store the selected reason with the Outcome.
17. THE Portal SHALL NOT read any mailbox to detect bounces or replies before delivery phase D; the Inbox_Reader of Requirement 34 SHALL use these same rules when built.
18. THE Portal SHALL NOT count a Permanent recipient failure toward the Sender_Account consecutive failure counter of Requirement 17, and SHALL count a failure that matched no rule toward it.

### Requirement 34: Reply mailbox, inbox reader and reviewed automatic outcomes (delivery phase D)

**User Story:** As a founder, I want each sender to have an optional, configurable reply mailbox that the Portal reads, so that I know when a prospect has replied or an email bounced, obvious error cases are recorded for me, and someone else can review them while I am away.

#### Acceptance Criteria

1. THE Portal SHALL provide for each Sender_Account a Reply_Mailbox setting with exactly three modes: No reply mailbox, Same as the sender, and Separate mailbox, with No reply mailbox as the default.
2. WHERE the mode is Same as the sender, THE Portal SHALL require an IMAP host, port and security mode (SslOnConnect or StartTls) and SHALL reuse the username and the stored encrypted password of the Sender_Account.
3. WHERE the mode is Separate mailbox, THE Portal SHALL require an IMAP host, port, security mode (SslOnConnect or StartTls), username, password and reply address, and SHALL store the password encrypted and write-only under the rules of Requirement 3 with its own purpose string.
4. WHERE the mode is Separate mailbox, THE Portal SHALL set the Reply-To header of every message of that Sender_Account to the reply address, and WHERE the mode is Same as the sender or No reply mailbox, THE Portal SHALL keep the Reply-To of Requirement 18 criterion 5.
5. WHERE the Operator chooses to use the reply address for bounces and the mode is Separate mailbox, THE Portal SHALL submit messages with that address as the envelope sender, and SHALL show a warning that the mail server must accept an envelope sender that differs from the authenticated user, verified by the connection test of criterion 6.
6. WHEN an Operator selects Test connection for a Reply_Mailbox, THE Portal SHALL connect over IMAP with certificate validation and the configured security mode and no fallback to a weaker mode, authenticate, open the configured folder read-only, disconnect without changing any message, report the cause category of a failure without echoing credentials, and store the result and a UTC timestamp, with an overall timeout of 30 seconds.
7. WHEN an Operator saves a change to the mode, host, port, security mode, username, password or reply address of a Reply_Mailbox, THE Portal SHALL set the Reply_Mailbox to Pending approval, and THE Portal SHALL start reading only after a Super_Admin approves it.
8. WHILE a Reply_Mailbox is Approved, the Sender_Account is Active, the business is an Entitled_Business and the Cold_Outreach_Assistant is enabled, THE Inbox_Reader SHALL poll the configured folder at the interval in Outreach_Options and SHALL otherwise not connect to the mailbox.
9. THE Inbox_Reader SHALL fetch messages without changing their flags, SHALL NOT delete, move or mark as read any message that it does not match to an Outreach_Message, and SHALL record each processed message once, keyed by folder, UID validity and UID and by the inbound Message-ID, so that no message is applied twice.
10. THE Inbox_Reader SHALL match an inbound message to an Outreach_Message by the In-Reply-To or References header, or for a delivery status report by the original Message-ID in the returned headers, against the stored Message-ID, and SHALL treat that as a certain match.
11. IF an inbound message has no Message-ID match but its sender address or domain equals that of a contacted prospect, THEN THE Inbox_Reader SHALL record it as an uncertain match that needs Operator confirmation and SHALL NOT record an automatic Outcome for it.
12. WHEN a certain match is a delivery status report with Action failed and a status of class 5, THE Inbox_Reader SHALL record an automatic Outcome hard bounce, select the reason from the Delivery_Failure_Rules by the enhanced status code, and apply the action of that rule under Requirement 33.
13. WHEN a certain match is a delivery status report with Action delayed or a status of class 4, THE Inbox_Reader SHALL record an automatic Outcome temporary delivery failure and SHALL NOT suppress the address.
14. WHEN a certain match carries an automatic reply marker in its headers (for example Auto-Submitted other than no), THE Inbox_Reader SHALL record an automatic Outcome out-of-office.
15. WHEN a certain match is any other inbound message, THE Inbox_Reader SHALL mark the prospect and message as Reply received, SHALL cancel the unsent follow-up of that prospect as for a reply Outcome under Requirement 22 criterion 4, SHALL show the prospect at the top of the Operator's list, and SHALL NOT choose an Outcome type.
16. THE Portal SHALL treat only the cases of criteria 12 to 14 as automatic Outcomes and SHALL NOT infer an opt-out, a positive reply, a question or a negative reply from the text of any message.
17. THE Portal SHALL store for each inbound message only the identifiers of criterion 9, the received time, the sender address, the classification, the match kind, the matched message, the status code evidence and a short note, and SHALL NOT store the body or attachments of any inbound message.
18. WHEN an automatic Outcome is recorded, THE Portal SHALL mark it as auto-recorded with review status Pending, SHALL apply the same effects as a manual Outcome, and SHALL record no ProspectActivity or effect for a message sent in Dry_Run mode.
19. THE Portal SHALL provide an Outcome review list showing each auto-recorded Outcome with the prospect, the message, the evidence (status code, header) and Confirm and Reject actions, at 15 rows per page, and SHALL show the number of Pending reviews on the Cold_Outreach_Assistant card.
20. WHEN a reviewer confirms an auto-recorded Outcome, THE Portal SHALL record the reviewer and the UTC time and set the review status to Confirmed.
21. WHEN a reviewer rejects an auto-recorded Outcome, THE Portal SHALL require a reason of 1 to 500 characters, set the review status to Rejected, remove the Suppression_Entry that the Outcome created, record an audit entry, and SHALL NOT restore messages that the Outcome cancelled, so that the Operator creates and approves them again if wanted.
22. THE Portal SHALL allow an Operator to be designated as an outcome reviewer in the Cold_Outreach_Assistant settings, SHALL allow the Super_Admin, the founder user of Outreach_Options and designated reviewers to confirm or reject, and SHALL reject the action of any other user.
23. WHEN an auto-recorded Outcome is Pending, THE Portal SHALL send a notification to the recipient list of the Cold_Outreach_Assistant settings (the existing recipient override pattern, including the business owner when selected) and to the designated reviewers, with no more than one digest per hour listing the new Pending Outcomes.
24. IF an auto-recorded Outcome stays Pending longer than the escalation period in Outreach_Options (default 24 hours), THEN THE Portal SHALL send a reminder to the designated reviewers and raise an alert through the Admin_Alert_Service, so that review does not depend on one person being available.
25. WHEN an inbound message matches an Outreach_Message in Unknown_Status, THE Portal SHALL flag that message as having evidence of delivery for the Operator to resolve under Requirement 16 criterion 8, and SHALL NOT resolve it automatically.
26. IF the Inbox_Reader cannot connect or authenticate in several consecutive polls (the threshold in Outreach_Options), THEN THE Portal SHALL alert through the Admin_Alert_Service and show the status on the Cold_Outreach_Assistant card, and SHALL NOT stop sending, because manual recording remains available.
27. IF decryption of a Reply_Mailbox password fails, THEN THE Portal SHALL apply Requirement 3 criterion 10 to the Reply_Mailbox, SHALL stop reading it, and SHALL tell the Operator that the password must be re-entered.

### Requirement 35: Email log

**User Story:** As an Operator, I want one list of every campaign email and what happened to it, so that I can see at a glance what was sent, what is waiting and why, and match an email against the headers a mailbox received.

#### Acceptance Criteria

1. THE Portal SHALL provide an Email log page for an Entitled_Business that lists every Outreach_Message of that business, initial messages and follow-ups, real and Dry_Run, newest last change first, at 15 rows per page with a "Showing X-Y of Z" footer.
2. THE Portal SHALL allow the Email log only under the access checks of Requirement 1 criterion 4, SHALL show only messages of the current business, and SHALL show the navigation entry for it in the Opportunities section of the menu, below Prospect Activity, only when the current business is an Entitled_Business.
3. THE Portal SHALL show for each row the UTC time of the last change with the sender's local time when it differs, the prospect (linked to the prospect page), the recipient (for Dry_Run the number of test mailboxes), the subject, the campaign, the message kind (first email or follow-up) with a dry-run badge, the Message_Status and the status reason.
4. THE Portal SHALL provide filters by campaign, Message_Status, Sender_Account, real or Dry_Run, a date range on the last change and a search on the prospect name or recipient address, applied on the server with parameterised queries.
5. WHEN an Operator opens the details of a message, THE Portal SHALL show the from and to addresses (for Dry_Run every test mailbox), the Message-ID, the approval (user, UTC time, manual or automatic, policy version), the history (created, approved, queued, accepted or failed or cancelled, with times) and every Send_Attempt of Requirement 33 criterion 1 with its step, codes, redacted response text, matched rule and decision.
6. THE Portal SHALL show four summary figures on the page: real messages Accepted today and Dry_Run messages Accepted today (each in the sender's local day), messages Approved or Queued, and messages Failed or in Unknown_Status.
7. THE Portal SHALL make the Email log read-only, SHALL NOT offer approve, revoke, retry, correct or reconcile actions on it, and SHALL link to the prospect page and the Delivery problems list where those actions exist.
8. THE Portal SHALL NOT show any password, opt-out token or unredacted server response on the Email log or its details.
9. THE Portal SHALL state on the page that Accepted means the mail server took the email and does not prove delivery to the inbox.

### Requirement 36: Live outreach settings and platform pause

**User Story:** As a Super_Admin, I want to change the operational outreach settings and pause all sending without restarting the website, so that limits can be tuned and problems contained at once.

#### Acceptance Criteria

1. THE Portal SHALL let a Super_Admin edit, on the administration page of Requirement 1 criterion 15, these Outreach_Settings: the maximum daily cap, the maximum active accounts per business, the minimum and maximum spacing, the maximum SMTP attempts, the consecutive failure threshold, the maximum follow-up delay, the retention periods, the free webmail domains, the role-based local parts and the eligible legal statuses.
2. THE Portal SHALL keep these settings in the configuration file only and show them read-only on the page: the dispatcher master switch, the founder user, the opt-out base URL, the opt-out rate limit (the rate limiter is built at startup), the poll interval, the parallel accounts, the lease length and the connection timeout.
3. THE Portal SHALL treat the configuration value of each editable numeric setting as its default and as its safe bound: an upper bound for the maximum daily cap, the maximum active accounts, the maximum SMTP attempts, the failure threshold, the maximum follow-up delay and the retention periods, and a lower bound for the minimum spacing; IF a Super_Admin saves a value outside its permitted range or past its safe bound, or a minimum spacing greater than the maximum spacing, THEN THE Portal SHALL reject the whole save with a SweetAlert2 error naming every invalid field and SHALL leave every stored value unchanged. A wider value needs a configuration change and a restart.
4. WHEN a Super_Admin saves Outreach_Settings, THE Portal SHALL write one audit entry per changed value with the user, the UTC time, the previous value and the new value.
5. THE Dispatcher, the eligibility and approval checks and the Sender_Account validation SHALL use a saved Outreach_Setting from their next cycle or request without an application restart, reading the settings at most once per cycle and caching them for no longer than 60 seconds.
6. IF a stored Outreach_Setting cannot be read or is invalid, THEN THE Portal SHALL use the configuration value for that setting, SHALL raise an alert through the Admin_Alert_Service, and SHALL NOT stop sending for that reason alone.
7. THE Portal SHALL provide a "Pause all outreach sending" switch for a Super_Admin which requires a reason of 1 to 500 characters, records the user, the UTC time and the reason, and WHILE it is on THE Dispatcher SHALL NOT submit any Outreach_Message of any business, SHALL keep Queued messages Queued and SHALL cancel nothing.
8. WHEN the platform pause is switched off, THE Portal SHALL record the user, the UTC time and a reason, and THE Dispatcher SHALL resume from its next cycle.
9. THE Portal SHALL NOT allow an Outreach_Setting or the platform pause to start sending while the dispatcher master switch in the configuration file is off.

### Requirement 37: Cold Outreach Daily Report

**User Story:** As the owner, I want a short daily email about yesterday's cold outreach, so that I see sends, replies, opt-outs, bounces and what needs my attention without opening the Portal.

#### Acceptance Criteria

1. THE Portal SHALL provide a "Cold Outreach Daily Report" digital assistant, stored as one `[notification].[AssistantType]` row and configured per business in `[notification].[BusinessAssistantSetting]`, shown on the Digital Assistants page only to an Entitled_Business, with the same send time and recipient settings as the Daily Brief (send time in the business time zone, default 08:00; recipients separated by `;` or `,`, blank meaning the business owner; "also send to the owner").
2. THE Portal SHALL send the report once per business-local day at or after the send time, through the existing notification outbox, only WHILE the assistant is on and the business is an Entitled_Business.
3. THE report SHALL cover the previous business-local day: real and dry-run emails accepted, failed and Unknown emails, outcomes recorded by type, opt-outs from the page and by reply, and hard bounces; and, for real emails since the start, the prospects contacted and the reply, opt-out and hard bounce rates.
4. THE report SHALL list the open items that need attention: paused email campaigns, paused or failing Sender_Accounts with their reason, emails in Unknown_Status, positive replies and questions recorded the previous day, and the Platform_Pause; and for today the number of approved emails waiting.
5. THE report SHALL contain no message bodies, no secrets and no personal data beyond prospect and company names, and SHALL link to the Email log and the Suppression list.
6. THE Portal SHALL provide a per-business switch "Skip days with nothing to report", stored in `[notification].[BusinessAssistantSetting].[IsEmptyReportSkipped]` (default off); WHILE it is on, THE Portal SHALL NOT send the report for a day with no emails accepted, failed or Unknown, no outcome, no new suppression and no item needing attention.
7. THE Portal SHALL provide a "Send a test now" action that sends the report for the previous day at once, marked as a test, without affecting the scheduled report.

## Open Points

The founder must confirm these provisional values.

1. Retention periods: never-contacted prospects 180 days (6 months, then review), contacted prospects without engagement 365 days from the last contact, disqualified prospects have unnecessary research data deleted, suppression records are kept as long as needed to prevent renewed contact, and the dispatch audit records need a defined compliance retention period.
2. Follow-up approval expiry (provisional: end of the recipient-local sending day).
3. Daily cap ramp: 5 per day, then 8, then 10, after review, and the review criteria for each step.
4. Consecutive failure threshold for automatic Sender_Account pause.
5. Eligible company-type list (initial: limited company, LLP; PLC and Scottish partnership only after legal confirmation) and the review process for corporate eligibility.
6. Bounce and complaint stop triggers (proposed: any complaint; 2 hard bounces in the first 20 sends; any provider block; any blocklist listing; any lawyer objection) and the review process after a stop.
7. Final footer wording, opt-out page wording and privacy text, to be supplied by the legal agent.
8. The company registration number comes from the `CompanyRegistrationNumber` field of the Business_Profile. The Operator must make sure it is filled in on the Business Profile page before go-live; when it is empty it is omitted from the footer and the opt-out page.
9. Follow-up delay of 7 Business_Days and single follow-up.
10. Minimum and maximum spacing between sends, and the maximum SMTP retry attempts.
11. Answered for chaplin.events on 15 Dec 2026: the MailEnable DKIM signature covers `List-Unsubscribe` and `List-Unsubscribe-Post` (seen in the `h=` list of the received message). The DKIM_Header_Verification note can be recorded for that sender once the recording buttons exist; a new sending domain needs the same check.
12. Product mismatch of the campaign Chaplin-Pro-30-Cyprus-Prospects (shows Business Portal), and the UI wording for Converted.
13. Decided: Business_Grants, including the platform host permission (`IsPlatformSmtpAllowed`), are records in `[outreach].[BusinessEnhancedModule]` that the founder maintains in the database; the Portal has no grant screen and no code for a particular business (Requirement 1 criterion 8). During the pilot only the 3 Inventors Limited row allows the platform host. Withdrawing it takes effect within one dispatcher cycle: the senders on the platform host are paused and their unsent emails cancelled (Requirement 1 criteria 16 to 18).
14. Founder user designated to complete Go_Live_Checklist items.
15. Decided: per-campaign Send_Window and send spacing overrides are not provided. Send_Window, timezone and spacing come from the Sender_Account and Outreach_Options only.
16. Operational check, not a build item: confirm that the production Data_Protection_Key_Ring location on the server is persistent across restarts and redeploys and is included in backups. If the key ring is lost, Sender_Account passwords must be re-entered, and the existing Stripe API keys are affected by the same risk.
17. The founder may later move sending to a dedicated subdomain such as business.chaplin.events. This is a settings change (sender domain, from address, opt-out base URL, link domain) plus a repeat of the mail-authentication and opt-out items of the Go_Live_Checklist for the new Sender_Account, with no code change.
18. Whether Evaluation_Group Region wording and the roughly 30-prospect campaign size need a review after the first regional evaluation.
19. BLOCKER for real sending: a focused legal opinion from a Cypriot lawyer on whether Cyprus Law 112(I)/2004 section 106 permits cross-border unsolicited corporate email from 3 Inventors Limited, together with confirmation of the UK pilot requirements (PECR, territorial application of UK GDPR, any representative obligation). Until then no Compliance_Policy can be approved and only Dry_Run to internal addresses is possible.
20. External documents prepared outside this feature and referenced by the Compliance_Policy: International Outreach Compliance Doctrine, Business Prospecting Privacy Notice, Legitimate Interests Assessment and Legal Review Brief. The proposed notice URL https://www.3inventors.com/legal/business-prospecting is not yet published.
21. Opt-out: the footer offers both the opt-out link and a reply to the email. The legal assistant considers reply-based opt-out sufficient for the initial volume; the decision here is to keep the opt-out page as well, as a matter of professional practice. A reply-based opt-out must be recorded by the Operator as an Outcome the same day it is found.
22. Initial eligible Corporate Legal Status values are limited company and LLP. PLC and Scottish partnership are lawful targets but are added in configuration only after legal confirmation.
23. Auto_Approve unlock rule (only after 30 messages approved manually in the business, counted across campaigns; never for follow-ups, edited or revoked messages) is proposed and needs the founder's confirmation.
24. Signature wording on the Sender_Account (proposed: John Papamichael, Founder | 3 Inventors Limited, www.3inventors.com) and whether HTML signatures are ever needed (proposed: plain text only).
25. The Chaplin Pro legal pages still need updates before launch: privacy policy (prospect processing, hosting statements, retention), trust centre infrastructure statement and the cookie banner behaviour.
26. Delivery phase D (Requirement 34), not needed for the first send: the inbox reader that detects replies as well as bounces, with a configurable Reply_Mailbox per sender (none, same as the sender, or separate). For the pilot the Operator checks the real inbox and records replies by hand, and will define from that experience which behaviour to automate. What is wanted is only to know that a prospect has replied: match the reply to the sent message by In-Reply-To or References against the stored Message-ID (fall back to the sender address or domain, flagged as less certain), ignore bounces and automatic replies (Auto-Submitted and similar headers), mark the prospect "Reply received" and stop any pending follow-up, and leave the choice of Outcome (positive, question, negative, opt-out) to the Operator. Open decision for the pilot: whether replies are read from the founder mailbox (which also holds personal mail, so the reader must act only on matching messages) or from a dedicated reply address used as Reply-To.
27. The bounce part of the inbox reader (Requirement 34). The credentials for it belong on the Sender_Account (encrypted, write-only, with a connection test), never in the assistant settings; the assistant card only shows status. Verified on the MailEnable website: the Standard edition includes SMTP, POP and IMAP (with IDLE), and its mailbox actions can run a program on the mail server for each delivered message (a local program, not a webhook; the server is outside our Hetzner host). The recommended approach is an IMAP poll from the Portal with strict TLS (the same host and certificate rules as sending) that reads RFC 3464 delivery status reports, matches the bounce to the original message by the stored Message-ID (not only by recipient address), applies the Delivery_Failure_Rules, and moves processed bounces to a folder instead of deleting them. Before building it: decide whether bounces use a dedicated bounce mailbox by setting a separate envelope sender (Return-Path), and confirm in a test that MailEnable keeps it unchanged.
28. Reasons and retry counts in the seed rules (Requirement 33 criterion 11) are proposals and need the founder's confirmation, in particular the single 24 hour retry for a full mailbox.
29. Automatic Outcomes (Requirement 34): they take effect immediately (suppress a bad address, cancel a pending follow-up) and stay Pending until a reviewer confirms or rejects them. Only three obvious cases are automatic: failed delivery report, delayed delivery report and automatic reply. Needs the founder's confirmation, together with the idea that a reject removes the automatic suppression but does not restore cancelled messages.
30. Coverage while the founder is away: who the designated outcome reviewers are, which addresses receive the digest, and the escalation period (proposed 24 hours). The Super_Admin and the founder user can always review.
31. Reply mailbox choice per sender: none, the sender's own mailbox, or a separate address (used as Reply-To, and optionally as bounce address). The same-mailbox option means the reader sees the founder's whole inbox; it acts only on matching messages, never changes flags of other mail, and stores no message bodies.
