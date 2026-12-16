/*
    Migration: 236_AlterProspectCampaignAndProspectForOutreach
    Description: Cold Email Outreach pilot, phase A. Extends the shared prospecting tables:

      [sales].[ProspectCampaign]
        OutreachChannelTypeId (1 Call, 2 Email; existing rows become Call), SenderAccountId,
        OutreachProfileId, MarketCode (UK/US/FR), RegionLabel, MaxFollowUps, IsDryRun,
        IsOutreachPaused, IsAutoApprove, ActivatedByUserId, ActivatedAtUtc.
        The existing free-text [Market] column is left untouched on purpose.

      [sales].[Prospect]
        NormalizedEmail (trimmed, lower-cased Email) with a non-unique index
        (BusinessId, NormalizedEmail), back-filled from Email. Application code keeps it in
        step with Email from now on.

    Requires migration 235 ([outreach].[SenderAccount], [outreach].[OutreachProfile]).
    This script is idempotent - safe to run multiple times.
*/

USE [Portal]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

-- ---- [sales].[ProspectCampaign] -------------------------------------------------
-- Named OutreachChannelTypeId (FK to [sales].[OutreachChannelType], added by migration 238).
-- A database created before 238 has the old name OutreachChannel; 238 renames it, so this
-- block must not add a second column in that case.
IF COL_LENGTH('sales.ProspectCampaign', 'OutreachChannelTypeId') IS NULL
   AND COL_LENGTH('sales.ProspectCampaign', 'OutreachChannel') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [OutreachChannelTypeId] TINYINT NOT NULL
            CONSTRAINT [DF_ProspectCampaign_OutreachChannel] DEFAULT (1)
            CONSTRAINT [CK_ProspectCampaign_OutreachChannel] CHECK ([OutreachChannelTypeId] IN (1, 2));
    PRINT 'Added [OutreachChannelTypeId] to [sales].[ProspectCampaign].';
END
GO

IF COL_LENGTH('sales.ProspectCampaign', 'SenderAccountId') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [SenderAccountId] INT NULL
            CONSTRAINT [FK_ProspectCampaign_SenderAccount] REFERENCES [outreach].[SenderAccount]([Id]);
    PRINT 'Added [SenderAccountId] to [sales].[ProspectCampaign].';
END
GO

IF COL_LENGTH('sales.ProspectCampaign', 'OutreachProfileId') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [OutreachProfileId] INT NULL
            CONSTRAINT [FK_ProspectCampaign_OutreachProfile] REFERENCES [outreach].[OutreachProfile]([Id]);
    PRINT 'Added [OutreachProfileId] to [sales].[ProspectCampaign].';
END
GO

IF COL_LENGTH('sales.ProspectCampaign', 'MarketCode') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [MarketCode] CHAR(2) NULL
            CONSTRAINT [CK_ProspectCampaign_MarketCode] CHECK ([MarketCode] IS NULL OR [MarketCode] IN ('UK', 'US', 'FR'));
    PRINT 'Added [MarketCode] to [sales].[ProspectCampaign].';
END
GO

IF COL_LENGTH('sales.ProspectCampaign', 'RegionLabel') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [RegionLabel] NVARCHAR(100) NULL;
    PRINT 'Added [RegionLabel] to [sales].[ProspectCampaign].';
END
GO

IF COL_LENGTH('sales.ProspectCampaign', 'MaxFollowUps') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [MaxFollowUps] TINYINT NOT NULL
            CONSTRAINT [DF_ProspectCampaign_MaxFollowUps] DEFAULT (1)
            CONSTRAINT [CK_ProspectCampaign_MaxFollowUps] CHECK ([MaxFollowUps] BETWEEN 0 AND 1);
    PRINT 'Added [MaxFollowUps] to [sales].[ProspectCampaign].';
END
GO

IF COL_LENGTH('sales.ProspectCampaign', 'IsDryRun') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [IsDryRun] BIT NOT NULL
            CONSTRAINT [DF_ProspectCampaign_IsDryRun] DEFAULT (0);
    PRINT 'Added [IsDryRun] to [sales].[ProspectCampaign].';
END
GO

IF COL_LENGTH('sales.ProspectCampaign', 'IsOutreachPaused') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [IsOutreachPaused] BIT NOT NULL
            CONSTRAINT [DF_ProspectCampaign_IsOutreachPaused] DEFAULT (0);
    PRINT 'Added [IsOutreachPaused] to [sales].[ProspectCampaign].';
END
GO

IF COL_LENGTH('sales.ProspectCampaign', 'IsAutoApprove') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [IsAutoApprove] BIT NOT NULL
            CONSTRAINT [DF_ProspectCampaign_IsAutoApprove] DEFAULT (0);
    PRINT 'Added [IsAutoApprove] to [sales].[ProspectCampaign].';
END
GO

IF COL_LENGTH('sales.ProspectCampaign', 'ActivatedByUserId') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [ActivatedByUserId] NVARCHAR(450) NULL;
    PRINT 'Added [ActivatedByUserId] to [sales].[ProspectCampaign].';
END
GO

IF COL_LENGTH('sales.ProspectCampaign', 'ActivatedAtUtc') IS NULL
BEGIN
    ALTER TABLE [sales].[ProspectCampaign]
        ADD [ActivatedAtUtc] DATETIME NULL;
    PRINT 'Added [ActivatedAtUtc] to [sales].[ProspectCampaign].';
END
GO

-- ---- [sales].[Prospect].[NormalizedEmail] ---------------------------------------
IF COL_LENGTH('sales.Prospect', 'NormalizedEmail') IS NULL
BEGIN
    ALTER TABLE [sales].[Prospect]
        ADD [NormalizedEmail] NVARCHAR(320) NULL;
    PRINT 'Added [NormalizedEmail] to [sales].[Prospect].';
END
GO

-- Back-fill only rows not yet normalised, so a re-run changes nothing.
UPDATE [sales].[Prospect]
SET [NormalizedEmail] = LOWER(LTRIM(RTRIM([Email])))
WHERE [NormalizedEmail] IS NULL
  AND [Email] IS NOT NULL
  AND LTRIM(RTRIM([Email])) <> N'';
PRINT 'Back-filled [sales].[Prospect].[NormalizedEmail]: ' + CAST(@@ROWCOUNT AS NVARCHAR(10)) + ' row(s).';
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_Prospect_Business_NormalizedEmail'
      AND object_id = OBJECT_ID(N'[sales].[Prospect]')
)
BEGIN
    CREATE NONCLUSTERED INDEX [IX_Prospect_Business_NormalizedEmail]
        ON [sales].[Prospect] ([BusinessId], [NormalizedEmail]);
END
GO
