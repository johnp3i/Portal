/*
    Migration: 244_CreateProspectAnonymisation
    Description: Phase C data protection (R26, task 25.0). Removal of a prospect means
                 anonymising it in place: what identifies the person is wiped and the anonymous
                 statistical rows stay, so every report figure is unchanged. This script records
                 which prospects were anonymised, why and by whom:

                 1. [outreach].[AnonymisationReasonType]  static lookup:
                      1 Retention (never contacted), 2 Retention (contacted),
                      3 Disqualified (research data cleared), 4 Erasure request.
                 2. [outreach].[ProspectAnonymisation]    one row per prospect.
                      IsIdentityRemoved = 1  the person is no longer identifiable (reasons 1, 2, 4).
                      IsIdentityRemoved = 0  only the research data was cleared (reason 3, R26.15);
                                             the row is upgraded when the prospect is later
                                             anonymised in full.
                      ActedByUserId is NULL when the daily retention job did it.

                 The retention switch (preview or enforced) is not a column: it is the live setting
                 "Outreach.RetentionEnforced" in [dbo].[PlatformConfig], off when missing.

                 Naming follows the schema convention: [Id] on reference tables, [<Table>Id] on
                 dependent columns, BIT columns prefixed Is, CreatedAtUtc on every table except the
                 static lookup.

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
-- 1. [outreach].[AnonymisationReasonType] (static lookup, exempt from CreatedAtUtc)
-- ============================================================================

IF OBJECT_ID(N'[outreach].[AnonymisationReasonType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[AnonymisationReasonType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(60)  NOT NULL,

        CONSTRAINT [PK_AnonymisationReasonType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_AnonymisationReasonType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[AnonymisationReasonType].';
END
GO

MERGE [outreach].[AnonymisationReasonType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Retention, never contacted'),
    (CAST(2 AS TINYINT), N'Retention, contacted'),
    (CAST(3 AS TINYINT), N'Disqualified, research data cleared'),
    (CAST(4 AS TINYINT), N'Erasure request')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

-- ============================================================================
-- 2. [outreach].[ProspectAnonymisation]
-- ============================================================================

IF OBJECT_ID(N'[outreach].[ProspectAnonymisation]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[ProspectAnonymisation] (
        [Id]                         INT            IDENTITY(1,1) NOT NULL,
        [BusinessId]                 INT            NOT NULL,
        [ProspectId]                 INT            NOT NULL,
        [AnonymisationReasonTypeId]  TINYINT        NOT NULL,
        [IsIdentityRemoved]          BIT            NOT NULL,
        [ActedByUserId]              NVARCHAR(450)  NULL,
        [UpdatedAtUtc]               DATETIME       NULL,
        [CreatedAtUtc]               DATETIME       NOT NULL CONSTRAINT [DF_ProspectAnonymisation_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_ProspectAnonymisation] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [FK_ProspectAnonymisation_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business] ([Id]),
        CONSTRAINT [FK_ProspectAnonymisation_Prospect] FOREIGN KEY ([ProspectId]) REFERENCES [sales].[Prospect] ([Id]),
        CONSTRAINT [FK_ProspectAnonymisation_AnonymisationReasonType] FOREIGN KEY ([AnonymisationReasonTypeId]) REFERENCES [outreach].[AnonymisationReasonType] ([Id]),
        CONSTRAINT [UQ_ProspectAnonymisation_Prospect] UNIQUE ([ProspectId])
    );
    PRINT 'Created [outreach].[ProspectAnonymisation].';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_ProspectAnonymisation_Business_IsIdentityRemoved'
               AND [object_id] = OBJECT_ID(N'[outreach].[ProspectAnonymisation]'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ProspectAnonymisation_Business_IsIdentityRemoved]
        ON [outreach].[ProspectAnonymisation] ([BusinessId], [IsIdentityRemoved]);
    PRINT 'Created [IX_ProspectAnonymisation_Business_IsIdentityRemoved].';
END
GO
