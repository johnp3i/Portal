I agree with KIRO's decision to raise these issues before enabling the Cold Outreach Assistant. However, I would distinguish between **statutory legal requirements, recommended compliance practices and internal engineering safeguards**.

We should comply with the applicable legislation without unnecessarily complicating the implementation or introducing expensive administrative dependencies before validating our commercial model.

There are three areas we need to examine:

-   The legality of international B2B cold email outreach.
-   Whether the existing Chaplin Pro legal documentation adequately covers prospective customers, rather than just registered users.
-   The minimum compliance controls that KIRO must implement before enabling the assistant.

One important distinction: **3 Inventors Limited is the organization conducting the direct marketing. Chaplin Pro is the product being promoted.** Our privacy documentation and data-controller identification must reflect that relationship.

**1. United Kingdom — KIRO's assessment is substantially correct**

I successfully accessed the ICO's official B2B marketing guidance, which KIRO could not access.

The ICO explicitly distinguishes corporate subscribers from individual subscribers under the Privacy and Electronic Communications Regulations (PECR).

| **Recipient**                       | **Unsolicited B2B email without prior consent** |
|-------------------------------------|-------------------------------------------------|
| Limited company (Ltd)               | Permitted under PECR                            |
| Public limited company (PLC)        | Permitted under PECR                            |
| Limited liability partnership (LLP) | Permitted under PECR                            |
| Scottish partnership                | Permitted under PECR                            |
| Certain government bodies           | Permitted under PECR                            |
| Sole trader                         | Generally not permitted                         |
| Ordinary English partnership        | Generally not permitted                         |
| Unverified business structure       | Exclude from our pilot                          |

Corporate recipients can receive unsolicited marketing emails without prior consent under PECR, provided the sender is identifiable and a valid opt-out contact method is supplied. Other applicable data protection obligations still apply.

ico.org.uk+1

**Generic versus personal email addresses**

This distinction is particularly important for our prospect research.

| **Example**                     | **Treatment**                           |
|---------------------------------|-----------------------------------------|
| info@example-ltd.co.uk          | Generally corporate contact information |
| sales@example-ltd.co.uk         | Generally corporate contact information |
| john.smith@example-ltd.co.uk    | Personal data in a corporate context    |
| examplebusiness@gmail.com       | Subscriber status requires verification |
| Individual freelancer's address | Potential individual subscriber         |

A named employee's corporate email address can still be used for B2B outreach where the relevant conditions are satisfied. However, processing that person's information introduces data protection obligations.

The ICO also confirms that publicly accessible information may be used for B2B marketing, subject to applicable privacy and electronic marketing rules. Public availability is not, by itself, consent.

ico.org.uk+1

Official source: [ICO — Business-to-business marketing](https://ico.org.uk/for-organisations/direct-marketing-and-privacy-and-electronic-communications/business-to-business-marketing/?n=@&utm_source=chatgpt.com).

**Our initial restriction**

I would initially target verified UK limited companies and LLPs, preferably through published corporate role-based email addresses.

This is a conservative **3 Inventors internal policy**, not a statement that every other form of B2B outreach is unlawful.

It simplifies prospect qualification and reduces our initial compliance exposure.

**2. France — more promising than KIRO's assessment suggests**

I found updated guidance published by the CNIL on **10 June 2026**, specifically addressing electronic marketing.

It confirms that B2B commercial prospecting may rely on legitimate interests when the commercial proposition relates to the recipient's professional responsibilities.

The conditions include transparency about the processing and an uncomplicated, free mechanism to object to further marketing. The CNIL's accompanying guidance also addresses disclosure of the data's origin.

CNIL+1

For Chaplin Pro, introducing project collaboration software to an event management agency would be a reasonable example of professional relevance, subject to the remaining legal conditions.

KIRO's cautious interpretation is reasonable. However, France is not necessarily an unsuitable market.

Official sources:

-   [CNIL — Electronic commercial prospecting (June 2026)](https://www.cnil.fr/fr/la-prospection-commerciale-par-courrier-electronique-sms-mms-et-automate-dappel?trk=public_post_comment-text&utm_source=chatgpt.com)
-   [CNIL — Electronic communications with prospects and customers](https://www.cnil.fr/fr/communication-electronique-quelles-regles?utm_source=chatgpt.com)

I would nevertheless leave France outside our initial pilot. This is primarily a scope-control decision: localization, legal review, messaging and customer acquisition should be validated in one market first.

**3. An important omission in KIRO's assessment — Cyprus**

This is the most significant issue I identified.

We are examining UK, US and French legislation because these are potential recipient markets. However, **3 Inventors Limited is established in Cyprus and conducts its processing activities from Cyprus.**

Section 106 of Cyprus Law 112(I)/2004 contains provisions governing unsolicited electronic communications for direct marketing, including prior consent requirements and an existing-customer exception.

112(I)/2004+1

We therefore need to establish:

-   Whether the relevant Cypriot provisions permit unsolicited outreach to corporate subscribers.
-   How those provisions apply when a Cyprus-established company targets corporate recipients abroad.
-   Whether our proposed automated dispatch process introduces additional obligations.

Official legislative text: [Cyprus Law 112(I)/2004 — Section 106](https://www.cylaw.org/nomoi/enop/ind/2004_1_112/section-scb7627575-4540-c8ab-74d1-0d41670d2dd7.html?utm_source=chatgpt.com).

**We cannot assume that compliance with UK PECR alone makes the entire operation lawful for 3 Inventors.**

I would seek a focused legal opinion from a Cypriot lawyer specializing in GDPR and electronic communications before activating the campaign.

Unlike commissioning three separate comprehensive international legal reviews, this is a targeted question that addresses our most immediate uncertainty.

**4. United States — CAN-SPAM Act**

I also accessed the Federal Trade Commission's official compliance guide.

KIRO's interpretation is substantially correct. The CAN-SPAM Act does not generally require prior consent for commercial emails, but its requirements apply to B2B communications as well.

| **Requirement**                | **FTC position**                             |
|--------------------------------|----------------------------------------------|
| Prior consent                  | Generally not required                       |
| Sender identity                | Accurate and identifiable                    |
| Subject line                   | Must not be misleading                       |
| Commercial purpose             | Must be clearly disclosed                    |
| Physical postal address        | Required                                     |
| Opt-out mechanism              | Required                                     |
| Opt-out processing             | Within 10 business days                      |
| Opt-out mechanism availability | At least 30 days after dispatch              |
| Third-party marketing          | Does not remove the company's responsibility |

The FTC guide currently displays a maximum penalty of \$53,088 per violating email. However, its penalty figure is dated January 2024, so I would not represent this as the verified November 2026 maximum.

Federal Trade Commission

Official source: [FTC — CAN-SPAM Act: A Compliance Guide for Business](https://www.ftc.gov/business-guidance/resources/can-spam-act-compliance-guide-business?utm_source=chatgpt.com).

From an implementation perspective, the US requirements are manageable.

However, the Cypriot legal uncertainty remains applicable, and we also need to consider EU GDPR obligations arising from our establishment in Cyprus.

**5. Recommended market strategy**

| **Market**         | **Commercial priority** | **Compliance position**                               |
|--------------------|-------------------------|-------------------------------------------------------|
| United Kingdom     | First                   | Corporate recipients only during pilot                |
| United States      | Second                  | CAN-SPAM and applicable privacy compliance            |
| France             | Third                   | Professional relevance, transparency and localization |
| Other EU countries | Later                   | Individual jurisdiction assessment                    |

I would not introduce an unrestricted international campaign configuration. Each jurisdiction should be explicitly approved before email dispatch is permitted.

That does not mean we need to build a sophisticated regulatory engine.

**6. Review of the existing Chaplin Pro legal pages**

I reviewed all four pages. The versions dated **3 October 2026** are the basis of my assessment below.

There were some discrepancies between older cached versions and the more recently retrieved pages, so I have used the newer versions.

**Terms of Service**

No specific cold outreach amendment required

The current terms correctly describe the 14-day no-card trial, read-only status after expiry and affirmative acceptance of a paid subscription. They also distinguish the contracting organization from invited users.

[Existing Terms of Service](https://pro.chaplin.events/legal/terms?utm_source=chatgpt.com)

Chaplin Pro

**Privacy Policy**

Requires revision or a supplementary notice

The policy distinguishes controller and processor responsibilities appropriately. However, it does not expressly cover externally researched prospects or unsolicited B2B marketing. Hosting information and retention arrangements also need updating.

[Existing Privacy Policy](https://pro.chaplin.events/legal/privacy?utm_source=chatgpt.com)

Chaplin Pro

**Cookie Policy**

Independent compliance issue

The policy identifies Plausible and Google reCAPTCHA, but their consent requirements and integration with the cookie banner remain under review. This requires technical verification.

[Existing Cookie Policy](https://pro.chaplin.events/legal/cookies?utm_source=chatgpt.com)

Chaplin Pro

**Trust Centre**

Infrastructure update required

The current page still identifies Database Mart and US hosting, with the European migration described as pending.

[Existing Trust Centre](https://pro.chaplin.events/legal/trust-centre?utm_source=chatgpt.com)

Chaplin Pro

**7. Privacy architecture — one company, multiple products**

I would approach the direct marketing privacy requirements differently from KIRO.

Instead of creating independent prospect privacy policies for Chaplin Pro, WorkforcePi, Guardian, EOMFA and every subsequent platform, I would create a **centralized 3 Inventors Business Prospecting Privacy Notice**.

| ![](media/1e25fcd014f4fb7253ab4d93a537ce4d.png) |
|-------------------------------------------------|

Proposed URL:

https://www.3inventors.com/legal/business-prospecting

This is a proposed new page, not an existing verified URL.

Each platform would retain its own service-specific privacy policy, while our central prospecting notice would govern the company's own customer acquisition activities.

This avoids policy duplication and future inconsistencies.

**What the new notice should cover**

| **Section**             | **Required content**                                                   |
|-------------------------|------------------------------------------------------------------------|
| Controller              | Full legal entity, address and contact details                         |
| Scope                   | Business prospecting and direct marketing                              |
| Data categories         | Business identity, professional contacts and communication history     |
| Data sources            | Company websites, public registers and other approved research sources |
| Purpose                 | Identification and acquisition of relevant business customers          |
| Lawful basis            | Legitimate interests where legally permitted, consent where required   |
| Legitimate interests    | Relevant and proportionate promotion of business software              |
| Recipients              | Service providers and authorized personnel                             |
| International transfers | Actual processing locations and applicable safeguards                  |
| Retention               | Defined prospect and communication retention periods                   |
| Right to object         | Unconditional right to object to processing for direct marketing       |
| Suppression             | Minimal information retained to prevent unwanted future contact        |
| Complaints              | Applicable supervisory authority details                               |
| Privacy contact         | Monitored company privacy mailbox                                      |

Where GDPR Article 14 applies because personal data was obtained indirectly, the required information must generally be provided within one month and, if the data is used for communication sooner, no later than the first communication.

A privacy notice link is a practical component of that disclosure, but the email should also clearly identify the sender, explain the reason for contact and highlight the right to object.

**Publishing a privacy notice does not itself establish a lawful basis or override an electronic marketing consent requirement.**

**8. Legitimate Interests Assessment (LIA)**

We should have a documented LIA before relying on legitimate interests to process identifiable prospect information.

It does not need to be a lengthy document.

| **Assessment**          | **Our proposed justification**                                             |
|-------------------------|----------------------------------------------------------------------------|
| Purpose test            | Acquisition of business customers for relevant software products           |
| Necessity test          | Limited professional contact information needed for targeted communication |
| Balancing test          | Professional relevance, reasonable expectations and limited intrusion      |
| Data minimization       | Public business contact information only                                   |
| Communication frequency | One introduction and maximum one follow-up                                 |
| Profiling               | Business qualification, without sensitive personal profiling               |
| Safeguards              | Human approval, suppression and restricted sending volumes                 |
| Transparency            | Source disclosure and prospecting privacy notice                           |

However, this is a preliminary assessment framework, not a completed LIA. We must evaluate whether recipients could reasonably expect their publicly available information to be used in this manner.

I would maintain a centralized assessment and adapt it where the product, market or processing activities introduce materially different risks.

**9. Prospect data retention**

The existing Chaplin Pro privacy policy leaves several retention periods to be finalized. For prospecting, I would define explicit periods from the beginning.

| **Data category**                      | **Proposed retention**                                                         |
|----------------------------------------|--------------------------------------------------------------------------------|
| Uncontacted research prospects         | 6 months, then review                                                          |
| Contacted prospects without engagement | 12 months from last contact                                                    |
| Engaged prospects                      | While the commercial opportunity remains active, subject to periodic review    |
| Disqualified prospects                 | Delete unnecessary research data                                               |
| Suppression records                    | Retain minimal information for as long as necessary to prevent renewed contact |
| Dispatch audit records                 | Defined compliance retention period                                            |

These are proposed internal policies, not statutory retention periods.

There is also an important engineering distinction:

Deleting a prospect must not delete their suppression record where continued retention of that minimal record is necessary to respect an objection.

Otherwise, our next Excel import could inadvertently reintroduce someone who previously unsubscribed.

**10. Required changes to the 3 Inventors Portal**

I agree with KIRO about market-specific approval. However, I would place the approval primarily at the **jurisdiction policy level**, rather than requiring a separate legal opinion for every campaign.

| ![](media/26a4f90296bb3aa7b64977e1a0450a42.png) |
|-------------------------------------------------|

**Minimal domain model**

| **Entity**                | **Responsibility**                                  |
|---------------------------|-----------------------------------------------------|
| OutreachCompliancePolicy  | Approved jurisdiction requirements and version      |
| ProspectingCampaign       | References applicable policy                        |
| Prospect                  | Stores recipient eligibility and research evidence  |
| OutreachApproval          | Records approved message and policy version         |
| OutreachSuppression       | Persists objections, opt-outs and blocked addresses |
| Existing ProspectActivity | Records communication outcomes                      |
| Existing Outbox           | Controls reliable dispatch                          |

We should not implement a legal rules engine. A versioned policy with explicit approval and deterministic eligibility checks is sufficient for the MVP.

**Dispatch validation**

| **flowchart TD**<br> **A[Approved outreach message] --\> B{Market policy approved?}**<br> **B -- No --\> X[Block dispatch]**<br> **B -- Yes --\> C{Recipient eligible?}**<br> **C -- No --\> X**<br> **C -- Yes --\> D{Suppressed or objected?}**<br> **D -- Yes --\> X**<br> **D -- No --\> E{Required disclosures present?}**<br> **E -- No --\> X**<br> **E -- Yes --\> F{Campaign and sending limits valid?}**<br> **F -- No --\> Y[Hold or cancel]**<br> **F -- Yes --\> G[Outbox dispatch]** |
|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|

The policy must be checked immediately before dispatch, not merely when the campaign is created.

A campaign-level approval must not override a suspended or superseded jurisdiction policy.

**11. Standardized email footer**

I recommend generating the compliance footer deterministically within the portal.

The external AI assistant should personalize the subject and commercial message, but it must not be responsible for constructing or modifying mandatory legal disclosures.

Proposed standardized outreach footer

Kind regards,

**John Papamichael**

Founder \| 3 Inventors Limited

www.3inventors.com

3 Inventors Limited — Registered in the Republic of Cyprus

Company registration number: [Registration number]

Registered office: [Full postal address]

This is a commercial introduction to Chaplin Pro. We obtained your business contact details from publicly available business information at [Source].

If you do not wish to receive further marketing communications from 3 Inventors Limited, simply reply to this email and we will remove you from future outreach.

Business Prospecting Privacy Notice: [Approved privacy URL]

The registration number, full postal address and privacy URL remain placeholders until confirmed.

For our initial volume, a monitored reply-based opt-out mechanism is practical and may satisfy relevant requirements without developing an unsubscribe landing page.

Our internal policy should be to process opt-outs immediately upon discovery, rather than use the maximum permitted statutory period.

The suppression registry and inbox reconciliation process must operate across all our products and sending accounts, where the objection covers marketing from 3 Inventors as a whole.

**12. Additional legal issues identified during the review**

These are not directly part of Cold Outreach, but we should address them.

| **Issue**                                   | **Action**                                                            | **Priority** |
|---------------------------------------------|-----------------------------------------------------------------------|--------------|
| Privacy Policy still references US hosting  | Update sections 5 and 9                                               | High         |
| Trust Centre still references Database Mart | Update infrastructure statement                                       | High         |
| International data transfers                | Review all providers, not just hosting                                | High         |
| Cookie banner integration                   | Verify actual behaviour against declared preferences                  | High         |
| Trial workspace retention                   | Define read-only duration and deletion policy                         | Medium       |
| Data Processing Agreement                   | Confirm an Article 28-compliant arrangement is available to customers | High         |
| Corporate identification                    | Publish full legal and postal details                                 | High         |

Moving the production infrastructure to Europe is a positive development, but it does not automatically establish that every processing activity remains within Europe.

We must also account for email infrastructure, external service providers and the handling of prospect data by external AI assistants.

In particular, AI-assisted prospect research should minimize the disclosure of identifiable personal information and use appropriately reviewed services and data-processing arrangements.

**13. Do we need a lawyer in every market?**

I would not make separate legal opinions from three international lawyers an unconditional engineering requirement.

There is a difference between obtaining sufficient legal assurance and introducing unnecessary administrative expenditure.

My proposed sequence is:

1.  Obtain a focused Cypriot legal opinion covering cross-border unsolicited corporate email marketing.
2.  Confirm the legal requirements for the UK pilot, including the territorial application of UK GDPR and any representative obligation.
3.  Finalize the centralized prospecting privacy notice and LIA.
4.  Implement the compliance safeguards in the portal.
5.  Approve and activate the UK policy.
6.  Evaluate additional markets independently when commercially justified.

**14. Final assessment of KIRO's proposal**

**Retain**

Jurisdiction controls, lawful basis, source evidence, company identification, privacy disclosure, opt-out handling and documented approval.

**Revise**

Centralize prospecting privacy documentation, use reusable jurisdiction policies and distinguish legal requirements from conservative internal restrictions.

**Resolve before launch**

Applicability of Cyprus electronic communications legislation to our international outbound marketing activities.

My recommendation is to allow KIRO to continue implementation without interruption, with actual external dispatch disabled until the legal uncertainty is resolved.

We can develop the mechanism, prepare the research prompts, test with controlled internal addresses and validate the operational workflow in parallel.

I would prepare four supporting documents next:

| **Document**                                     | **Purpose**                                               |
|--------------------------------------------------|-----------------------------------------------------------|
| 3I_International_Outreach_Compliance_Doctrine.md | Binding internal engineering and operational requirements |
| 3I_Business_Prospecting_Privacy_Notice.md        | Centralized public privacy notice                         |
| 3I_Legitimate_Interests_Assessment.md            | Documented assessment for eligible processing             |
| 3I_Cold_Outreach_Legal_Review_Brief.md           | Focused questions for our legal adviser                   |

The principal blocker is legal interpretation, not software implementation. My review provides a regulatory and technical assessment based on the retrieved sources, but it does not constitute a formal legal opinion or authorization to launch.

**We should build a reusable, compliant customer acquisition capability for 3 Inventors, not a temporary email campaign for Chaplin Pro.** The additional compliance work will therefore benefit every platform we subsequently commercialize.
