# Testing Scenarios: Cold Email Outreach (Phases A and B)

Cold email outreach lets the pilot business send low-volume, approved B2B emails to researched
prospects from its own mailbox. Phase A covers the gate, sender accounts, outreach profiles and
compliance policies, the campaign email settings and go-live checklist, dry run, the review
queue, the dispatcher, opt-out and suppression, outcomes, delivery problems, the email log, the
Cold Outreach assistant page and the Cold Outreach Daily Report.

The automated tests (`dotnet test ... --filter FullyQualifiedName~Outreach`) cover the decision
logic and the SQL paths: approval checks, the claim transaction, quota, opt-out, suppression,
outcomes, delivery rules, limits. The scenarios below cover what they cannot: real mailboxes,
real browsers, real time passing, and restarts. Record the result of each scenario in the
campaign's go-live notes.

Phase B adds follow-ups (due dates, the follow-up review), the Email results and campaign notes,
trial and paid attribution per prospect, evaluation groups with their report, the editable market
list and the campaign marketer (Scenarios 12 to 15).

Phase C adds the Data requests page: the subject access tool (search, export, objection, erasure)
and the daily retention job, which starts in preview mode (Scenarios 16 and 17).

Auto-approve and the failure rules editor (Phase A3) are not built yet; their scenarios are added when they are.

## Prerequisites

- Migrations **235, 236, 237, 238, 239, 240, 241, 242, 243 and 244** applied to the database you test
  against, in that order (240 is only needed for Scenario 18 and the reply mailbox). Each is idempotent; running one twice changes nothing.
- The pilot business has a grant row in `[outreach].[BusinessEnhancedModule]` (enabled, terms
  accepted) and a plan that includes the Sales module.
- `OutreachOptions:EnableDispatcher` is `false` in `appsettings.json` and `true` only in
  `appsettings.Development.json` (git-ignored). Without it nothing is ever sent.
- A Super Admin account for approving sender accounts and compliance policies.
- Five test mailboxes you can read, at least one Gmail and one Outlook.
- A real mailbox for the sender account (host, port, username, password).

Useful pages:

| Page | URL |
|------|-----|
| Campaigns (Email limits & activity, Email log, Email senders) | `/Prospecting/Campaigns` |
| Campaign email settings and go-live checklist | `/Outreach/Campaign/{id}` |
| Review queue | `/Outreach/Review/{campaignId}` |
| Follow-up review | `/Outreach/ReviewFollowUps/{campaignId}` |
| Campaign Overview (Email results, campaign notes) | `/Prospecting/CampaignDashboard/{campaignId}` |
| Evaluation groups, form and report | `/Outreach/EvaluationGroups` |
| Data requests (subject access tool, retention) | `/Outreach/DataRequests` |
| Outcome review (automatic outcomes, replies, reviewers) | `/Outreach/OutcomeReview` |
| Sender accounts and outreach profiles | `/Outreach/Senders` |
| Cold Outreach assistant: limits, today, activity log | `/Outreach/Assistant` |
| Email log | `/Outreach/EmailLog` |
| Delivery problems | `/Outreach/DeliveryProblems` |
| Suppression list | `/Outreach/Suppressions` |
| Opt-out page (public) | `/o/{token}` |
| Digital Assistants (card, Daily Report) | `/Assistants` |

---

## Scenario 1: Gate

1. Sign in as a user of a business **without** a grant row.
2. **Expected:** no Email log, Email Limits, Delivery Problems or Suppression List entries in the
   side menu; no Email settings, Review emails or email buttons on the Campaigns page; no Cold
   Outreach card or Daily Report on `/Assistants`; the prospect page has no email section.
3. Open `/Outreach/EmailLog`, `/Outreach/Assistant` and `/Outreach/Review/1` directly.
4. **Expected:** the "not available" page. An Ajax call such as `AxPostSaveAssistantLimits`
   returns a JSON failure and changes nothing.
5. Sign in as the pilot business. **Expected:** all of the above are visible and work.
6. Disable the grant row in the database, reload. **Expected:** the module disappears on the next
   request without a restart, and within one dispatcher cycle every Draft, Approved and Queued
   email of the business is Cancelled. Enable it again afterwards.

---

## Scenario 2: Sender account and connection test

1. On `/Outreach/Senders`, add a sender with a **wrong password** and run Test connection.
2. **Expected:** a clear failure message that contains no password; the account stays Pending
   approval and cannot be approved.
3. Repeat with the **wrong security mode** (SSL on connect against a STARTTLS port, or the
   reverse). **Expected:** a clear failure, no fallback to an unencrypted connection.
4. If you can, point it at a host whose certificate name does not match. **Expected:** refused
   because of the certificate; never accepted silently.
5. Use the platform's own notification mailbox username. **Expected:** rejected; a sender account
   can never reuse the platform mail identity.
6. Enter the right settings, Test connection passes, a Super Admin approves it.
7. View the page source and the network responses of the edit form. **Expected:** the password
   never appears anywhere.
8. Change the host or the from address and save. **Expected:** the account returns to Pending
   approval, needs a new passing test, and the mail authentication go-live item is cleared.

---

## Scenario 3: Dry run in Gmail and Outlook

1. Put a campaign in dry run with up to five test mailboxes (campaign email settings page).
2. Import two or three prospects with Outreach Subject and Outreach Body, verify their addresses
   and approve them in the review queue.
3. Let the dispatcher send inside the send window.
4. **Expected in each test mailbox:**
   - Only the test mailboxes receive anything; no prospect is addressed (check To, Cc and Bcc).
   - The Message-ID ends with the sender's domain, never the machine name.
   - `List-Unsubscribe` and `List-Unsubscribe-Post` headers are present.
   - The footer shows the legal entity, registration, office, the research source, the privacy
     notice and the opt-out link, and renders well in both Gmail and Outlook.
   - The emails arrive spaced out (between the minimum and maximum spacing), never as a burst.
5. **Expected in the Email log:** each email is Accepted with the DRY RUN pill; the campaign's
   opt-out figure does not count dry-run emails.

---

## Scenario 4: Opt-out page in a browser

1. Open the opt-out link of a **real** (not dry-run) accepted email in a browser.
2. **Expected:** a confirmation page with a button; simply opening the link (as a link scanner
   would) records nothing. Check the Suppression list: unchanged.
3. Confirm, optionally with the domain box and a reason.
4. **Expected:** a thank-you page; the address (and domain if chosen) appears in the Suppression
   list with source Opt-out page; the prospect's unsent emails are Cancelled.
5. Confirm again from the same link. **Expected:** the same thank-you page, no second entry.
6. Change one character of the token. **Expected:** a neutral page that reveals nothing about
   the business or the prospect.
7. Open the opt-out link of a **dry-run** email and confirm. **Expected:** the page works but
   nothing is written.
8. Reload the page many times quickly (more than the per-minute limit). **Expected:** a plain
   "Please try again later" page; nothing is recorded.
9. One-click: in Gmail (or Outlook), open a **real** accepted email to a test address and use the
   mail client's own **Unsubscribe** link next to the sender name (shown once the provider trusts
   the sender; it may not appear for a new sender). **Expected:** the address appears in the
   Suppression list with source Opt-out page and no reason, no domain entry is created, and the
   prospect's unsent emails are Cancelled. If the button does not appear, simulate it:
   `curl -X POST -d "List-Unsubscribe=One-Click" https://<host>/o/<token>` returns a short
   plain-text confirmation and records the same.

---

## Scenario 5: Kill switches and dispatcher safety

1. Queue several approved emails, then **pause the campaign** with a reason.
   **Expected:** the dialog says mail already submitted is not recalled; the campaign's Draft,
   Approved and Queued emails are Cancelled; an email already Sending finishes; the reason is in
   the activity log on `/Outreach/Assistant`. Resume needs a reason too.
2. Repeat with **pause sender** on `/Outreach/Senders`. **Expected:** the same, for that sender's
   emails only.
3. Repeat with **Disable and cancel unsent** on the Cold Outreach card or the assistant page.
   **Expected:** a reason is required (empty or over 500 characters is refused); every unsent
   email of the business is Cancelled; enabling again needs no reason.
4. While an email is being sent, stop the app. Start it again.
   **Expected:** that email becomes Unknown, is never retried automatically, and appears in
   Delivery problems with Reconcile.
5. Stop and start the app twice quickly while emails are queued.
   **Expected:** no email is sent twice (check the test mailboxes and the Email log).
6. Set the sender's account daily cap to **2** on `/Outreach/Assistant` with four emails queued.
   **Expected:** exactly two are sent today; "Sent today" shows 2 of 2 and the next send moves to
   the next local day's window; the other two go then.

---

## Scenario 6: Approval and the review queue

1. Open Review emails for a campaign with Draft first emails.
   **Expected:** "1 of N", the exact preview, the checks, and the Needs attention list.
2. Approve & next. **Expected:** the next email opens; the approved one leaves the queue.
3. Add `www.example.com` to a body with Edit and save.
   **Expected:** the email stays in view, cannot be approved, and is listed under Needs attention
   with the reason. Remove the link and it can be approved again.
4. Approve an email, then edit its text on the prospect page.
   **Expected:** it returns to Draft and needs a new approval.
5. Change the campaign's outreach profile. **Expected:** the approvals of its unsent emails are
   revoked and the number revoked is shown.
6. In the database, change the subject of an Approved email without touching its approval hash.
   **Expected:** at send time the dispatcher refuses it, returns it to Draft and raises an alert.

---

## Scenario 7: Outcomes

1. On a prospect with a real accepted email, record each outcome in turn on a test prospect:
   positive reply, question, negative reply, opt-out by reply, hard bounce, temporary failure.
2. **Expected:** each is added to the timeline; a negative reply and an opt-out put the address
   on the Suppression list (sources Objection and Opt-out by reply) and cancel its unsent emails;
   a hard bounce needs a reason from the permanent recipient rules and suppresses the address.
3. Record two hard bounces within the first 20 sends of a campaign.
   **Expected:** the campaign's email is paused with the reason "2 hard bounces in first 20
   sends" and an alert is raised.

---

## Scenario 8: Go-live scopes and the compliance policy

1. Create a second campaign on a sender whose mail authentication item is already complete.
   **Expected:** only the campaign-level items (such as the dry run) are needed to go live.
2. Change the sender's host or from address. **Expected:** the mail authentication item is
   cleared for every campaign of that sender.
3. With the UK policy still **Draft**, approve an email of a real (not dry-run) UK campaign.
   **Expected:** the approval works; the email waits and the "why it has not been sent yet" list
   on the prospect page names the policy; nothing is sent until a Super Admin approves the
   policy.

---

## Scenario 9: Delivery failures

These need a mail server you control or real bounce responses; use test addresses only.

1. Send to an address the server rejects with **5.1.1**.
   **Expected:** Failed, no retry, the address suppressed, counted as a hard bounce; Delivery
   problems offers Correct address, not Retry.
2. A **4.2.2** mailbox-full reply. **Expected:** retried once after 24 hours, then it stays Failed;
   Delivery problems offers Retry.
3. An **authentication failure** (535). **Expected:** the sender is paused, no retry is sent, and
   Delivery problems shows "Sender paused. See the sender page."
4. A reply that matches **no rule**. **Expected:** Failed, never retried, shown as Unclassified
   with "No rule, never retried."
5. A **timeout after the data was sent**. **Expected:** Unknown whatever the rules say; Reconcile
   only.

---

## Scenario 10: Pacing over time

1. Queue two emails for one sender inside the send window.
2. **Expected:** the second goes out only after the sender's next send time; on
   `/Outreach/Assistant` the "Next scheduled send" shows that time in the sender's time zone.
3. Restart the app between the two sends. **Expected:** the gap is not shortened.
4. Leave emails queued past the window end (16:00 London by default). **Expected:** nothing is
   sent after the window closes; the next send shows the next working day's opening; no catch-up
   burst the next morning beyond the daily limits.

---

## Scenario 11: Limits, activity log and the Daily Report

1. On `/Outreach/Assistant`, type `99` in a campaign daily limit.
   **Expected:** the field turns red with "99 is too high. The highest is 10."; a red box above
   the table says nothing is saved until it is fixed; Save shows the same list and saves nothing.
2. Change one value correctly and save.
   **Expected:** "1 value(s) changed"; exactly one new entry in the activity log with your name,
   the old and the new value.
3. On `/Assistants`, open the Cold Outreach Daily Report card, set two Send to addresses and press
   Send a test now. **Expected:** each address gets its own email; the card's activity log lists
   both.

---

## Scenario 12: Follow-up review in the browser

Use a **real** (not dry-run) campaign with a test prospect whose first email was accepted. To see
it without waiting, set that follow-up's `FollowUpDueDate` to a past date in the database and wait
for the next dispatcher cycle (or restart the app).

1. **Expected:** the follow-up becomes Due for review; the Review emails entry in the menu shows it
   in its count, and `/Outreach/ReviewFollowUps/{campaignId}` lists it with the exact preview and
   the first email's subject.
2. Try Approve with **neither** confirmation ticked, then with only one.
   **Expected:** the button stays grey and the server refuses; nothing is approved.
3. Record a reply outcome on the prospect, then reopen the follow-up.
   **Expected:** it is blocked and cannot be approved.
4. Tick both confirmations and approve a different follow-up. **Expected:** "Follow-up approved";
   it is sent within the send window and the daily limit, and the prospect page shows the
   follow-up pill. Leave one approved follow-up unsent past the end of the sender's local day.
   **Expected:** it returns to Due for review (it is not cancelled).
5. Move through several follow-ups with Approve and next. **Expected:** the two confirmations stay
   ticked within the same campaign's queue and are cleared when you arrive from another page.

## Scenario 13: Email results, attribution and campaign notes

1. Open the Overview of an email campaign that has no accepted email yet.
   **Expected:** Email results shows Contacted 0 and the conversion rate **Not available** (never
   0%); a dry-run email changes nothing.
2. After a real email is accepted, open that prospect. **Expected:** a Results card appears. Save
   Trial registrations 1, leave the other two blank. **Expected:** saved with your name and time;
   the blank fields stay Unknown.
3. Enter `-1` and `abc`. **Expected:** the save is refused, naming each field; the stored values do
   not change.
4. Reload the campaign Overview. **Expected:** trials 1, paid 0 with the number of Unknown
   prospects shown; conversion = paid divided by unique contacted, two decimals.
5. Add a campaign note in each category, including a 4,000-character one, and one of 4,001.
   **Expected:** the long one is refused; the others appear newest first with your name, 15 per
   page.

## Scenario 14: Evaluation groups and the market list

1. Open `/Outreach/EvaluationGroups` and create a group with a market such as CY or GR.
   **Expected:** it saves first, then opens the form listing the **email** campaigns of that
   market. A call campaign, or one with no market, is not listed.
2. Mark one campaign Included and another Excluded with a reason of 501 characters.
   **Expected:** the save is refused, naming the campaign. Shorten the reason and save.
   **Expected:** the report shows the included campaigns, the group total (a prospect contacted in
   two included campaigns counts once) and the excluded campaign with its reason.
3. Reopen the form. **Expected:** the market is disabled and explained; each change is in the audit
   trail with your name.
4. On the Campaigns page, try to change the market of a campaign that is in the group.
   **Expected:** refused with a message to remove it from the group first. Do the same on the
   campaign's Email settings page: same result.
5. In SQL, run `UPDATE [outreach].[Market] SET [IsActive] = 0 WHERE [Code] = 'MT'`.
   **Expected:** Malta no longer appears in any market list for new choices; a campaign or group
   already on Malta keeps working. Set it back to 1 afterwards.

## Scenario 15: Campaign marketer

1. Create a campaign. **Expected:** the Marketer column shows you; the form let you pick another
   active user.
2. As the marketer, edit the campaign and pick another user. **Expected:** two confirmations (the
   second in red); after both, the column changes and the audit trail has a `MarketerChanged`
   entry with both names and your name.
3. Cancel at the second confirmation. **Expected:** nothing changes.
4. Sign in as a user who is **not** the marketer, not a business owner and not a Super Admin.
   **Expected:** the Marketer dropdown of that campaign is disabled with an explanation.
5. A business owner or Super Admin can change it, with the same two confirmations.

## Scenario 16: Data requests (subject access tool)

Use a test prospect with a real address you control, an accepted email, an unsent follow-up, an
activity with notes and a recorded reply.

1. Open `/Outreach/DataRequests` and search for the address in **upper case**.
   **Expected:** one match with its emails, activity, outcomes, any results and suppression; a
   reply shows the note that retention never removes it. Search for an address that does not exist,
   and for text that is not an address. **Expected:** "No prospect with this address was found in
   this business" and a prompt for a full address.
2. Sign in as a user of **another business** and search the same address.
   **Expected:** the same "not found" answer; nothing reveals that it exists elsewhere.
3. Press Export data and confirm. **Expected:** a `.json` file downloads with the prospect, emails,
   outcomes and activity, and a reference such as DR-2026-0123; it contains no opt-out token, password
   or encrypted value. The audit trail has the export with your name.
4. As a user who is **not** a business owner or Super Admin, open the same page.
   **Expected:** Record objection and Erase are not shown; search and export still work.
5. As a business owner, press Record objection. **Expected:** the address is on the suppression list
   (source Objection), the unsent follow-up is Cancelled, the accepted email is unchanged, and a
   reference is shown.
6. Press Erase, continue, and type a **wrong** address. **Expected:** it is refused and nothing
   changes. Type the right address (any letter case). **Expected:** the prospect becomes "Erased
   prospect"; address, phone, website, notes and the content of every email are gone; the address is
   still on the suppression list; the campaign's Email results are the same as before (contacted,
   replies, opt-outs, paid); searching the address finds nothing; the audit trail has the erasure
   with the reference.
7. With the dispatcher on, queue an email to a second test prospect, then erase that prospect while
   its status is Sending. **Expected:** refused with "being sent right now"; nothing changes.
8. Import a workbook that contains the erased address again. **Expected:** the prospect is created
   but blocked by the suppression entry; it is never emailed.
9. Erase a prospect that was converted to a lead. **Expected:** the page warned that the lead and its
   contact in Sales are not changed; confirm they are still in Sales.

## Scenario 17: Retention (preview mode, then on)

1. On `/Outreach/DataRequests` read the Retention card. **Expected:** "Preview mode", the two
   periods (180 and 365 days by default) and the last run.
2. Make a test prospect in an **email** campaign look old: set its `CreatedAtUtc` 200 days back with
   no accepted email. Wait for the run at 03:30 UTC, or restart the app and watch the log.
   **Expected:** it is listed as "Never contacted" and due; nothing is changed; the audit trail has
   one `RetentionPreview` entry for the business. A prospect in a **call** campaign of the same age is
   never listed.
3. Set a retention hold with "Keep (hold)". **Expected:** it leaves the list; the audit trail has the
   hold with your name. Remove the hold again (by SQL or the prospect) when done.
4. Give another old prospect a recorded reply, and convert a third to a lead. **Expected:** neither is
   ever listed.
5. As a Super Admin press Switch on retention and confirm. **Expected:** "Switched on". After the next
   daily run the due prospect is anonymised (name "Erased prospect", content gone), with a
   `RetentionAnonymised` audit entry; the campaign's Email results do not change; a second run does
   nothing for it.
6. As a user who is **not** a Super Admin, check the Retention card. **Expected:** no switch is shown.
   Switch back to preview mode as a Super Admin when you want to stop the job.
7. Disqualify a test prospect in an email campaign. **Expected:** with retention on, its research
   text (evidence, why it fits, source) is cleared at the next run, while its name and address stay.

## Scenario 18: Reply mailbox, reader and outcome review (Phase D)

Needs migration **240** and a real sender mailbox you can read and send from. Run it in Development:
`OutreachOptions:EnableInboxReader` is `true` only in `appsettings.Development.json` (git-ignored) and
`false` in `appsettings.json`. Without it no mailbox is ever contacted. The assistant must be on.

1. Open `/Outreach/Senders`, edit the sender, and look at **Reply mailbox**. **Expected:** three modes. A
   new, unsaved sender only shows "Save the sender account first".
2. Choose **Same as the sender**, enter the IMAP host, port 993 and SSL on connect, and **Save reply
   mailbox**. **Expected:** the status says Pending approval and "not tested yet".
3. As a user who is not a Super Admin, check the buttons. **Expected:** no Approve button.
4. Click **Test reply mailbox** with a wrong port. **Expected:** a plain cause (timeout or certificate), never the
   password. Fix it and test again. **Expected:** "folder opened read-only", status line "last test passed".
5. As a Super Admin approve it. Change the folder name and save. **Expected:** the mailbox is Pending
   approval again, the test no longer counts, and Approve fails with "Run a successful Test connection...".
   Test again and approve.
6. Note which messages in the real inbox are unread, then wait two poll cycles (120 seconds each).
   **Expected:** the first poll only starts from the end of the folder, so old mail is not processed. Afterwards the
   unread and flagged state of every message is unchanged and nothing was moved or deleted.
7. Send a real (not dry-run) campaign email to a test address you control and **reply** to it from that address.
   **Expected:** within about two minutes the email in the Email log shows a reply, the unsent follow-up is
   cancelled, and `/Outreach/OutcomeReview` lists the prospect under "Replies received" as Certain. No outcome is
   recorded and nothing is suppressed, whatever the reply says (try "please unsubscribe me").
8. Send a real email to an address that does not exist on a domain whose server bounces. **Expected:** a delivery
   report arrives, the Outcome review page lists a **Hard bounce** with the reason, status code and "matched by
   message id". The address is on the Suppression list and the follow-up is cancelled. The Outcomes
   menu entry and the assistant card show 1 pending.
9. Click **Reject**. **Expected:** a reason is required; afterwards the address is off the Suppression list,
   the cancelled follow-up stays cancelled, and an audit entry exists.
10. As a user who is neither Super Admin, the founder nor a designated reviewer, open the page. **Expected:** the list is
    visible but there are no Confirm or Reject buttons. A Super Admin designates that user as a reviewer; the
    buttons appear.
11. Reply from the test address with an out-of-office setting on (or send from a mailbox with an automatic
    reply). **Expected:** an Out of office outcome, no effect on the follow-up.
12. Reply to the email from another address at the same company domain. **Expected:** an Uncertain match, no
    outcome, no change to the follow-up.
13. Leave an outcome pending, then move its `LastReminderAtUtc` and `RecordedAtUtc` back 25 hours in the database.
    **Expected:** at the next cycle the reviewers get a reminder email and an administrator alert is raised.
14. Change the sender mailbox password at the mail server and wait five polls. **Expected:** an administrator
    alert and a warning on the assistant card. Sending is not affected. Fix the password in the sender
    account, save, test and approve again.
15. Set the **Add new** mode with a separate reply address and approve it. **Expected:** new emails carry that
    address as Reply-To (check the headers in Gmail). With "also use for bounces" the envelope sender (Return-Path)
    is that address; check a dry run first, because some servers refuse a sender they do not own.

## Scenario 19: Auto-approve, retry all and failure rules (Phase A3)

Use a **dry-run-free** test campaign in Development only. Auto-approve sends nothing by itself, but approved emails
are sent by the dispatcher, so use test prospects whose address you control.

1. Open the review queue of a campaign in a business with fewer than 30 emails approved by hand. **Expected:** "Auto-approve is OFF ·
   available after 30 manual approvals (N to go)" and no Switch on button.
2. Approve emails by hand until the count reaches 30. **Expected:** the Switch on button appears. Follow-ups
   and dry-run emails do not count.
3. Click **Switch on** and confirm. **Expected:** a warning dialog first, then "Auto-approve is on". The audit trail has a
   "SwitchedOn" entry with your name.
4. Import or add a clean first email for an eligible, verified prospect and wait one dispatcher cycle (30 seconds).
   **Expected:** the email is Approved and marked automatic under your user, with the policy version stored.
5. Add a first email that fails a check (an unverified address, or a link in the text), and another while the market policy is
   not Approved. **Expected:** both stay Drafts. The review queue shows "Not approved automatically: ..." with the reasons.
6. Edit an email, or revoke the approval of an automatic one. **Expected:** it is never approved automatically again. A follow-up and
   a dry-run email are never approved automatically either.
7. **Switch off.** **Expected:** the automatic approvals that are not sending yet return to Draft and need your approval; manual
   approvals stay. Each revoked email has an "ApprovalRevoked" entry.
8. On Delivery problems choose a campaign that has failed emails. **Expected:** a "Retry all eligible in this campaign" button. Run it.
   **Expected:** temporary failures go back to the queue, permanent ones and ones that fail a check are skipped with the reasons
   grouped, and emails in Unknown status are untouched.
9. As a Super Admin open **Edit rules** (`/Outreach/FailureRules`). Add a rule with a response text pattern, then switch it off and on
   again. **Expected:** each change is saved, audited with old and new values, and listed on Delivery problems. A user who is not
   a Super Admin is sent back to Delivery problems. A permanent class with retries above 0 is refused with a message.

---

## Open operational checks

These are not covered by code or tests and must be confirmed before the first real batch:

- **Data Protection key ring:** confirm where the key ring that protects sender passwords is
  stored on the production server and that it is backed up. If it is lost or replaced, every
  stored sender password becomes unreadable and the senders go Failing until the passwords are
  entered again.
- **Mail server certificate:** confirm the certificate of the sender's SMTP host matches the host
  name entered in the sender account (Scenario 2, step 4).
- **Forwarded headers for the opt-out rate limit:** in production the visitor address comes from
  `CF-Connecting-IP`. Confirm the origin firewall only admits Cloudflare, so the header cannot be
  forged and the limit applies per visitor, not to Cloudflare's edge as a whole.
- **Legal gates:** the UK compliance policy stays Draft until the legal opinion is received; the
  footer wording and the Business Prospecting Privacy Notice are confirmed by that review.

## Launch gates that stay with the founder

Nothing below is a code task. Real sending to prospects stays blocked by design until the gates marked **blocking** are done.

| Gate | Blocking | Notes |
|------|----------|-------|
| Legal opinion on the UK compliance policy and the footer wording | Yes | The UK policy stays Draft until then; a Super Admin approves it only afterwards. Ask the lawyer whether anonymised statistics rows count as non-personal data. |
| Chaplin Pro legal pages (privacy policy, trust centre statement, cookie banner) | Yes | They must describe prospect processing, hosting and retention before the first real batch. |
| Mail authentication of the sending domain (SPF, DKIM, DMARC) recorded as verified | Yes | The go-live checklist item; the dispatcher refuses a campaign without it. |
| Data Protection key ring location and backup | Yes | Without it every stored mailbox password becomes unreadable. |
| Rotate the exposed secrets (database passwords, reCAPTCHA and Stripe keys) | Yes | Keep them in User Secrets or the server environment. A database password is still in a comment of `appsettings.Development.json` on your machine. |
| Cloudflare: origin admits only Cloudflare | Yes | So `CF-Connecting-IP` cannot be forged and the opt-out rate limit works per visitor. |
| Signature wording and HTML signatures (open point 24) | No | Plain text only is built. |
| Auto-approve unlock rule of 30 manual approvals (open point 23) | No | Built as proposed; keep it off in production until you have used the review queue for real. |
| Retention switch | No | Stays in preview mode until a Super Admin switches it on. |
| `EnableDispatcher` and `EnableInboxReader` in production | No | Both stay false in `appsettings.json`; switch them on only in the production environment's settings, after Scenarios 1, 3 and 18. |
| Real mailbox test of the reply mailbox (Scenario 18) | No | Needs a mailbox you can read and send from. |

## Production deployment checklist

1. Apply migrations **235, 236, 237, 238, 239, 240, 241, 242, 243, 244** in that order. Keep
   `OutreachOptions:EnableInboxReader` false in production until a reply mailbox is approved and Scenario 18 has passed. Deployment runs the numbered
   migrations; `FullSchema_Deploy.sql` is obsolete and is not used.
2. Keep `OutreachOptions:EnableDispatcher` off in production until the first real batch is
   approved; switch it on in the production environment's settings only then.
3. Rotate the secrets that were exposed earlier (database passwords, reCAPTCHA and Stripe keys)
   and keep them in User Secrets or the server's environment, not in `appsettings` files.
4. Approve the UK compliance policy only after the legal opinion.
5. Run Scenario 1 and Scenario 3 once on production with dry run before switching it off.
