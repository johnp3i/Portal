# 3 Inventors Portal — Cold Outreach
## KIRO implementation brief v1.0

**Date:** 27 November 2026  
**Status:** Proposed implementation baseline; founder approval required for provisional defaults  
**Initial product:** Chaplin Pro  
**Target:** Two-day constrained MVP

## 1. Objective
Extend the existing Prospecting and Digital Assistants modules to support controlled, personalized email outreach. Validate international self-service SaaS acquisition before investing in inbound email integration or AI orchestration. The initial market is UK corporate businesses, particularly event management and video production companies. The commercial target is 2% unique contacted prospects converting to paid subscriptions, not a forecast.

## 2. Existing implementation and constraints
Reuse campaign management, product association, prospect worklists, qualification scores, Excel import/preview, research prompt generator, prospect activity timeline, next actions, conversion to lead, negative stop points, Digital Assistant configuration and existing outbox infrastructure where suitable. Inspect actual code, schema and service contracts before modifying them. Screenshots establish UI capabilities, not backend guarantees.

No separate outreach product, parallel CRM, new AI API, automated research, inbound email reader, reply classifier, tracking pixels, automated lead conversion or new messaging broker. Outlook is the human-operated inbox (approximately 15-minute synchronization). Do not treat this interval as proof that no reply exists. Preserve existing tenant boundaries and call workflows. Follow SOLID and existing project conventions; avoid speculative abstractions.

## 3. Campaign changes
- Retain existing campaign entity and navigation. Add outreach channel: Call, Email, Mixed (Mixed is provisional; omit if it threatens scope). Existing records default to Call.
- Replace call-specific labels for email campaigns with weekly outreach target and appropriate channel units. Keep existing call target semantics; for Mixed use separate targets or defer Mixed.
- Add email daily limit, sending account reference, recipient timezone, permitted days/time window and follow-up policy. Validate dates, positive limits and account ownership. Weekly target is a planning metric, daily limit is enforced.
- Campaign eligibility requires enabled assistant, active campaign, current date within campaign period and approved prospect message. Expired campaigns cannot dispatch queued messages. Do not infer eligibility from an Active badge alone.
- Investigate existing screenshot inconsistency: Chaplin-Pro-30-Cyprus-Prospects displays Business Portal as its product; do not silently modify historical data.

## 4. Research prompt generator and import
Extend existing Ask AI for prospects modal with configurable mandatory research fields: public business email, official website, public contact/role, phone, public evidence, research source, corporate legal status. Email, website, evidence, source and corporate eligibility are required for the initial email pilot; named person and phone optional. Preserve exact existing import contract and sheet name `30 Prospects` (row 1 headers, row 2 onward data, header-based matching). Inspect actual template before implementation.

Existing visible headers include ID, Prospect, Segment, Location, Business Type, Public Contact / Role, Phone, Email, Official Website, Public Evidence, Why It May Fit, ICP Fit /5, Pain Probability /5, Accessibility /5, Learning Value /5, Recommended First Contact, Research Source. Verify against code. Add optional backward-compatible columns: Outreach Subject, Outreach Body, Follow-up Subject, Follow-up Body, Corporate Legal Status, Eligibility Evidence URL. Record research date where feasible. Do not change existing score calculation (four scores 0–5, total /20 and priority computed by portal).

Generated prompt must request real businesses, verified public addresses, source URLs, no guessed emails or names, separate facts from hypotheses, no invented internal problems, exclude missing mandatory fields, and calibrated scoring rather than default maximum scores. For UK pilot request evidence of corporate subscriber status; exclude uncertain status and sole traders. Public availability alone does not authorize marketing. Use approved product brief and message constraints to prepare drafts externally. Return workbook-compatible output; no direct AI integration.

Import preview must show invalid/missing required fields, duplicates and draft availability. Preserve legacy imports; missing outreach fields prevent email eligibility, not ordinary call import. Re-import must not reset activity, suppression, conversion or dispatch history, nor overwrite approved/sent content silently. Changed unsent content invalidates approval. Deduplicate across campaigns for the same tenant and recipient; flag company-level duplicates for review. Never send merely because an import succeeds.

## 5. Prospect dashboard and approval
Reuse prospect identity, research, scores, status and timeline. Add email outreach section with sender, recipient, subject, body, editable draft, preview, approval/revocation, delivery status, next follow-up and manual outcome actions. Approval binds exact content, recipient, sender and campaign; edits invalidate it. Keep message lifecycle separate from prospect status. Research → Ready → Contacting → Engaged → Converted/Disqualified remains existing lifecycle; do not change semantics without inspecting code. Successful initial dispatch records activity and transitions eligible Ready prospect to Contacting. Replies do not automatically convert prospects. Preserve existing explicit Convert to Lead action. Investigate UI wording that describes Converted as customer versus conversion to lead; do not redefine lifecycle in this MVP.

Manual outcomes: positive reply, question, neutral reply, negative reply, opt-out, hard bounce, temporary delivery failure, out-of-office, no response observed. Any reply or uncertain outcome blocks unattended follow-up. Negative/opt-out stops outreach; opt-out is tenant-wide across campaigns and channels as applicable to the objection. Hard bounce suppresses the address. Out-of-office may be reviewed manually, not automatically rescheduled. Store notes, timestamp and operator. Do not record unnecessary personal data.

## 6. Cold Outreach Digital Assistant
Add assistant card using existing settings, enable/disable and activity log patterns. Default disabled. Reuse existing scheduler and outbox where compatible. Settings: authorized sender account, global daily cap per account, campaign cap, permitted days/time window, timezone, follow-up enabled, delay and maximum follow-ups. Store references to credentials, never secrets in UI, logs or exports. Provide immediate pause and cancellation of unsent work. Use existing authorization model and tenant-scoped queries.

Provisional pilot defaults: Monday–Friday, 09:00–16:00 Europe/London, 5 total emails/day initially, increase manually to 8 then 10 only after review. All initial and follow-up messages consume the same cap; enforce account-wide and campaign caps atomically across workers. No automatic catch-up bursts. Configure one approved recognizable Chaplin mailbox with monitored Reply-To; final address to be selected by founder. Do not rotate mailboxes to bypass reputation controls. Weekly targets never override limits.

## 7. Follow-up workflow — manual reconciliation
No inbound integration in MVP. One follow-up maximum, proposed delay seven business days after successful initial SMTP acceptance (business days initially Mon–Fri; UK holidays handled by manual pause or existing calendar). Follow-up becomes DueForReview, never automatically eligible solely because time elapsed.

Operator opens Outlook, confirms mailbox synchronized, reviews replies, bounces and opt-outs, records outcomes in portal, then explicitly approves the exact follow-up for dispatch. Record reviewer, review timestamp and approved content. Recheck suppression, prospect status, campaign, limits and approval immediately before sending. Approval expires at end of recipient-local sending day (provisional); if not dispatched, require new reconciliation. Prefer immediate dispatch within the permitted window after approval. A reply arriving after review remains a residual race; manual monitoring and cancellation reduce but cannot eliminate it. Do not claim automatic stop-on-reply until inbound integration exists. If no review occurs, no follow-up is sent. Preserve original subject/thread using Message-ID, In-Reply-To and References where existing transport supports them. Do not fake thread headers.

## 8. Reliability and persistence
Use existing transactional outbox pattern: atomically persist approved dispatch intent and outbox record. Unique logical key per tenant/campaign/prospect/message sequence; enforce database uniqueness and atomic worker claim. Revalidate immediately before SMTP submission. Maintain states Draft, Approved, Queued, Sending, Accepted, Failed, Unknown, Cancelled (map to existing equivalents where possible). SMTP acceptance is not proof of inbox delivery. Record provider response, message ID, timestamps and attempts without secrets. Only retry demonstrably unaccepted transient failures with bounded backoff; ambiguous acceptance or crash after submission becomes Unknown and requires reconciliation, not blind retry. Exactly-once SMTP delivery cannot be guaranteed. Reserve quota atomically; ambiguous attempts count conservatively. Record successful dispatch activity idempotently. Cancellation must prevent unsent messages; cannot recall already submitted mail. Reuse existing audit, concurrency and UTC/timezone conventions.

## 9. Suppression and compliance
Implement or reuse tenant-wide suppression registry keyed by normalized recipient address, with reason, source and timestamp. Check at import/approval and immediately before dispatch; never silently clear on re-import. Provide accessible opt-out by reply and manually record promptly. Check existing negative stop points and prior outreach. Restrict MVP to internal 3 Inventors tenant unless explicitly approved otherwise. Verify UK PECR and applicable GDPR requirements, lawful basis, transparency/privacy information, objection handling, retention and sender/provider acceptable-use policy before launch. Corporate eligibility is necessary for this pilot but not sufficient by itself. No sending to uncertain records. Legal review is a launch gate, not an assertion of compliance.

SPF/DKIM/DMARC already configured per founder; verify actual sending identity alignment, PTR/rDNS, TLS and IP reputation. Separate mailbox does not isolate shared domain/IP reputation. Protect transactional mail; assess transport separation if needed. Plain text or minimal HTML, one primary product link, no attachments, tracking pixels or shorteners. Pause on complaints, provider blocks or unusual hard bounces. No guaranteed safe volume or inbox placement.

## 10. Commercial message
Primary CTA: explore live Chaplin Pro and start 14-day free trial at https://pro.chaplin.events. No meeting as primary CTA. Mention available support; do not advertise coach-style wizard/checklists until deployed and tested. Confirm no-card trial and all claims against live product before launch.

Initial example:

> Hi [Name / Team],
>
> I came across [Company] while researching businesses specializing in [verified activity].
>
> We're the developers of Chaplin Pro, an online platform that helps professionals organize client briefs, information, decisions, files and project collaboration in one place.
>
> Chaplin Pro is live and available with a 14-day free trial: https://pro.chaplin.events
>
> Our team is available if you need assistance getting started.
>
> Kind regards, John Papamichael, Founder | 3 Inventors Limited
>
> If this isn't relevant, please let me know and I won't contact you again.

Follow-up: brief reference to original message, trial link and support availability, sender identity and opt-out. No fabricated familiarity, urgency or claims about prospect pain. Include required privacy/sender information before dispatch.

## 11. Pilot and evaluation
December campaign 1–28 December 2026, UK, Chaplin Pro. Research 250–300 prospects/month if feasible; dispatch capacity is separate. At 5–10 messages per business day, 20 days yields 100–200 total messages including follow-ups, not 250–300 unique prospects. December holidays reduce capacity further; pause as appropriate. Do not increase volume simply to hit target. Start with batches of 30 using existing workbook. Track unique prospects contacted, accepted messages, known bounces, replies by outcome, trial registrations, activated trials and paid subscriptions. Use existing reporting and manual attribution initially; unknown attribution remains unknown. Measure 2% against unique contacted cohort with adequate conversion observation window. Record operator effort, objections, reply patterns, onboarding friction and support requests. Review with founder before expanding to other products or building inbound automation.

## 12. Implementation plan and acceptance
Day 1: inspect code and migration impact; campaign configuration; prompt generator; backward-compatible import; prospect draft and approval UI. Day 2: assistant integration, quotas, outbox, suppression, manual follow-up review, activity and tests. Two days is a timebox, not a guarantee. If infrastructure is missing, reduce scope to approved initial sends and manual follow-ups; never remove safety gates to meet deadline.

Acceptance tests:
- Legacy call campaign/import unchanged; migration preserves data.
- Email campaign with missing eligibility evidence or unapproved draft cannot dispatch.
- Re-import does not duplicate prospects, reset suppression or resend.
- Edited approved message requires new approval.
- Concurrent workers respect unique dispatch key and global/campaign quota.
- Restart before submission is recoverable; ambiguous SMTP result is quarantined.
- Disabled assistant, expired campaign, outside window, suppressed recipient and revoked approval block sending.
- Follow-up not eligible before delay; due without manual review cannot send; stale approval blocked.
- Recorded reply, opt-out, bounce, conversion or negative outcome cancels pending follow-up.
- Successful acceptance recorded once in prospect activity; no automatic lead creation.
- Tenant isolation, sender authorization, secret handling and audit verified.
- Dry-run/test mailbox verifies formatting, headers, authentication and cancellation before live activation.

## 13. KIRO deliverables and decisions
Before coding, report existing reusable services, schema changes, migration/rollback plan, gaps and deviations. Implement small reviewable changes with tests; provide changed files, migration instructions, configuration guide, manual operating checklist and known limitations. No live campaign activation without founder approval.

Provisional decisions requiring confirmation: final mailbox, daily limits and ramp, Mixed channel scope, seven-business-day delay, one follow-up, approval expiry, sending window, corporate eligibility review process, legal/privacy text and retention. Actual backend reuse and inbound reply race are outstanding limitations. If a requirement conflicts with existing architecture, report it rather than silently redesigning.

Future phase (not authorized): inbound IMAP/API integration, message correlation, bounce/reply classification, automatic suppression and follow-up cancellation, AI-assisted drafting, cross-product rollout and advanced attribution. Base these on observed pilot evidence.
