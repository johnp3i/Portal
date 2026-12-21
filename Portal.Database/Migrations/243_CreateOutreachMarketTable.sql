/*
    Migration: 243_CreateOutreachMarketTable
    Description: Replaces the hard-coded market list (UK, US, FR) of the cold email outreach module
                 with an editable reference table, so a market can be added, renamed, switched off
                 or re-ordered with a plain UPDATE/INSERT and no release.

                 1. [outreach].[Market]  Code (2 letters, unique), Name, IsActive, SortOrder.
                    Seeded with the United Kingdom, the United States, Australia and the 27 EU
                    member states. The code of the United Kingdom stays "UK" (not the ISO "GB"),
                    because existing data and policies already use it.
                 2. Drops the three CHECK (... IN ('UK','US','FR')) constraints and replaces each
                    with a foreign key to [outreach].[Market].[Code]:
                      [sales].[ProspectCampaign].[MarketCode]
                      [outreach].[CompliancePolicy].[MarketCode]
                      [outreach].[EvaluationGroup].[MarketCode]
                 3. Fills [sales].[ProspectCampaign].[MarketCode] from the old free-text [Market]
                    column when the text equals a market name or code (for example "Cyprus" -> CY),
                    only where no code is set yet. The free-text column itself is left in place.

                 Naming: the foreign keys point at the unique [Code] because the existing columns
                 already store the two-letter code, so no stored value changes.

                 To switch a market off:  UPDATE [outreach].[Market] SET [IsActive] = 0 WHERE [Code] = 'MT'
                 To add a market:         INSERT INTO [outreach].[Market] ([Code], [Name], [SortOrder]) VALUES ('NO', N'Norway', 100)
                 A market in use (a campaign, policy or group) cannot be deleted; switch it off instead.

    Requires migrations 235 to 239.
    This script is idempotent - safe to run multiple times.
*/

USE [Portal]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

-- ============================================================================
-- 1. [outreach].[Market]
-- ============================================================================

IF OBJECT_ID(N'[outreach].[Market]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[Market] (
        [Id]           INT            IDENTITY(1,1) NOT NULL,
        [Code]         CHAR(2)        NOT NULL,
        [Name]         NVARCHAR(100)  NOT NULL,
        [IsActive]     BIT            NOT NULL CONSTRAINT [DF_Market_IsActive] DEFAULT (1),
        [SortOrder]    INT            NOT NULL CONSTRAINT [DF_Market_SortOrder] DEFAULT (100),
        [CreatedAtUtc] DATETIME       NOT NULL CONSTRAINT [DF_Market_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_Market] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_Market_Code] UNIQUE ([Code]),
        CONSTRAINT [UQ_Market_Name] UNIQUE ([Name]),
        CONSTRAINT [CK_Market_Code] CHECK ([Code] = UPPER([Code]) AND [Code] NOT LIKE '%[^A-Z]%'),
        CONSTRAINT [CK_Market_Name] CHECK (LEN(LTRIM(RTRIM([Name]))) >= 1)
    );
    PRINT 'Created [outreach].[Market].';
END
GO

MERGE [outreach].[Market] AS target
USING (VALUES
    ('UK', N'United Kingdom',  10),
    ('US', N'United States',   20),
    ('AU', N'Australia',       30),
    ('AT', N'Austria',        100),
    ('BE', N'Belgium',        100),
    ('BG', N'Bulgaria',       100),
    ('HR', N'Croatia',        100),
    ('CY', N'Cyprus',         100),
    ('CZ', N'Czechia',        100),
    ('DK', N'Denmark',        100),
    ('EE', N'Estonia',        100),
    ('FI', N'Finland',        100),
    ('FR', N'France',         100),
    ('DE', N'Germany',        100),
    ('GR', N'Greece',         100),
    ('HU', N'Hungary',        100),
    ('IE', N'Ireland',        100),
    ('IT', N'Italy',          100),
    ('LV', N'Latvia',         100),
    ('LT', N'Lithuania',      100),
    ('LU', N'Luxembourg',     100),
    ('MT', N'Malta',          100),
    ('NL', N'Netherlands',    100),
    ('PL', N'Poland',         100),
    ('PT', N'Portugal',       100),
    ('RO', N'Romania',        100),
    ('SK', N'Slovakia',       100),
    ('SI', N'Slovenia',       100),
    ('ES', N'Spain',          100),
    ('SE', N'Sweden',         100)
) AS source ([Code], [Name], [SortOrder])
ON target.[Code] = source.[Code]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Code], [Name], [SortOrder]) VALUES (source.[Code], source.[Name], source.[SortOrder]);
GO

-- ============================================================================
-- 2. Replace the hard-coded CHECK constraints with foreign keys
-- ============================================================================

IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE [name] = N'CK_ProspectCampaign_MarketCode' AND [parent_object_id] = OBJECT_ID(N'[sales].[ProspectCampaign]'))
BEGIN
    ALTER TABLE [sales].[ProspectCampaign] DROP CONSTRAINT [CK_ProspectCampaign_MarketCode];
    PRINT 'Dropped [CK_ProspectCampaign_MarketCode].';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name] = N'FK_ProspectCampaign_Market')
BEGIN
    ALTER TABLE [sales].[ProspectCampaign] WITH CHECK
        ADD CONSTRAINT [FK_ProspectCampaign_Market] FOREIGN KEY ([MarketCode]) REFERENCES [outreach].[Market] ([Code]);
    PRINT 'Added [FK_ProspectCampaign_Market].';
END
GO

IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE [name] = N'CK_CompliancePolicy_MarketCode' AND [parent_object_id] = OBJECT_ID(N'[outreach].[CompliancePolicy]'))
BEGIN
    ALTER TABLE [outreach].[CompliancePolicy] DROP CONSTRAINT [CK_CompliancePolicy_MarketCode];
    PRINT 'Dropped [CK_CompliancePolicy_MarketCode].';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name] = N'FK_CompliancePolicy_Market')
BEGIN
    ALTER TABLE [outreach].[CompliancePolicy] WITH CHECK
        ADD CONSTRAINT [FK_CompliancePolicy_Market] FOREIGN KEY ([MarketCode]) REFERENCES [outreach].[Market] ([Code]);
    PRINT 'Added [FK_CompliancePolicy_Market].';
END
GO

IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE [name] = N'CK_EvaluationGroup_MarketCode' AND [parent_object_id] = OBJECT_ID(N'[outreach].[EvaluationGroup]'))
BEGIN
    ALTER TABLE [outreach].[EvaluationGroup] DROP CONSTRAINT [CK_EvaluationGroup_MarketCode];
    PRINT 'Dropped [CK_EvaluationGroup_MarketCode].';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name] = N'FK_EvaluationGroup_Market')
BEGIN
    ALTER TABLE [outreach].[EvaluationGroup] WITH CHECK
        ADD CONSTRAINT [FK_EvaluationGroup_Market] FOREIGN KEY ([MarketCode]) REFERENCES [outreach].[Market] ([Code]);
    PRINT 'Added [FK_EvaluationGroup_Market].';
END
GO

-- ============================================================================
-- 3. Fill the market code of existing campaigns from the free-text market
-- ============================================================================

UPDATE [sales].[ProspectCampaign]
SET [sales].[ProspectCampaign].[MarketCode] = [outreach].[Market].[Code]
FROM [sales].[ProspectCampaign]
INNER JOIN [outreach].[Market]
        ON LTRIM(RTRIM([sales].[ProspectCampaign].[Market])) = [outreach].[Market].[Name]
        OR LTRIM(RTRIM([sales].[ProspectCampaign].[Market])) = [outreach].[Market].[Code]
WHERE [sales].[ProspectCampaign].[MarketCode] IS NULL;
PRINT 'Filled [MarketCode] from the free-text market where it matched.';
GO
