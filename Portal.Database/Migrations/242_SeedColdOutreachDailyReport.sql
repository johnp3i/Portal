-- ============================================================
-- Migration 242: SeedColdOutreachDailyReport
-- Cold email outreach, task 16b, Requirement 37.
--
-- 1. AssistantType 9 'cold_outreach_daily_report': the owner-facing daily email about yesterday's
--    cold outreach. Configured per business in [notification].[BusinessAssistantSetting] like the
--    Daily Brief (send time, recipients, also send to the owner). The Portal shows and sends it only
--    for businesses with the cold email outreach grant.
-- 2. [notification].[BusinessAssistantSetting].[IsEmptyReportSkipped]: "Skip days with nothing to
--    report". Default 0 (always send). Read only by this assistant; the others ignore it.
--
-- Requires migrations 193, 194, 199 and 237. Run this before deploying the code that reads the
-- column: the setting repository selects it.
-- Idempotent: safe to run any number of times.
-- ============================================================

USE [Portal]
GO

-- ---- 1. AssistantType ----------------------------------------------------------------------
-- Ids: 1..7 existing assistants, 8 cold_outreach, 9 cold_outreach_daily_report.
MERGE [notification].[AssistantType] AS target
USING (VALUES
    (9, 'cold_outreach_daily_report', 'Cold Outreach Daily Report',
        'Emails you a short summary of yesterday''s cold email outreach every morning: sent, replies, opt-outs, bounces and what needs your attention.',
        'PortalUser', 0)
) AS source ([Id], [Key], [Name], [Description], [RecipientKind], [IsCustomerFacing])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED THEN
    INSERT ([Id], [Key], [Name], [Description], [RecipientKind], [IsCustomerFacing])
    VALUES (source.[Id], source.[Key], source.[Name], source.[Description], source.[RecipientKind], source.[IsCustomerFacing]);
GO

IF NOT EXISTS (SELECT 1 FROM [notification].[AssistantType] WHERE [Key] = 'cold_outreach_daily_report')
    PRINT 'WARNING: AssistantType cold_outreach_daily_report was not seeded. Id 9 is probably taken; reassign the Id and re-run.';
ELSE
    PRINT 'AssistantType cold_outreach_daily_report present.';
GO

-- ---- 2. IsEmptyReportSkipped ---------------------------------------------------------------
IF COL_LENGTH(N'[notification].[BusinessAssistantSetting]', N'IsEmptyReportSkipped') IS NULL
BEGIN
    ALTER TABLE [notification].[BusinessAssistantSetting]
        ADD [IsEmptyReportSkipped] BIT NOT NULL
            CONSTRAINT [DF_BusinessAssistantSetting_IsEmptyReportSkipped] DEFAULT (0);
    PRINT 'Added [notification].[BusinessAssistantSetting].[IsEmptyReportSkipped].';
END
ELSE
    PRINT '[notification].[BusinessAssistantSetting].[IsEmptyReportSkipped] already exists.';
GO
