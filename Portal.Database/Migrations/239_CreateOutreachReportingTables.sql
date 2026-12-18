/*
    Migration: 239_CreateOutreachReportingTables
    Description: Phase B reporting of the cold email outreach module (R27, task 23.1):

                 1. [outreach].[CampaignNoteCategoryType]  static lookup: Objections, Reply patterns,
                                                           Onboarding friction, Support requests.
                 2. [outreach].[ProspectAttribution]       one row per prospect: trial registrations,
                                                           activated trials, paid subscriptions. NULL
                                                           means Unknown (R27.4); 0 means none.
                 3. [outreach].[CampaignNote]              what was learned from a campaign (R27.10).
                 4. [outreach].[EvaluationGroup]           campaigns of one market judged together
                                                           (R27.13, R27.14); name unique per business.
                 5. [outreach].[EvaluationGroupCampaign]   membership: included, or excluded with a
                                                           reason of 0 to 500 characters (R27.16 to R27.18).

                 Naming follows the schema convention: [Id] on reference tables, [<Table>Id] on
                 dependent columns, BIT columns prefixed Is, CreatedAtUtc on every table except the
                 static lookup. Membership changes are audited in [outreach].[AuditEntry] by the
                 service, not here.

    Requires migrations 235 to 238.
    This script is idempotent - safe to run multiple times.
*/

USE [Portal]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

-- ============================================================================
-- 1. [outreach].[CampaignNoteCategoryType] (static lookup, exempt from CreatedAtUtc)
-- ============================================================================

IF OBJECT_ID(N'[outreach].[CampaignNoteCategoryType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[CampaignNoteCategoryType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_CampaignNoteCategoryType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_CampaignNoteCategoryType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[CampaignNoteCategoryType].';
END
GO

MERGE [outreach].[CampaignNoteCategoryType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Objections'),
    (CAST(2 AS TINYINT), N'Reply patterns'),
    (CAST(3 AS TINYINT), N'Onboarding friction'),
    (CAST(4 AS TINYINT), N'Support requests')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

-- ============================================================================
-- 2. [outreach].[ProspectAttribution]
-- ============================================================================

IF OBJECT_ID(N'[outreach].[ProspectAttribution]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[ProspectAttribution]
    (
        [Id]                  INT             IDENTITY(1,1) NOT NULL,
        [BusinessId]          INT             NOT NULL,
        [ProspectId]          INT             NOT NULL,
        [TrialRegistrations]  INT             NULL,       -- NULL = Unknown (R27.4)
        [ActivatedTrials]     INT             NULL,
        [PaidSubscriptions]   INT             NULL,
        [Note]                NVARCHAR(1000)  NULL,
        [RecordedByUserId]    NVARCHAR(450)   NOT NULL,
        [RecordedAtUtc]       DATETIME        NOT NULL,
        [UpdatedAtUtc]        DATETIME        NULL,
        [CreatedAtUtc]        DATETIME        NOT NULL CONSTRAINT [DF_ProspectAttribution_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_ProspectAttribution] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_ProspectAttribution_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [FK_ProspectAttribution_Prospect] FOREIGN KEY ([ProspectId]) REFERENCES [sales].[Prospect]([Id]),
        CONSTRAINT [UQ_ProspectAttribution_Prospect] UNIQUE ([ProspectId]),
        -- R27.3: whole numbers from 0; the service names the invalid field.
        CONSTRAINT [CK_ProspectAttribution_TrialRegistrations] CHECK ([TrialRegistrations] IS NULL OR [TrialRegistrations] >= 0),
        CONSTRAINT [CK_ProspectAttribution_ActivatedTrials] CHECK ([ActivatedTrials] IS NULL OR [ActivatedTrials] >= 0),
        CONSTRAINT [CK_ProspectAttribution_PaidSubscriptions] CHECK ([PaidSubscriptions] IS NULL OR [PaidSubscriptions] >= 0)
    );
    PRINT 'Created [outreach].[ProspectAttribution].';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ProspectAttribution_Business' AND object_id = OBJECT_ID(N'[outreach].[ProspectAttribution]'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ProspectAttribution_Business]
        ON [outreach].[ProspectAttribution] ([BusinessId], [ProspectId]);
END
GO

-- ============================================================================
-- 3. [outreach].[CampaignNote]
-- ============================================================================

IF OBJECT_ID(N'[outreach].[CampaignNote]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[CampaignNote]
    (
        [Id]                          INT             IDENTITY(1,1) NOT NULL,
        [BusinessId]                  INT             NOT NULL,
        [ProspectCampaignId]          INT             NOT NULL,
        [CampaignNoteCategoryTypeId]  TINYINT         NOT NULL,
        [NoteText]                    NVARCHAR(4000)  NOT NULL,
        [CreatedByUserId]             NVARCHAR(450)   NOT NULL,
        [CreatedAtUtc]                DATETIME        NOT NULL CONSTRAINT [DF_CampaignNote_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_CampaignNote] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_CampaignNote_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        CONSTRAINT [FK_CampaignNote_ProspectCampaign] FOREIGN KEY ([ProspectCampaignId]) REFERENCES [sales].[ProspectCampaign]([Id]),
        CONSTRAINT [FK_CampaignNote_CampaignNoteCategoryType] FOREIGN KEY ([CampaignNoteCategoryTypeId]) REFERENCES [outreach].[CampaignNoteCategoryType]([Id]),
        -- R27.10: 1 to 4,000 characters.
        CONSTRAINT [CK_CampaignNote_NoteText] CHECK (LEN([NoteText]) >= 1)
    );
    PRINT 'Created [outreach].[CampaignNote].';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CampaignNote_Campaign' AND object_id = OBJECT_ID(N'[outreach].[CampaignNote]'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_CampaignNote_Campaign]
        ON [outreach].[CampaignNote] ([BusinessId], [ProspectCampaignId], [CreatedAtUtc] DESC);
END
GO

-- ============================================================================
-- 4. [outreach].[EvaluationGroup]
-- ============================================================================

IF OBJECT_ID(N'[outreach].[EvaluationGroup]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[EvaluationGroup]
    (
        [Id]                 INT             IDENTITY(1,1) NOT NULL,
        [BusinessId]         INT             NOT NULL,
        [Name]               NVARCHAR(100)   NOT NULL,
        [MarketCode]         CHAR(2)         NOT NULL,
        [RegionLabel]        NVARCHAR(100)   NULL,
        [CreatedByUserId]    NVARCHAR(450)   NOT NULL,
        [UpdatedByUserId]    NVARCHAR(450)   NULL,
        [UpdatedAtUtc]       DATETIME        NULL,
        [CreatedAtUtc]       DATETIME        NOT NULL CONSTRAINT [DF_EvaluationGroup_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_EvaluationGroup] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_EvaluationGroup_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business]([Id]),
        -- R27.14: the name is unique within the business.
        CONSTRAINT [UQ_EvaluationGroup_Business_Name] UNIQUE ([BusinessId], [Name]),
        CONSTRAINT [CK_EvaluationGroup_Name] CHECK (LEN([Name]) >= 1),
        CONSTRAINT [CK_EvaluationGroup_MarketCode] CHECK ([MarketCode] IN ('UK', 'US', 'FR'))
    );
    PRINT 'Created [outreach].[EvaluationGroup].';
END
GO

-- ============================================================================
-- 5. [outreach].[EvaluationGroupCampaign]
-- ============================================================================

IF OBJECT_ID(N'[outreach].[EvaluationGroupCampaign]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[EvaluationGroupCampaign]
    (
        [Id]                   INT             IDENTITY(1,1) NOT NULL,
        [EvaluationGroupId]    INT             NOT NULL,
        [ProspectCampaignId]   INT             NOT NULL,
        [IsIncluded]           BIT             NOT NULL,
        [ExclusionNote]        NVARCHAR(500)   NULL,      -- R27.18: 0 to 500 characters, excluded campaigns only
        [UpdatedByUserId]      NVARCHAR(450)   NOT NULL,
        [UpdatedAtUtc]         DATETIME        NOT NULL,
        [CreatedAtUtc]         DATETIME        NOT NULL CONSTRAINT [DF_EvaluationGroupCampaign_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_EvaluationGroupCampaign] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_EvaluationGroupCampaign_EvaluationGroup] FOREIGN KEY ([EvaluationGroupId]) REFERENCES [outreach].[EvaluationGroup]([Id]),
        CONSTRAINT [FK_EvaluationGroupCampaign_ProspectCampaign] FOREIGN KEY ([ProspectCampaignId]) REFERENCES [sales].[ProspectCampaign]([Id]),
        -- R27.16: a campaign can be in several groups, but once per group.
        CONSTRAINT [UQ_EvaluationGroupCampaign_Group_Campaign] UNIQUE ([EvaluationGroupId], [ProspectCampaignId]),
        CONSTRAINT [CK_EvaluationGroupCampaign_ExclusionNote] CHECK ([IsIncluded] = 0 OR [ExclusionNote] IS NULL)
    );
    PRINT 'Created [outreach].[EvaluationGroupCampaign].';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_EvaluationGroupCampaign_Campaign' AND object_id = OBJECT_ID(N'[outreach].[EvaluationGroupCampaign]'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_EvaluationGroupCampaign_Campaign]
        ON [outreach].[EvaluationGroupCampaign] ([ProspectCampaignId]);
END
GO

PRINT 'Migration 239 complete.';
GO
