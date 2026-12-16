/*
    Migration: 237_SeedColdOutreachModuleAndAssistant
    Description: Cold Email Outreach pilot, phase A seed data.

      1. PlanFeature 'cold_outreach' on the Enterprise plan (pattern of Seed_PlanFeature_Sales.sql).
      2. AssistantType 8 'cold_outreach' (owner-facing, not customer-facing).
      3. For the pilot business only (3 Inventors Limited, found by name):
           - Business_Grant in [outreach].[BusinessEnhancedModule], IsEnabled = 0, terms not accepted
           - a disabled BusinessAssistantSetting row for the Cold Outreach assistant
           - the first Outreach_Profile (Chaplin Pro), privacy notice URL left empty
           - a Draft UK Compliance_Policy (none for US or FR; nothing is approved)
      4. The Delivery_Failure_Rules of Requirement 33 criterion 11 (platform-wide). A reason with
         several codes is stored as one row per code under the same reason name.

    Nothing here enables sending: the grant, the assistant and the policy all stay off until a
    Super_Admin acts in the Portal.

    Requires migration 235.
    This script is idempotent - safe to run multiple times.
*/

USE [Portal]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

-- ---- 1. PlanFeature (Enterprise) ------------------------------------------------
DECLARE @EnterprisePlanId INT;
SELECT @EnterprisePlanId = [Id] FROM [dbo].[Plan] WHERE [Slug] = 'enterprise';

IF @EnterprisePlanId IS NULL
    PRINT 'WARNING: Enterprise plan (slug ''enterprise'') not found. cold_outreach PlanFeature not seeded.';
ELSE IF NOT EXISTS (
    SELECT 1 FROM [dbo].[PlanFeature]
    WHERE [PlanId] = @EnterprisePlanId AND [ModuleName] = N'cold_outreach'
)
BEGIN
    INSERT INTO [dbo].[PlanFeature] ([PlanId], [ModuleName], [IsIncluded], [AccessLevel])
    VALUES (@EnterprisePlanId, N'cold_outreach', 1, N'full');
    PRINT 'Seeded PlanFeature cold_outreach for the Enterprise plan.';
END
GO

-- ---- 2. AssistantType -----------------------------------------------------------
-- Ids: 1..7 existing assistants, 8 = cold_outreach.
-- MERGE ... WHEN NOT MATCHED no-ops if Id 8 is already taken; the check below makes that visible.
MERGE [notification].[AssistantType] AS target
USING (VALUES
    (8, 'cold_outreach', 'Cold Outreach',
        'Sends approved, low-volume B2B outreach emails to researched prospects from your own mailbox.',
        'PortalUser', 0)
) AS source ([Id], [Key], [Name], [Description], [RecipientKind], [IsCustomerFacing])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED THEN
    INSERT ([Id], [Key], [Name], [Description], [RecipientKind], [IsCustomerFacing])
    VALUES (source.[Id], source.[Key], source.[Name], source.[Description], source.[RecipientKind], source.[IsCustomerFacing]);
GO

IF NOT EXISTS (SELECT 1 FROM [notification].[AssistantType] WHERE [Key] = 'cold_outreach')
    PRINT 'WARNING: AssistantType cold_outreach was not seeded. Id 8 is probably taken; reassign the Id and re-run.';
ELSE
    PRINT 'AssistantType cold_outreach present.';
GO

-- ---- 3. Pilot business data -----------------------------------------------------
-- One batch so the business id is resolved once. Change the name here if the business row is
-- named differently in this database.
DECLARE @PilotBusinessName NVARCHAR(200) = N'3 Inventors Limited';
DECLARE @BusinessId INT = (SELECT [Id] FROM [portal].[Business] WHERE [Name] = @PilotBusinessName);
DECLARE @AssistantTypeId INT = (SELECT [Id] FROM [notification].[AssistantType] WHERE [Key] = 'cold_outreach');

IF @BusinessId IS NULL
BEGIN
    PRINT 'WARNING: business ''' + @PilotBusinessName + ''' not found. No grant, assistant setting, profile or policy seeded.';
END
ELSE
BEGIN
    -- Business_Grant: disabled, terms not accepted (R1.9, R1.11).
    IF NOT EXISTS (
        SELECT 1 FROM [outreach].[BusinessEnhancedModule]
        WHERE [BusinessId] = @BusinessId AND [ModuleKey] = N'cold_outreach'
    )
    BEGIN
        INSERT INTO [outreach].[BusinessEnhancedModule]
            ([BusinessId], [ModuleKey], [IsEnabled], [IsPlatformSmtpAllowed], [GrantedByUserId], [GrantedAtUtc])
        VALUES
            (@BusinessId, N'cold_outreach', 0, 0, NULL, GETUTCDATE());
        PRINT 'Seeded Business_Grant cold_outreach (disabled) for the pilot business.';
    END

    -- Disabled assistant setting (R28.2). An existing row is left as it is.
    IF @AssistantTypeId IS NOT NULL
       AND NOT EXISTS (
           SELECT 1 FROM [notification].[BusinessAssistantSetting]
           WHERE [BusinessId] = @BusinessId AND [AssistantTypeId] = @AssistantTypeId
       )
    BEGIN
        INSERT INTO [notification].[BusinessAssistantSetting] ([BusinessId], [AssistantTypeId], [IsEnabled])
        VALUES (@BusinessId, @AssistantTypeId, 0);
        PRINT 'Seeded disabled Cold Outreach assistant setting for the pilot business.';
    END

    -- First Outreach_Profile (R4.3). Privacy notice URL, contact email and product URL stay empty
    -- until they are published, so the profile cannot be assigned to an activated campaign yet.
    IF NOT EXISTS (
        SELECT 1 FROM [outreach].[OutreachProfile]
        WHERE [BusinessId] = @BusinessId AND [ProfileName] = N'Chaplin Pro'
    )
    BEGIN
        INSERT INTO [outreach].[OutreachProfile]
            ([BusinessId], [ProfileName], [PlatformName], [LegalEntityName], [RegistrationJurisdiction],
             [RegisteredOfficeAddress], [PrivacyNoticeUrl], [ContactEmail], [ProductUrl], [OptOutWording], [OptOutBaseUrl])
        VALUES
            (@BusinessId, N'Chaplin Pro', N'Chaplin Pro', N'3 Inventors Limited', N'Republic of Cyprus',
             N'18 Michael Karaoli, 2108 Aglantzia, Nicosia, Cyprus', NULL, NULL, NULL,
             N'Confirm below and we will not send you any further emails about Chaplin Pro. We keep only the address needed to make sure you are not contacted again.',
             NULL);
        PRINT 'Seeded Outreach_Profile Chaplin Pro for the pilot business.';
    END

    -- Draft UK Compliance_Policy (R32.7). Never approved by seed.
    IF NOT EXISTS (
        SELECT 1 FROM [outreach].[CompliancePolicy]
        WHERE [BusinessId] = @BusinessId AND [MarketCode] = 'UK'
    )
    BEGIN
        INSERT INTO [outreach].[CompliancePolicy] ([BusinessId], [MarketCode], [VersionNumber], [CompliancePolicyStatusTypeId], [Note])
        VALUES (@BusinessId, 'UK', 1, 1,
                N'Seeded draft. Approve only after the legal opinion, the privacy notice and the legitimate interests assessment are complete.');
        PRINT 'Seeded Draft UK Compliance_Policy for the pilot business.';
    END
END
GO

-- ---- 4. Delivery_Failure_Rules (R33.11) -----------------------------------------
-- Class: 1 PermanentRecipient, 2 PermanentPolicy, 3 Temporary, 4 Authentication
-- Action: 0 None, 1 SuppressAddress, 2 PauseSender
-- A row is identified by reason name plus its match criteria, so a re-run inserts nothing and an
-- edited rule (retry, backoff, priority, active) is never overwritten.
DECLARE @Rules TABLE (
    [ReasonName]            NVARCHAR(100) NOT NULL,
    [EnhancedStatusCode]    VARCHAR(10)   NULL,
    [SmtpReplyCode]         INT           NULL,
    [ResponseTextPattern]   NVARCHAR(200) NULL,
    [DeliveryFailureClassTypeId]          TINYINT       NOT NULL,
    [RetryCount]            INT           NOT NULL,
    [InitialBackoffSeconds] INT           NOT NULL,
    [DeliveryFailureActionTypeId]                TINYINT       NOT NULL,
    [IsHardBounce]          BIT           NOT NULL,
    [Priority]              INT           NOT NULL
);

INSERT INTO @Rules VALUES
    -- Address does not exist
    (N'Address does not exist',      '5.1.1', NULL, NULL,                1, 0, 0,     1, 1, 100),
    (N'Address does not exist',      NULL,    550,  N'user unknown',     1, 0, 0,     1, 1, 100),
    (N'Address does not exist',      NULL,    550,  N'does not exist',   1, 0, 0,     1, 1, 100),
    (N'Address does not exist',      NULL,    550,  N'no such user',     1, 0, 0,     1, 1, 100),
    -- Bad destination domain
    (N'Bad destination domain',      '5.1.2', NULL, NULL,                1, 0, 0,     1, 1, 100),
    -- Mailbox disabled
    (N'Mailbox disabled',            '5.2.1', NULL, NULL,                1, 0, 0,     1, 1, 100),
    -- Mailbox full: one retry after 24 hours
    (N'Mailbox full',                '4.2.2', NULL, NULL,                3, 1, 86400, 0, 0, 100),
    (N'Mailbox full',                '5.2.2', NULL, NULL,                3, 1, 86400, 0, 0, 100),
    -- Temporary server problem: three retries, 15 minutes doubling
    (N'Temporary server problem',    NULL,    421,  NULL,                3, 3, 900,   0, 0, 50),
    (N'Temporary server problem',    NULL,    450,  NULL,                3, 3, 900,   0, 0, 50),
    (N'Temporary server problem',    NULL,    451,  NULL,                3, 3, 900,   0, 0, 50),
    (N'Temporary server problem',    NULL,    452,  NULL,                3, 3, 900,   0, 0, 50),
    -- Blocked or policy refusal: pause the sender
    (N'Blocked or policy refusal',   '5.7.1', NULL, NULL,                2, 0, 0,     2, 0, 100),
    (N'Blocked or policy refusal',   NULL,    554,  NULL,                2, 0, 0,     2, 0, 50),
    -- Authentication failed: pause the sender
    (N'Authentication failed',       NULL,    535,  NULL,                4, 0, 0,     2, 0, 100);

INSERT INTO [outreach].[DeliveryFailureRule]
    ([ReasonName], [EnhancedStatusCode], [SmtpReplyCode], [ResponseTextPattern], [DeliveryFailureClassTypeId],
     [RetryCount], [InitialBackoffSeconds], [DeliveryFailureActionTypeId], [IsHardBounce], [Priority], [IsActive])
SELECT
    Seed.[ReasonName], Seed.[EnhancedStatusCode], Seed.[SmtpReplyCode], Seed.[ResponseTextPattern], Seed.[DeliveryFailureClassTypeId],
    Seed.[RetryCount], Seed.[InitialBackoffSeconds], Seed.[DeliveryFailureActionTypeId], Seed.[IsHardBounce], Seed.[Priority], 1
FROM @Rules AS Seed
WHERE NOT EXISTS (
    SELECT 1 FROM [outreach].[DeliveryFailureRule]
    WHERE DeliveryFailureRule.[ReasonName] = Seed.[ReasonName]
      AND ISNULL(DeliveryFailureRule.[EnhancedStatusCode], '') = ISNULL(Seed.[EnhancedStatusCode], '')
      AND ISNULL(DeliveryFailureRule.[SmtpReplyCode], 0) = ISNULL(Seed.[SmtpReplyCode], 0)
      AND ISNULL(DeliveryFailureRule.[ResponseTextPattern], N'') = ISNULL(Seed.[ResponseTextPattern], N'')
);

PRINT 'Seeded Delivery_Failure_Rules: ' + CAST(@@ROWCOUNT AS NVARCHAR(10)) + ' new row(s).';
GO

-- ---- Verification ---------------------------------------------------------------
DECLARE @RuleCount INT = (SELECT COUNT(*) FROM [outreach].[DeliveryFailureRule]);
DECLARE @ApprovedPolicies INT = (SELECT COUNT(*) FROM [outreach].[CompliancePolicy] WHERE [CompliancePolicyStatusTypeId] = 2);
DECLARE @EnabledGrants INT = (SELECT COUNT(*) FROM [outreach].[BusinessEnhancedModule] WHERE [ModuleKey] = N'cold_outreach' AND [IsEnabled] = 1);

PRINT 'Verification: ' + CAST(@RuleCount AS NVARCHAR(10)) + ' delivery failure rule(s) (15 expected after the first run), '
    + CAST(@ApprovedPolicies AS NVARCHAR(10)) + ' approved compliance polic(ies) (0 expected on first deployment), '
    + CAST(@EnabledGrants AS NVARCHAR(10)) + ' enabled cold_outreach grant(s) (0 expected on first deployment).';
GO
