/*
    Migration: 235_CreateOutreachSchemaAndTables
    Description: Cold Email Outreach pilot, phase A. Creates the [outreach] schema (new business
                 module) and its phase A tables:

                   BusinessEnhancedModule, SenderAccount, OutreachProfile, CompliancePolicy,
                   DeliveryFailureRule, CampaignLimit, CampaignTestMailbox, ReadinessItem,
                   ProspectEligibility, OutreachMessage, SendAttempt, SenderDailyQuota,
                   CampaignDailyQuota, OutcomeRecord, Suppression, AuditEntry

                 Status and type columns are TINYINT and match the C# enums in
                 Portal.Infrastructure/Entities/Outreach/OutreachEnums.cs (never renumber).

                 CampaignTestMailbox, ReadinessItem and ProspectEligibility also carry BusinessId
                 so every repository query can filter on the tenant explicitly (workers run
                 without a tenant context).

                 Not in this migration: ProspectAttribution, CampaignNote, EvaluationGroup,
                 EvaluationGroupCampaign (238, phase B); ReplyMailbox, InboundMessage,
                 OutcomeReviewer and the OutcomeRecord -> InboundMessage foreign key (239, phase D).

    Spec: .kiro/specs/cold-email-outreach (design.md, "Data model").
    This script is idempotent - safe to run multiple times.
*/

USE [Portal]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

-- ---- Schema -------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'outreach')
BEGIN
    EXEC('CREATE SCHEMA [outreach]');
    PRINT 'Created schema [outreach].';
END
GO

-- ---- 1. BusinessEnhancedModule (Business_Grant, R1.3) ---------------------------
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'BusinessEnhancedModule'
)
BEGIN
    CREATE TABLE [outreach].[BusinessEnhancedModule]
    (
        [Id]                     INT            IDENTITY(1,1) NOT NULL,
        [BusinessId]             INT            NOT NULL,
        [ModuleKey]              NVARCHAR(50)   NOT NULL,
        [IsEnabled]              BIT            NOT NULL CONSTRAINT [DF_BusinessEnhancedModule_IsEnabled] DEFAULT (0),
        [IsPlatformSmtpAllowed]  BIT            NOT NULL CONSTRAINT [DF_BusinessEnhancedModule_IsPlatformSmtpAllowed] DEFAULT (0),
        [GrantedByUserId]        NVARCHAR(450)  NULL,
        [GrantedAtUtc]           DATETIME       NULL,
        [TermsAcceptedAtUtc]     DATETIME       NULL,
        [TermsAcceptedByUserId]  NVARCHAR(450)  NULL,
        [UpdatedAtUtc]           DATETIME       NULL,
        [CreatedAtUtc]           DATETIME       NOT NULL CONSTRAINT [DF_BusinessEnhancedModule_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_BusinessEnhancedModule] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_BusinessEnhancedModule_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [UQ_BusinessEnhancedModule_Business_Module] UNIQUE ([BusinessId], [ModuleKey]),
        -- R1.9: a grant can only be enabled after terms acceptance is recorded.
        CONSTRAINT [CK_BusinessEnhancedModule_TermsBeforeEnable]
            CHECK ([IsEnabled] = 0 OR ([TermsAcceptedAtUtc] IS NOT NULL AND [TermsAcceptedByUserId] IS NOT NULL))
    );
    PRINT 'Created [outreach].[BusinessEnhancedModule].';
END
GO

-- ---- 2. SenderAccount (R2, R3) --------------------------------------------------
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'SenderAccount'
)
BEGIN
    CREATE TABLE [outreach].[SenderAccount]
    (
        [Id]                       INT             IDENTITY(1,1) NOT NULL,
        [BusinessId]               INT             NOT NULL,
        [Host]                     NVARCHAR(255)   NOT NULL,
        [Port]                     INT             NOT NULL,
        [SmtpSecurityModeTypeId]             TINYINT         NOT NULL,                -- 1 SslOnConnect, 2 StartTls
        [Username]                 NVARCHAR(255)   NOT NULL,
        [PasswordCipher]           NVARCHAR(MAX)   NULL,                    -- Data Protection ciphertext only, never plain text
        [FromAddress]              NVARCHAR(254)   NOT NULL,
        [DisplayName]              NVARCHAR(100)   NOT NULL,
        [ReplyToAddress]           NVARCHAR(254)   NULL,
        [DailyCap]                 INT             NOT NULL,
        [SendDaysMask]             TINYINT         NOT NULL,                -- bit 0 Monday .. bit 6 Sunday
        [SendWindowStartLocal]     TIME(0)         NOT NULL,
        [SendWindowEndLocal]       TIME(0)         NOT NULL,
        [TimeZoneId]               NVARCHAR(64)    NOT NULL,                -- IANA id
        [SenderAccountStatusTypeId]                   TINYINT         NOT NULL CONSTRAINT [DF_SenderAccount_Status] DEFAULT (1), -- 1 PendingApproval, 2 Active, 3 Paused, 4 Failing
        [PauseReason]              NVARCHAR(500)   NULL,
        [StatusDetail]             NVARCHAR(500)   NULL,
        [ConsecutiveFailureCount]  INT             NOT NULL CONSTRAINT [DF_SenderAccount_ConsecutiveFailureCount] DEFAULT (0),
        [LastTestResult]           NVARCHAR(500)   NULL,
        [LastTestAtUtc]            DATETIME        NULL,
        [ApprovedByUserId]         NVARCHAR(450)   NULL,
        [ApprovedAtUtc]            DATETIME        NULL,
        [Signature]                NVARCHAR(500)   NULL,                    -- plain text, required before approval of messages (R2.18)
        [NextSendAtUtc]            DATETIME        NULL,                    -- persisted pacing (R14)
        [LeaseOwner]               NVARCHAR(100)   NULL,
        [LeaseExpiresAtUtc]        DATETIME        NULL,
        [UpdatedAtUtc]             DATETIME        NULL,
        [CreatedAtUtc]             DATETIME        NOT NULL CONSTRAINT [DF_SenderAccount_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_SenderAccount] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_SenderAccount_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [CK_SenderAccount_Port] CHECK ([Port] BETWEEN 1 AND 65535),
        CONSTRAINT [CK_SenderAccount_SecurityMode] CHECK ([SmtpSecurityModeTypeId] IN (1, 2)),
        CONSTRAINT [CK_SenderAccount_Status] CHECK ([SenderAccountStatusTypeId] BETWEEN 1 AND 4),
        CONSTRAINT [CK_SenderAccount_DailyCap] CHECK ([DailyCap] >= 1),
        CONSTRAINT [CK_SenderAccount_SendDaysMask] CHECK ([SendDaysMask] BETWEEN 1 AND 127),
        CONSTRAINT [CK_SenderAccount_SendWindow] CHECK ([SendWindowEndLocal] > [SendWindowStartLocal]),
        CONSTRAINT [CK_SenderAccount_ConsecutiveFailureCount] CHECK ([ConsecutiveFailureCount] >= 0)
    );

    CREATE NONCLUSTERED INDEX [IX_SenderAccount_Business_Status]
        ON [outreach].[SenderAccount] ([BusinessId], [SenderAccountStatusTypeId]);

    PRINT 'Created [outreach].[SenderAccount].';
END
GO

-- ---- 3. OutreachProfile (R4) ----------------------------------------------------
-- No registration number column: it is read from [portal].[BusinessProfile] at render time (R4.2).
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'OutreachProfile'
)
BEGIN
    CREATE TABLE [outreach].[OutreachProfile]
    (
        [Id]                        INT              IDENTITY(1,1) NOT NULL,
        [BusinessId]                INT              NOT NULL,
        [ProfileName]               NVARCHAR(100)    NOT NULL,
        [PlatformName]              NVARCHAR(100)    NOT NULL,
        [LegalEntityName]           NVARCHAR(200)    NOT NULL,
        [RegistrationJurisdiction]  NVARCHAR(100)    NULL,
        [RegisteredOfficeAddress]   NVARCHAR(500)    NULL,
        [PrivacyNoticeUrl]          NVARCHAR(2048)   NULL,      -- empty until the privacy notice is published (R4.3)
        [ContactEmail]              NVARCHAR(254)    NULL,
        [ProductUrl]                NVARCHAR(2048)   NULL,
        [OptOutWording]             NVARCHAR(2000)   NOT NULL,
        [OptOutBaseUrl]             NVARCHAR(2048)   NULL,      -- overrides OutreachOptions.OptOutBaseUrl
        [UpdatedAtUtc]              DATETIME         NULL,
        [CreatedAtUtc]              DATETIME         NOT NULL CONSTRAINT [DF_OutreachProfile_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_OutreachProfile] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_OutreachProfile_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [UQ_OutreachProfile_Business_ProfileName] UNIQUE ([BusinessId], [ProfileName])
    );
    PRINT 'Created [outreach].[OutreachProfile].';
END
GO

-- ---- 4. CompliancePolicy (R32) --------------------------------------------------
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'CompliancePolicy'
)
BEGIN
    CREATE TABLE [outreach].[CompliancePolicy]
    (
        [Id]                INT              IDENTITY(1,1) NOT NULL,
        [BusinessId]        INT              NOT NULL,
        [MarketCode]        CHAR(2)          NOT NULL,
        [VersionNumber]     INT              NOT NULL,
        [CompliancePolicyStatusTypeId]            TINYINT          NOT NULL CONSTRAINT [DF_CompliancePolicy_Status] DEFAULT (1), -- 1 Draft, 2 Approved, 3 Suspended, 4 Superseded
        [ApprovedByUserId]  NVARCHAR(450)    NULL,
        [ApprovedAtUtc]     DATETIME         NULL,
        [DocumentRefs]      NVARCHAR(1000)   NULL,
        [Note]              NVARCHAR(1000)   NULL,
        [UpdatedAtUtc]      DATETIME         NULL,
        [CreatedAtUtc]      DATETIME         NOT NULL CONSTRAINT [DF_CompliancePolicy_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_CompliancePolicy] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_CompliancePolicy_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [UQ_CompliancePolicy_Business_Market_Version] UNIQUE ([BusinessId], [MarketCode], [VersionNumber]),
        CONSTRAINT [CK_CompliancePolicy_MarketCode] CHECK ([MarketCode] IN ('UK', 'US', 'FR')),
        CONSTRAINT [CK_CompliancePolicy_Status] CHECK ([CompliancePolicyStatusTypeId] BETWEEN 1 AND 4),
        CONSTRAINT [CK_CompliancePolicy_VersionNumber] CHECK ([VersionNumber] >= 1),
        -- An Approved policy always records who approved it and when.
        CONSTRAINT [CK_CompliancePolicy_ApprovedHasApprover]
            CHECK ([CompliancePolicyStatusTypeId] <> 2 OR ([ApprovedByUserId] IS NOT NULL AND [ApprovedAtUtc] IS NOT NULL))
    );
    PRINT 'Created [outreach].[CompliancePolicy].';
END
GO

-- R32.2: at most one Approved version per business and market.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UX_CompliancePolicy_Business_Market_Approved'
      AND object_id = OBJECT_ID(N'[outreach].[CompliancePolicy]')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UX_CompliancePolicy_Business_Market_Approved]
        ON [outreach].[CompliancePolicy] ([BusinessId], [MarketCode])
        WHERE [CompliancePolicyStatusTypeId] = 2;
END
GO

-- ---- 5. DeliveryFailureRule (R33) -----------------------------------------------
-- Platform-wide rules (no BusinessId), edited only by a Super_Admin.
-- Matching: every non-null criterion of a rule must match; a rule belongs to the level of its
-- highest-precedence criterion (enhanced code > reply code > text pattern). ResponseTextPattern is
-- a case-insensitive substring.
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'DeliveryFailureRule'
)
BEGIN
    CREATE TABLE [outreach].[DeliveryFailureRule]
    (
        [Id]                     INT             IDENTITY(1,1) NOT NULL,
        [ReasonName]             NVARCHAR(100)   NOT NULL,
        [EnhancedStatusCode]     VARCHAR(10)     NULL,          -- e.g. 5.1.1
        [SmtpReplyCode]          INT             NULL,          -- e.g. 550
        [ResponseTextPattern]    NVARCHAR(200)   NULL,
        [DeliveryFailureClassTypeId]           TINYINT         NOT NULL,      -- 1 PermanentRecipient, 2 PermanentPolicy, 3 Temporary, 4 Authentication
        [RetryCount]             INT             NOT NULL CONSTRAINT [DF_DeliveryFailureRule_RetryCount] DEFAULT (0),
        [InitialBackoffSeconds]  INT             NOT NULL CONSTRAINT [DF_DeliveryFailureRule_InitialBackoffSeconds] DEFAULT (0),
        [DeliveryFailureActionTypeId]                 TINYINT         NOT NULL CONSTRAINT [DF_DeliveryFailureRule_Action] DEFAULT (0), -- 0 None, 1 SuppressAddress, 2 PauseSender
        [IsHardBounce]           BIT             NOT NULL CONSTRAINT [DF_DeliveryFailureRule_IsHardBounce] DEFAULT (0),
        [Priority]               INT             NOT NULL CONSTRAINT [DF_DeliveryFailureRule_Priority] DEFAULT (0),
        [IsActive]               BIT             NOT NULL CONSTRAINT [DF_DeliveryFailureRule_IsActive] DEFAULT (1),
        [UpdatedByUserId]        NVARCHAR(450)   NULL,
        [UpdatedAtUtc]           DATETIME        NULL,
        [CreatedAtUtc]           DATETIME        NOT NULL CONSTRAINT [DF_DeliveryFailureRule_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_DeliveryFailureRule] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [CK_DeliveryFailureRule_FailureClass] CHECK ([DeliveryFailureClassTypeId] BETWEEN 1 AND 4),
        CONSTRAINT [CK_DeliveryFailureRule_Action] CHECK ([DeliveryFailureActionTypeId] BETWEEN 0 AND 2),
        CONSTRAINT [CK_DeliveryFailureRule_RetryCount] CHECK ([RetryCount] >= 0),
        CONSTRAINT [CK_DeliveryFailureRule_InitialBackoffSeconds] CHECK ([InitialBackoffSeconds] >= 0),
        -- R33.5: permanent classes never retry.
        CONSTRAINT [CK_DeliveryFailureRule_PermanentNoRetry] CHECK ([DeliveryFailureClassTypeId] NOT IN (1, 2) OR [RetryCount] = 0),
        -- A rule must match on something.
        CONSTRAINT [CK_DeliveryFailureRule_HasCriterion]
            CHECK ([EnhancedStatusCode] IS NOT NULL OR [SmtpReplyCode] IS NOT NULL OR [ResponseTextPattern] IS NOT NULL)
    );
    PRINT 'Created [outreach].[DeliveryFailureRule].';
END
GO

-- ---- 6. CampaignLimit (Campaign_Limits, R14, R28) -------------------------------
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'CampaignLimit'
)
BEGIN
    CREATE TABLE [outreach].[CampaignLimit]
    (
        [Id]                          INT            IDENTITY(1,1) NOT NULL,
        [BusinessId]                  INT            NOT NULL,
        [ProspectCampaignId]          INT            NOT NULL,
        [EmailDailyLimit]             INT            NOT NULL,
        [FollowUpDelayBusinessDays]   INT            NOT NULL,
        [UpdatedByUserId]             NVARCHAR(450)  NULL,
        [UpdatedAtUtc]                DATETIME       NULL,
        [CreatedAtUtc]                DATETIME       NOT NULL CONSTRAINT [DF_CampaignLimit_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_CampaignLimit] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_CampaignLimit_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [FK_CampaignLimit_ProspectCampaign] FOREIGN KEY ([ProspectCampaignId]) REFERENCES [sales].[ProspectCampaign]([Id]),
        CONSTRAINT [UQ_CampaignLimit_ProspectCampaign] UNIQUE ([ProspectCampaignId]),
        CONSTRAINT [CK_CampaignLimit_EmailDailyLimit] CHECK ([EmailDailyLimit] >= 1),
        CONSTRAINT [CK_CampaignLimit_FollowUpDelayBusinessDays] CHECK ([FollowUpDelayBusinessDays] >= 1)
    );
    PRINT 'Created [outreach].[CampaignLimit].';
END
GO

-- ---- 7. CampaignTestMailbox (Dry_Run recipients, R23) ---------------------------
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'CampaignTestMailbox'
)
BEGIN
    CREATE TABLE [outreach].[CampaignTestMailbox]
    (
        [Id]                  INT            IDENTITY(1,1) NOT NULL,
        [BusinessId]          INT            NOT NULL,
        [ProspectCampaignId]  INT            NOT NULL,
        [EmailAddress]        NVARCHAR(254)  NOT NULL,   -- stored normalised (trimmed, lower case)
        [CreatedByUserId]     NVARCHAR(450)  NULL,
        [CreatedAtUtc]        DATETIME       NOT NULL CONSTRAINT [DF_CampaignTestMailbox_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_CampaignTestMailbox] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_CampaignTestMailbox_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [FK_CampaignTestMailbox_ProspectCampaign] FOREIGN KEY ([ProspectCampaignId]) REFERENCES [sales].[ProspectCampaign]([Id]),
        CONSTRAINT [UQ_CampaignTestMailbox_Campaign_Address] UNIQUE ([ProspectCampaignId], [EmailAddress])
    );
    PRINT 'Created [outreach].[CampaignTestMailbox].';
END
GO

-- ---- 8. ReadinessItem (recorded go-live items, R24) -----------------------------
-- Item 1 of the checklist (policy Approved) is computed from CompliancePolicy and never stored.
-- Keys: 1 MailAuthentication (sender), 2 OptOutTested (sender), 3 DryRunPassed (campaign),
--       101 DkimHeaderVerification (sender, non-gating).
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'ReadinessItem'
)
BEGIN
    CREATE TABLE [outreach].[ReadinessItem]
    (
        [Id]                  INT             IDENTITY(1,1) NOT NULL,
        [BusinessId]          INT             NOT NULL,
        [ReadinessScopeTypeId]           TINYINT         NOT NULL,   -- 1 Sender, 2 Campaign
        [SenderAccountId]     INT             NULL,
        [ProspectCampaignId]  INT             NULL,
        [ReadinessItemKeyTypeId]             TINYINT         NOT NULL,
        [IsCompleted]         BIT             NOT NULL CONSTRAINT [DF_ReadinessItem_IsCompleted] DEFAULT (0),
        [CompletedByUserId]   NVARCHAR(450)   NULL,
        [CompletedAtUtc]      DATETIME        NULL,
        [Note]                NVARCHAR(1000)  NULL,
        [ClearedByUserId]     NVARCHAR(450)   NULL,       -- NULL when cleared automatically by a settings change
        [ClearedAtUtc]        DATETIME        NULL,
        [ClearReason]         NVARCHAR(500)   NULL,
        [UpdatedAtUtc]        DATETIME        NULL,
        [CreatedAtUtc]        DATETIME        NOT NULL CONSTRAINT [DF_ReadinessItem_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_ReadinessItem] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_ReadinessItem_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [FK_ReadinessItem_SenderAccount] FOREIGN KEY ([SenderAccountId]) REFERENCES [outreach].[SenderAccount]([Id]),
        CONSTRAINT [FK_ReadinessItem_ProspectCampaign] FOREIGN KEY ([ProspectCampaignId]) REFERENCES [sales].[ProspectCampaign]([Id]),
        CONSTRAINT [CK_ReadinessItem_ItemKey] CHECK ([ReadinessItemKeyTypeId] IN (1, 2, 3, 101)),
        -- Keys 1, 2 and 101 are per sender; key 3 is per campaign.
        CONSTRAINT [CK_ReadinessItem_Scope] CHECK (
            ([ReadinessScopeTypeId] = 1 AND [ReadinessItemKeyTypeId] IN (1, 2, 101) AND [SenderAccountId] IS NOT NULL AND [ProspectCampaignId] IS NULL)
         OR ([ReadinessScopeTypeId] = 2 AND [ReadinessItemKeyTypeId] = 3 AND [ProspectCampaignId] IS NOT NULL AND [SenderAccountId] IS NULL)
        ),
        CONSTRAINT [CK_ReadinessItem_CompletedHasUser]
            CHECK ([IsCompleted] = 0 OR ([CompletedByUserId] IS NOT NULL AND [CompletedAtUtc] IS NOT NULL))
    );

    CREATE UNIQUE NONCLUSTERED INDEX [UX_ReadinessItem_Scope_Item]
        ON [outreach].[ReadinessItem] ([ReadinessScopeTypeId], [SenderAccountId], [ProspectCampaignId], [ReadinessItemKeyTypeId]);

    PRINT 'Created [outreach].[ReadinessItem].';
END
GO

-- ---- 9. ProspectEligibility (R7, R8) --------------------------------------------
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'ProspectEligibility'
)
BEGIN
    CREATE TABLE [outreach].[ProspectEligibility]
    (
        [Id]                       INT              IDENTITY(1,1) NOT NULL,
        [BusinessId]               INT              NOT NULL,
        [ProspectId]               INT              NOT NULL,
        [CorporateLegalStatus]     NVARCHAR(100)    NULL,
        [EligibilityEvidenceUrl]   NVARCHAR(2048)   NULL,
        [IsEmailVerified]          BIT              NOT NULL CONSTRAINT [DF_ProspectEligibility_IsEmailVerified] DEFAULT (0),
        [VerifiedByUserId]         NVARCHAR(450)    NULL,
        [VerifiedAtUtc]            DATETIME         NULL,
        [VerifiedPageUrl]          NVARCHAR(2048)   NULL,
        [IsRetentionHold]          BIT              NOT NULL CONSTRAINT [DF_ProspectEligibility_IsRetentionHold] DEFAULT (0),
        [DomainOverrideReason]     NVARCHAR(500)    NULL,
        [DomainOverrideByUserId]   NVARCHAR(450)    NULL,
        [DomainOverrideAtUtc]      DATETIME         NULL,
        [UpdatedAtUtc]             DATETIME         NULL,
        [CreatedAtUtc]             DATETIME         NOT NULL CONSTRAINT [DF_ProspectEligibility_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_ProspectEligibility] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_ProspectEligibility_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [FK_ProspectEligibility_Prospect] FOREIGN KEY ([ProspectId]) REFERENCES [sales].[Prospect]([Id]),
        CONSTRAINT [UQ_ProspectEligibility_Prospect] UNIQUE ([ProspectId]),
        CONSTRAINT [CK_ProspectEligibility_VerifiedHasUser]
            CHECK ([IsEmailVerified] = 0 OR ([VerifiedByUserId] IS NOT NULL AND [VerifiedAtUtc] IS NOT NULL))
    );
    PRINT 'Created [outreach].[ProspectEligibility].';
END
GO

-- ---- 10. OutreachMessage (R10 to R19) -------------------------------------------
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'OutreachMessage'
)
BEGIN
    CREATE TABLE [outreach].[OutreachMessage]
    (
        [Id]                             INT              IDENTITY(1,1) NOT NULL,

        -- Identity and scope
        [BusinessId]                     INT              NOT NULL,
        [ProspectCampaignId]             INT              NOT NULL,
        [ProspectId]                     INT              NOT NULL,
        [MessageSequence]                TINYINT          NOT NULL,   -- 1 initial, 2 follow-up
        [SenderAccountId]                INT              NULL,
        [OutreachProfileId]              INT              NULL,
        [IsDryRun]                       BIT              NOT NULL CONSTRAINT [DF_OutreachMessage_IsDryRun] DEFAULT (0),

        -- Content (final text, no templates or merge fields)
        [RecipientAddress]               NVARCHAR(320)    NOT NULL,   -- normalised snapshot
        [Subject]                        NVARCHAR(200)    NOT NULL,
        [Body]                           NVARCHAR(MAX)    NOT NULL,   -- at most 10,000 characters, enforced in code
        [IsManuallyEdited]               BIT              NOT NULL CONSTRAINT [DF_OutreachMessage_IsManuallyEdited] DEFAULT (0),
        [ApprovedContentHash]            VARCHAR(64)      NULL,       -- SHA-256 hex of subject and body
        [ApprovedByUserId]               NVARCHAR(450)    NULL,
        [ApprovedAtUtc]                  DATETIME         NULL,
        [ApprovalKindTypeId]                   TINYINT          NULL,       -- 1 Manual, 2 Auto
        [ApprovedPolicyVersion]          INT              NULL,
        [FailedConditions]               NVARCHAR(1000)   NULL,       -- why a Draft was not auto-approved

        -- Lifecycle
        [OutreachMessageStatusTypeId]                         TINYINT          NOT NULL CONSTRAINT [DF_OutreachMessage_Status] DEFAULT (1),
        [StatusReason]                   NVARCHAR(1000)   NULL,
        [QueuedAtUtc]                    DATETIME         NULL,
        [NextAttemptAtUtc]               DATETIME         NULL,
        [AttemptCount]                   INT              NOT NULL CONSTRAINT [DF_OutreachMessage_AttemptCount] DEFAULT (0),
        [SendingStartedAtUtc]            DATETIME         NULL,
        [AcceptedAtUtc]                  DATETIME         NULL,

        -- Delivery record
        [MessageIdHeader]                NVARCHAR(255)    NULL,
        [SmtpResponseText]               NVARCHAR(500)    NULL,       -- last response, redacted; history in SendAttempt
        [LastDeliveryFailureRuleId]      INT              NULL,
        [LocalSendDate]                  DATE             NULL,       -- quota day in the sender timezone
        [HasQuotaReserved]               BIT              NOT NULL CONSTRAINT [DF_OutreachMessage_HasQuotaReserved] DEFAULT (0),

        -- Opt-out (random, URL-safe Base64 of 32 bytes; not signed, R20.2)
        [OptOutToken]                    VARCHAR(64)      NOT NULL,

        -- Activity link: makes the ProspectActivity write idempotent (R12.2, R12.6)
        [ProspectActivityId]             INT              NULL,

        -- Follow-up (sequence 2 only)
        [FollowUpReviewStateTypeId]            TINYINT          NULL,       -- 1 NotDue, 2 DueForReview, 3 ReviewApproved
        [FollowUpDueDate]                DATE             NULL,
        [FollowUpReviewedByUserId]       NVARCHAR(450)    NULL,
        [FollowUpReviewedAtUtc]          DATETIME         NULL,
        [FollowUpApprovalExpiresAtUtc]   DATETIME         NULL,

        -- Unknown reconciliation
        [UnknownResolutionTypeId]              TINYINT          NULL,       -- 1 ConfirmedSent, 2 ConfirmedNotSent
        [ResolvedByUserId]               NVARCHAR(450)    NULL,
        [ResolvedAtUtc]                  DATETIME         NULL,

        [UpdatedAtUtc]                   DATETIME         NULL,
        [CreatedAtUtc]                   DATETIME         NOT NULL CONSTRAINT [DF_OutreachMessage_CreatedAtUtc] DEFAULT (GETUTCDATE()),
        [RowVersion]                     ROWVERSION       NOT NULL,

        CONSTRAINT [PK_OutreachMessage] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_OutreachMessage_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [FK_OutreachMessage_ProspectCampaign] FOREIGN KEY ([ProspectCampaignId]) REFERENCES [sales].[ProspectCampaign]([Id]),
        CONSTRAINT [FK_OutreachMessage_Prospect] FOREIGN KEY ([ProspectId]) REFERENCES [sales].[Prospect]([Id]),
        CONSTRAINT [FK_OutreachMessage_SenderAccount] FOREIGN KEY ([SenderAccountId]) REFERENCES [outreach].[SenderAccount]([Id]),
        CONSTRAINT [FK_OutreachMessage_OutreachProfile] FOREIGN KEY ([OutreachProfileId]) REFERENCES [outreach].[OutreachProfile]([Id]),
        CONSTRAINT [FK_OutreachMessage_DeliveryFailureRule] FOREIGN KEY ([LastDeliveryFailureRuleId]) REFERENCES [outreach].[DeliveryFailureRule]([Id]),
        CONSTRAINT [FK_OutreachMessage_ProspectActivity] FOREIGN KEY ([ProspectActivityId]) REFERENCES [sales].[ProspectActivity]([Id]),
        CONSTRAINT [UQ_OutreachMessage_OptOutToken] UNIQUE ([OptOutToken]),
        CONSTRAINT [CK_OutreachMessage_MessageSequence] CHECK ([MessageSequence] IN (1, 2)),
        CONSTRAINT [CK_OutreachMessage_Status] CHECK ([OutreachMessageStatusTypeId] BETWEEN 1 AND 8),
        CONSTRAINT [CK_OutreachMessage_ApprovalKind] CHECK ([ApprovalKindTypeId] IS NULL OR [ApprovalKindTypeId] IN (1, 2)),
        CONSTRAINT [CK_OutreachMessage_FollowUpReviewState] CHECK ([FollowUpReviewStateTypeId] IS NULL OR [FollowUpReviewStateTypeId] BETWEEN 1 AND 3),
        CONSTRAINT [CK_OutreachMessage_UnknownResolution] CHECK ([UnknownResolutionTypeId] IS NULL OR [UnknownResolutionTypeId] IN (1, 2)),
        CONSTRAINT [CK_OutreachMessage_AttemptCount] CHECK ([AttemptCount] >= 0)
    );
    PRINT 'Created [outreach].[OutreachMessage].';
END
GO

-- Dispatch_Key (R13.6): one real message per business, campaign, prospect and sequence.
-- Dry-run rows are excluded so they never block the real message (R23.10).
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UX_OutreachMessage_DispatchKey'
      AND object_id = OBJECT_ID(N'[outreach].[OutreachMessage]')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UX_OutreachMessage_DispatchKey]
        ON [outreach].[OutreachMessage] ([BusinessId], [ProspectCampaignId], [ProspectId], [MessageSequence])
        WHERE [IsDryRun] = 0;
END
GO

-- Dispatcher pick per sender account.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_OutreachMessage_Sender_Status_NextAttempt'
      AND object_id = OBJECT_ID(N'[outreach].[OutreachMessage]')
)
BEGIN
    CREATE NONCLUSTERED INDEX [IX_OutreachMessage_Sender_Status_NextAttempt]
        ON [outreach].[OutreachMessage] ([SenderAccountId], [OutreachMessageStatusTypeId], [NextAttemptAtUtc]);
END
GO

-- Suppression cascades by address.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_OutreachMessage_Business_Recipient'
      AND object_id = OBJECT_ID(N'[outreach].[OutreachMessage]')
)
BEGIN
    CREATE NONCLUSTERED INDEX [IX_OutreachMessage_Business_Recipient]
        ON [outreach].[OutreachMessage] ([BusinessId], [RecipientAddress]);
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_OutreachMessage_Prospect'
      AND object_id = OBJECT_ID(N'[outreach].[OutreachMessage]')
)
BEGIN
    CREATE NONCLUSTERED INDEX [IX_OutreachMessage_Prospect]
        ON [outreach].[OutreachMessage] ([ProspectId]);
END
GO

-- Review queue and campaign lists.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_OutreachMessage_Campaign_Status'
      AND object_id = OBJECT_ID(N'[outreach].[OutreachMessage]')
)
BEGIN
    CREATE NONCLUSTERED INDEX [IX_OutreachMessage_Campaign_Status]
        ON [outreach].[OutreachMessage] ([ProspectCampaignId], [OutreachMessageStatusTypeId], [MessageSequence]);
END
GO

-- ---- 11. SendAttempt (R33.1, append-only) ---------------------------------------
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'SendAttempt'
)
BEGIN
    CREATE TABLE [outreach].[SendAttempt]
    (
        [Id]                      INT             IDENTITY(1,1) NOT NULL,
        [OutreachMessageId]       INT             NOT NULL,
        [AttemptNumber]           INT             NOT NULL,
        [AttemptedAtUtc]          DATETIME        NOT NULL,
        [SendStepTypeId]                    TINYINT         NOT NULL,   -- 1 Connect .. 6 Accepted
        [SmtpReplyCode]           INT             NULL,
        [EnhancedStatusCode]      VARCHAR(10)     NULL,
        [ResponseText]            NVARCHAR(500)   NULL,       -- redacted and truncated
        [DeliveryFailureRuleId]   INT             NULL,
        [IsUnclassified]          BIT             NOT NULL CONSTRAINT [DF_SendAttempt_IsUnclassified] DEFAULT (0),
        [SendDecisionTypeId]                TINYINT         NOT NULL,   -- 1 Accepted, 2 RetryScheduled, 3 Failed, 4 Unknown
        [CreatedAtUtc]            DATETIME        NOT NULL CONSTRAINT [DF_SendAttempt_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_SendAttempt] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_SendAttempt_OutreachMessage] FOREIGN KEY ([OutreachMessageId]) REFERENCES [outreach].[OutreachMessage]([Id]),
        CONSTRAINT [FK_SendAttempt_DeliveryFailureRule] FOREIGN KEY ([DeliveryFailureRuleId]) REFERENCES [outreach].[DeliveryFailureRule]([Id]),
        CONSTRAINT [UQ_SendAttempt_Message_Attempt] UNIQUE ([OutreachMessageId], [AttemptNumber]),
        CONSTRAINT [CK_SendAttempt_Step] CHECK ([SendStepTypeId] BETWEEN 1 AND 6),
        CONSTRAINT [CK_SendAttempt_Decision] CHECK ([SendDecisionTypeId] BETWEEN 1 AND 4),
        CONSTRAINT [CK_SendAttempt_AttemptNumber] CHECK ([AttemptNumber] >= 1)
    );
    PRINT 'Created [outreach].[SendAttempt].';
END
GO

-- ---- 12. SenderDailyQuota and CampaignDailyQuota (R14) --------------------------
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'SenderDailyQuota'
)
BEGIN
    CREATE TABLE [outreach].[SenderDailyQuota]
    (
        [Id]               INT       IDENTITY(1,1) NOT NULL,
        [SenderAccountId]  INT       NOT NULL,
        [LocalDate]        DATE      NOT NULL,   -- day in the sender timezone
        [UsedCount]        INT       NOT NULL CONSTRAINT [DF_SenderDailyQuota_UsedCount] DEFAULT (0),
        [UpdatedAtUtc]     DATETIME  NULL,
        [CreatedAtUtc]     DATETIME  NOT NULL CONSTRAINT [DF_SenderDailyQuota_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_SenderDailyQuota] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_SenderDailyQuota_SenderAccount] FOREIGN KEY ([SenderAccountId]) REFERENCES [outreach].[SenderAccount]([Id]),
        CONSTRAINT [UQ_SenderDailyQuota_Sender_Date] UNIQUE ([SenderAccountId], [LocalDate]),
        CONSTRAINT [CK_SenderDailyQuota_UsedCount] CHECK ([UsedCount] >= 0)
    );
    PRINT 'Created [outreach].[SenderDailyQuota].';
END
GO

IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'CampaignDailyQuota'
)
BEGIN
    CREATE TABLE [outreach].[CampaignDailyQuota]
    (
        [Id]                  INT       IDENTITY(1,1) NOT NULL,
        [ProspectCampaignId]  INT       NOT NULL,
        [LocalDate]           DATE      NOT NULL,
        [UsedCount]           INT       NOT NULL CONSTRAINT [DF_CampaignDailyQuota_UsedCount] DEFAULT (0),
        [UpdatedAtUtc]        DATETIME  NULL,
        [CreatedAtUtc]        DATETIME  NOT NULL CONSTRAINT [DF_CampaignDailyQuota_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_CampaignDailyQuota] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_CampaignDailyQuota_ProspectCampaign] FOREIGN KEY ([ProspectCampaignId]) REFERENCES [sales].[ProspectCampaign]([Id]),
        CONSTRAINT [UQ_CampaignDailyQuota_Campaign_Date] UNIQUE ([ProspectCampaignId], [LocalDate]),
        CONSTRAINT [CK_CampaignDailyQuota_UsedCount] CHECK ([UsedCount] >= 0)
    );
    PRINT 'Created [outreach].[CampaignDailyQuota].';
END
GO

-- ---- 13. OutcomeRecord (R22; review columns used by phase D) --------------------
-- The foreign key on InboundMessageId is added by migration 239 with [outreach].[InboundMessage].
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'OutcomeRecord'
)
BEGIN
    CREATE TABLE [outreach].[OutcomeRecord]
    (
        [Id]                      INT              IDENTITY(1,1) NOT NULL,
        [BusinessId]              INT              NOT NULL,
        [ProspectId]              INT              NOT NULL,
        [ProspectCampaignId]      INT              NOT NULL,
        [OutreachMessageId]       INT              NULL,
        [OutcomeTypeId]             TINYINT          NOT NULL,   -- 1..9, see OutcomeType enum
        [DeliveryFailureRuleId]   INT              NULL,       -- selected reason for a hard bounce (R33.16)
        [Note]                    NVARCHAR(2000)   NULL,
        [RecordedByUserId]        NVARCHAR(450)    NULL,       -- NULL when recorded by the Inbox_Reader
        [RecordedAtUtc]           DATETIME         NOT NULL CONSTRAINT [DF_OutcomeRecord_RecordedAtUtc] DEFAULT (GETUTCDATE()),
        [IsAutoRecorded]          BIT              NOT NULL CONSTRAINT [DF_OutcomeRecord_IsAutoRecorded] DEFAULT (0),
        [OutcomeReviewStatusTypeId]            TINYINT          NOT NULL CONSTRAINT [DF_OutcomeRecord_ReviewStatus] DEFAULT (0), -- 0 NotRequired, 1 Pending, 2 Confirmed, 3 Rejected
        [ReviewedByUserId]        NVARCHAR(450)    NULL,
        [ReviewedAtUtc]           DATETIME         NULL,
        [ReviewReason]            NVARCHAR(500)    NULL,
        [InboundMessageId]        INT              NULL,
        [LastReminderAtUtc]       DATETIME         NULL,
        [CreatedAtUtc]            DATETIME         NOT NULL CONSTRAINT [DF_OutcomeRecord_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_OutcomeRecord] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_OutcomeRecord_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [FK_OutcomeRecord_Prospect] FOREIGN KEY ([ProspectId]) REFERENCES [sales].[Prospect]([Id]),
        CONSTRAINT [FK_OutcomeRecord_ProspectCampaign] FOREIGN KEY ([ProspectCampaignId]) REFERENCES [sales].[ProspectCampaign]([Id]),
        CONSTRAINT [FK_OutcomeRecord_OutreachMessage] FOREIGN KEY ([OutreachMessageId]) REFERENCES [outreach].[OutreachMessage]([Id]),
        CONSTRAINT [FK_OutcomeRecord_DeliveryFailureRule] FOREIGN KEY ([DeliveryFailureRuleId]) REFERENCES [outreach].[DeliveryFailureRule]([Id]),
        CONSTRAINT [CK_OutcomeRecord_OutcomeType] CHECK ([OutcomeTypeId] BETWEEN 1 AND 9),
        CONSTRAINT [CK_OutcomeRecord_ReviewStatus] CHECK ([OutcomeReviewStatusTypeId] BETWEEN 0 AND 3)
    );

    CREATE NONCLUSTERED INDEX [IX_OutcomeRecord_Business_Campaign]
        ON [outreach].[OutcomeRecord] ([BusinessId], [ProspectCampaignId]);
    CREATE NONCLUSTERED INDEX [IX_OutcomeRecord_Prospect]
        ON [outreach].[OutcomeRecord] ([ProspectId]);
    CREATE NONCLUSTERED INDEX [IX_OutcomeRecord_Business_ReviewStatus]
        ON [outreach].[OutcomeRecord] ([BusinessId], [OutcomeReviewStatusTypeId]);

    PRINT 'Created [outreach].[OutcomeRecord].';
END
GO

-- ---- 14. Suppression (R21) ------------------------------------------------------
-- Address entries match the normalised address; domain entries match exactly that domain.
-- OutcomeRecordId is set when an outcome created the entry, so rejecting an automatic outcome
-- removes only its own entry (R34).
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'Suppression'
)
BEGIN
    CREATE TABLE [outreach].[Suppression]
    (
        [Id]               INT             IDENTITY(1,1) NOT NULL,
        [BusinessId]       INT             NOT NULL,
        [SuppressionKeyTypeId]          TINYINT         NOT NULL,   -- 1 Address, 2 Domain
        [KeyValue]         NVARCHAR(320)   NOT NULL,   -- normalised (trimmed, lower case)
        [Reason]           NVARCHAR(500)   NULL,
        [SuppressionSourceTypeId]           TINYINT         NOT NULL,   -- 1 OptOutPage, 2 Reply, 3 HardBounce, 4 Objection, 5 Manual
        [OutcomeRecordId]  INT             NULL,
        [CreatedByUserId]  NVARCHAR(450)   NULL,       -- NULL for the public opt-out page and the dispatcher
        [CreatedAtUtc]     DATETIME        NOT NULL CONSTRAINT [DF_Suppression_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_Suppression] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_Suppression_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [FK_Suppression_OutcomeRecord] FOREIGN KEY ([OutcomeRecordId]) REFERENCES [outreach].[OutcomeRecord]([Id]),
        CONSTRAINT [UQ_Suppression_Business_Key] UNIQUE ([BusinessId], [SuppressionKeyTypeId], [KeyValue]),
        CONSTRAINT [CK_Suppression_KeyType] CHECK ([SuppressionKeyTypeId] IN (1, 2)),
        CONSTRAINT [CK_Suppression_Source] CHECK ([SuppressionSourceTypeId] BETWEEN 1 AND 5)
    );
    PRINT 'Created [outreach].[Suppression].';
END
GO

-- ---- 15. AuditEntry (append-only) -----------------------------------------------
-- BusinessId is NULL for platform-wide changes (Delivery_Failure_Rules).
IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE TABLE_SCHEMA = 'outreach' AND TABLE_NAME = 'AuditEntry'
)
BEGIN
    CREATE TABLE [outreach].[AuditEntry]
    (
        [Id]              INT              IDENTITY(1,1) NOT NULL,
        [BusinessId]      INT              NULL,
        [EntityType]      NVARCHAR(50)     NOT NULL,
        [EntityId]        INT              NULL,
        [ActionType]      NVARCHAR(50)     NOT NULL,
        [ActedByUserId]   NVARCHAR(450)    NULL,
        [ContentHash]     VARCHAR(64)      NULL,
        [Detail]          NVARCHAR(2000)   NULL,       -- never secrets or message bodies
        [CreatedAtUtc]    DATETIME         NOT NULL CONSTRAINT [DF_AuditEntry_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_AuditEntry] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_AuditEntry_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id])
    );

    CREATE NONCLUSTERED INDEX [IX_AuditEntry_Business_Entity]
        ON [outreach].[AuditEntry] ([BusinessId], [EntityType], [EntityId]);

    PRINT 'Created [outreach].[AuditEntry].';
END
GO
