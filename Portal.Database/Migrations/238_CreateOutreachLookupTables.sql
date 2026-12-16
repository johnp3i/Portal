/*
    Migration: 238_CreateOutreachLookupTables
    Description: Makes every coded column of the cold email outreach module discoverable in the
                 database, following the schema naming convention used by migration 228
                 (reference table exposes [Id]; dependent column is [<TableName>Id]):

                 1. Renames each coded column to <LookupTable>Id. Databases created before this
                    migration carry the old names (for example [Status], [OutreachChannel]);
                    databases created from the current 235 to 237 already have the new names, so
                    each rename runs only when the old column exists and the new one does not.
                 2. Creates one static reference table per code, seeded with the SAME ids the data
                    already uses (the values of the C# enums in OutreachEnums.cs), so the rename is
                    a pure 1:1 mapping with no data change.
                 3. Adds a foreign key from each coded column to its reference table.

                 The reference tables hold static seed data, so they are exempt from the mandatory
                 CreatedAtUtc audit column (schema-design steering exception), like [sales].[ActivityType].
                 [sales].[OutreachChannelType] sits beside [sales].[ActivityType]; the others are in [outreach].

    Requires migrations 235 to 237.
    This script is idempotent - safe to run multiple times.
*/

USE [Portal]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

-- ---- 0. Release the objects that block sp_rename on databases built before this migration ----
-- SQL Server refuses to rename a column referenced by a CHECK constraint or by an index filter
-- (Msg 15336 "participates in enforced dependencies"). Databases built from the earlier 235/236
-- carry such constraints on the old column names, so they are dropped here - only while the old
-- column still exists - and re-created with the new column names in section 19, using exactly
-- the definitions of the current 235/236. Databases built from the current scripts skip this.
DECLARE @Blockers TABLE ([TableName] NVARCHAR(256), [OldColumn] SYSNAME, [ObjectName] SYSNAME, [IsIndex] BIT);
INSERT INTO @Blockers ([TableName], [OldColumn], [ObjectName], [IsIndex]) VALUES
    (N'sales.ProspectCampaign',         N'OutreachChannel',     N'CK_ProspectCampaign_OutreachChannel',           0),
    (N'outreach.SenderAccount',         N'SecurityMode',        N'CK_SenderAccount_SecurityMode',                 0),
    (N'outreach.SenderAccount',         N'Status',              N'CK_SenderAccount_Status',                       0),
    (N'outreach.CompliancePolicy',      N'Status',              N'CK_CompliancePolicy_Status',                    0),
    (N'outreach.CompliancePolicy',      N'Status',              N'CK_CompliancePolicy_ApprovedHasApprover',       0),
    (N'outreach.CompliancePolicy',      N'Status',              N'UX_CompliancePolicy_Business_Market_Approved',  1),
    (N'outreach.DeliveryFailureRule',   N'FailureClass',        N'CK_DeliveryFailureRule_FailureClass',           0),
    (N'outreach.DeliveryFailureRule',   N'FailureClass',        N'CK_DeliveryFailureRule_PermanentNoRetry',       0),
    (N'outreach.DeliveryFailureRule',   N'Action',              N'CK_DeliveryFailureRule_Action',                 0),
    (N'outreach.ReadinessItem',         N'ItemKey',             N'CK_ReadinessItem_ItemKey',                      0),
    (N'outreach.ReadinessItem',         N'ItemKey',             N'CK_ReadinessItem_Scope',                        0),
    (N'outreach.OutreachMessage',       N'Status',              N'CK_OutreachMessage_Status',                     0),
    (N'outreach.OutreachMessage',       N'ApprovalKind',        N'CK_OutreachMessage_ApprovalKind',               0),
    (N'outreach.OutreachMessage',       N'FollowUpReviewState', N'CK_OutreachMessage_FollowUpReviewState',        0),
    (N'outreach.OutreachMessage',       N'UnknownResolution',   N'CK_OutreachMessage_UnknownResolution',          0),
    (N'outreach.SendAttempt',           N'Step',                N'CK_SendAttempt_Step',                           0),
    (N'outreach.SendAttempt',           N'Decision',            N'CK_SendAttempt_Decision',                       0),
    (N'outreach.OutcomeRecord',         N'OutcomeType',         N'CK_OutcomeRecord_OutcomeType',                  0),
    (N'outreach.OutcomeRecord',         N'ReviewStatus',        N'CK_OutcomeRecord_ReviewStatus',                 0),
    (N'outreach.Suppression',           N'KeyType',             N'CK_Suppression_KeyType',                        0),
    (N'outreach.Suppression',           N'Source',              N'CK_Suppression_Source',                         0);

DECLARE @TableName NVARCHAR(256), @ObjectName SYSNAME, @IsIndex BIT, @Sql NVARCHAR(MAX);
DECLARE BlockerCursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT [TableName], [ObjectName], [IsIndex] FROM @Blockers
    WHERE COL_LENGTH([TableName], [OldColumn]) IS NOT NULL;
OPEN BlockerCursor;
FETCH NEXT FROM BlockerCursor INTO @TableName, @ObjectName, @IsIndex;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @Sql = NULL;
    IF @IsIndex = 1 AND EXISTS (SELECT 1 FROM sys.indexes WHERE name = @ObjectName AND object_id = OBJECT_ID(@TableName))
        SET @Sql = N'DROP INDEX ' + QUOTENAME(@ObjectName) + N' ON ' + QUOTENAME(PARSENAME(@TableName, 2)) + N'.' + QUOTENAME(PARSENAME(@TableName, 1)) + N';';
    IF @IsIndex = 0 AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = @ObjectName AND parent_object_id = OBJECT_ID(@TableName))
        SET @Sql = N'ALTER TABLE ' + QUOTENAME(PARSENAME(@TableName, 2)) + N'.' + QUOTENAME(PARSENAME(@TableName, 1)) + N' DROP CONSTRAINT ' + QUOTENAME(@ObjectName) + N';';
    IF @Sql IS NOT NULL
    BEGIN
        EXEC sp_executesql @Sql;
        PRINT 'Dropped ' + @ObjectName + ' (re-created on the new column name in section 19).';
    END
    FETCH NEXT FROM BlockerCursor INTO @TableName, @ObjectName, @IsIndex;
END
CLOSE BlockerCursor;
DEALLOCATE BlockerCursor;
GO

-- ---- 1. [sales].[OutreachChannelType]  ->  [sales].[ProspectCampaign].[OutreachChannelTypeId] -----------------------------------
IF COL_LENGTH('sales.ProspectCampaign', 'OutreachChannel') IS NOT NULL AND COL_LENGTH('sales.ProspectCampaign', 'OutreachChannelTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[sales].[ProspectCampaign].[OutreachChannel]', N'OutreachChannelTypeId', N'COLUMN';
    PRINT 'Renamed [sales].[ProspectCampaign].[OutreachChannel] to [OutreachChannelTypeId].';
END
GO

IF OBJECT_ID(N'[sales].[OutreachChannelType]', N'U') IS NULL
BEGIN
    CREATE TABLE [sales].[OutreachChannelType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_OutreachChannelType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_OutreachChannelType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [sales].[OutreachChannelType].';
END
GO

MERGE [sales].[OutreachChannelType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Call'),
    (CAST(2 AS TINYINT), N'Email')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_ProspectCampaign_OutreachChannelType' AND parent_object_id = OBJECT_ID(N'[sales].[ProspectCampaign]'))
BEGIN
    ALTER TABLE [sales].[ProspectCampaign] WITH CHECK
        ADD CONSTRAINT [FK_ProspectCampaign_OutreachChannelType] FOREIGN KEY ([OutreachChannelTypeId]) REFERENCES [sales].[OutreachChannelType] ([Id]);
    PRINT 'Added [FK_ProspectCampaign_OutreachChannelType].';
END
GO

-- ---- 2. [outreach].[OutreachMessageStatusType]  ->  [outreach].[OutreachMessage].[OutreachMessageStatusTypeId] -----------------------------------
IF COL_LENGTH('outreach.OutreachMessage', 'Status') IS NOT NULL AND COL_LENGTH('outreach.OutreachMessage', 'OutreachMessageStatusTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[OutreachMessage].[Status]', N'OutreachMessageStatusTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[OutreachMessage].[Status] to [OutreachMessageStatusTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[OutreachMessageStatusType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[OutreachMessageStatusType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_OutreachMessageStatusType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_OutreachMessageStatusType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[OutreachMessageStatusType].';
END
GO

MERGE [outreach].[OutreachMessageStatusType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Draft'),
    (CAST(2 AS TINYINT), N'Approved'),
    (CAST(3 AS TINYINT), N'Queued'),
    (CAST(4 AS TINYINT), N'Sending'),
    (CAST(5 AS TINYINT), N'Accepted'),
    (CAST(6 AS TINYINT), N'Failed'),
    (CAST(7 AS TINYINT), N'Unknown'),
    (CAST(8 AS TINYINT), N'Cancelled')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_OutreachMessage_OutreachMessageStatusType' AND parent_object_id = OBJECT_ID(N'[outreach].[OutreachMessage]'))
BEGIN
    ALTER TABLE [outreach].[OutreachMessage] WITH CHECK
        ADD CONSTRAINT [FK_OutreachMessage_OutreachMessageStatusType] FOREIGN KEY ([OutreachMessageStatusTypeId]) REFERENCES [outreach].[OutreachMessageStatusType] ([Id]);
    PRINT 'Added [FK_OutreachMessage_OutreachMessageStatusType].';
END
GO

-- ---- 3. [outreach].[ApprovalKindType]  ->  [outreach].[OutreachMessage].[ApprovalKindTypeId] -----------------------------------
IF COL_LENGTH('outreach.OutreachMessage', 'ApprovalKind') IS NOT NULL AND COL_LENGTH('outreach.OutreachMessage', 'ApprovalKindTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[OutreachMessage].[ApprovalKind]', N'ApprovalKindTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[OutreachMessage].[ApprovalKind] to [ApprovalKindTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[ApprovalKindType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[ApprovalKindType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_ApprovalKindType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_ApprovalKindType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[ApprovalKindType].';
END
GO

MERGE [outreach].[ApprovalKindType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Manual'),
    (CAST(2 AS TINYINT), N'Auto')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_OutreachMessage_ApprovalKindType' AND parent_object_id = OBJECT_ID(N'[outreach].[OutreachMessage]'))
BEGIN
    ALTER TABLE [outreach].[OutreachMessage] WITH CHECK
        ADD CONSTRAINT [FK_OutreachMessage_ApprovalKindType] FOREIGN KEY ([ApprovalKindTypeId]) REFERENCES [outreach].[ApprovalKindType] ([Id]);
    PRINT 'Added [FK_OutreachMessage_ApprovalKindType].';
END
GO

-- ---- 4. [outreach].[FollowUpReviewStateType]  ->  [outreach].[OutreachMessage].[FollowUpReviewStateTypeId] -----------------------------------
IF COL_LENGTH('outreach.OutreachMessage', 'FollowUpReviewState') IS NOT NULL AND COL_LENGTH('outreach.OutreachMessage', 'FollowUpReviewStateTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[OutreachMessage].[FollowUpReviewState]', N'FollowUpReviewStateTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[OutreachMessage].[FollowUpReviewState] to [FollowUpReviewStateTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[FollowUpReviewStateType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[FollowUpReviewStateType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_FollowUpReviewStateType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_FollowUpReviewStateType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[FollowUpReviewStateType].';
END
GO

MERGE [outreach].[FollowUpReviewStateType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Not due'),
    (CAST(2 AS TINYINT), N'Due for review'),
    (CAST(3 AS TINYINT), N'Review approved')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_OutreachMessage_FollowUpReviewStateType' AND parent_object_id = OBJECT_ID(N'[outreach].[OutreachMessage]'))
BEGIN
    ALTER TABLE [outreach].[OutreachMessage] WITH CHECK
        ADD CONSTRAINT [FK_OutreachMessage_FollowUpReviewStateType] FOREIGN KEY ([FollowUpReviewStateTypeId]) REFERENCES [outreach].[FollowUpReviewStateType] ([Id]);
    PRINT 'Added [FK_OutreachMessage_FollowUpReviewStateType].';
END
GO

-- ---- 5. [outreach].[UnknownResolutionType]  ->  [outreach].[OutreachMessage].[UnknownResolutionTypeId] -----------------------------------
IF COL_LENGTH('outreach.OutreachMessage', 'UnknownResolution') IS NOT NULL AND COL_LENGTH('outreach.OutreachMessage', 'UnknownResolutionTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[OutreachMessage].[UnknownResolution]', N'UnknownResolutionTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[OutreachMessage].[UnknownResolution] to [UnknownResolutionTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[UnknownResolutionType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[UnknownResolutionType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_UnknownResolutionType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_UnknownResolutionType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[UnknownResolutionType].';
END
GO

MERGE [outreach].[UnknownResolutionType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Confirmed sent'),
    (CAST(2 AS TINYINT), N'Confirmed not sent')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_OutreachMessage_UnknownResolutionType' AND parent_object_id = OBJECT_ID(N'[outreach].[OutreachMessage]'))
BEGIN
    ALTER TABLE [outreach].[OutreachMessage] WITH CHECK
        ADD CONSTRAINT [FK_OutreachMessage_UnknownResolutionType] FOREIGN KEY ([UnknownResolutionTypeId]) REFERENCES [outreach].[UnknownResolutionType] ([Id]);
    PRINT 'Added [FK_OutreachMessage_UnknownResolutionType].';
END
GO

-- ---- 6. [outreach].[SenderAccountStatusType]  ->  [outreach].[SenderAccount].[SenderAccountStatusTypeId] -----------------------------------
IF COL_LENGTH('outreach.SenderAccount', 'Status') IS NOT NULL AND COL_LENGTH('outreach.SenderAccount', 'SenderAccountStatusTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[SenderAccount].[Status]', N'SenderAccountStatusTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[SenderAccount].[Status] to [SenderAccountStatusTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[SenderAccountStatusType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[SenderAccountStatusType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_SenderAccountStatusType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_SenderAccountStatusType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[SenderAccountStatusType].';
END
GO

MERGE [outreach].[SenderAccountStatusType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Pending approval'),
    (CAST(2 AS TINYINT), N'Active'),
    (CAST(3 AS TINYINT), N'Paused'),
    (CAST(4 AS TINYINT), N'Failing')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_SenderAccount_SenderAccountStatusType' AND parent_object_id = OBJECT_ID(N'[outreach].[SenderAccount]'))
BEGIN
    ALTER TABLE [outreach].[SenderAccount] WITH CHECK
        ADD CONSTRAINT [FK_SenderAccount_SenderAccountStatusType] FOREIGN KEY ([SenderAccountStatusTypeId]) REFERENCES [outreach].[SenderAccountStatusType] ([Id]);
    PRINT 'Added [FK_SenderAccount_SenderAccountStatusType].';
END
GO

-- ---- 7. [outreach].[SmtpSecurityModeType]  ->  [outreach].[SenderAccount].[SmtpSecurityModeTypeId] -----------------------------------
IF COL_LENGTH('outreach.SenderAccount', 'SecurityMode') IS NOT NULL AND COL_LENGTH('outreach.SenderAccount', 'SmtpSecurityModeTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[SenderAccount].[SecurityMode]', N'SmtpSecurityModeTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[SenderAccount].[SecurityMode] to [SmtpSecurityModeTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[SmtpSecurityModeType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[SmtpSecurityModeType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_SmtpSecurityModeType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_SmtpSecurityModeType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[SmtpSecurityModeType].';
END
GO

MERGE [outreach].[SmtpSecurityModeType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'SSL on connect'),
    (CAST(2 AS TINYINT), N'STARTTLS')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_SenderAccount_SmtpSecurityModeType' AND parent_object_id = OBJECT_ID(N'[outreach].[SenderAccount]'))
BEGIN
    ALTER TABLE [outreach].[SenderAccount] WITH CHECK
        ADD CONSTRAINT [FK_SenderAccount_SmtpSecurityModeType] FOREIGN KEY ([SmtpSecurityModeTypeId]) REFERENCES [outreach].[SmtpSecurityModeType] ([Id]);
    PRINT 'Added [FK_SenderAccount_SmtpSecurityModeType].';
END
GO

-- ---- 8. [outreach].[CompliancePolicyStatusType]  ->  [outreach].[CompliancePolicy].[CompliancePolicyStatusTypeId] -----------------------------------
IF COL_LENGTH('outreach.CompliancePolicy', 'Status') IS NOT NULL AND COL_LENGTH('outreach.CompliancePolicy', 'CompliancePolicyStatusTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[CompliancePolicy].[Status]', N'CompliancePolicyStatusTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[CompliancePolicy].[Status] to [CompliancePolicyStatusTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[CompliancePolicyStatusType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[CompliancePolicyStatusType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_CompliancePolicyStatusType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_CompliancePolicyStatusType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[CompliancePolicyStatusType].';
END
GO

MERGE [outreach].[CompliancePolicyStatusType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Draft'),
    (CAST(2 AS TINYINT), N'Approved'),
    (CAST(3 AS TINYINT), N'Suspended'),
    (CAST(4 AS TINYINT), N'Superseded')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_CompliancePolicy_CompliancePolicyStatusType' AND parent_object_id = OBJECT_ID(N'[outreach].[CompliancePolicy]'))
BEGIN
    ALTER TABLE [outreach].[CompliancePolicy] WITH CHECK
        ADD CONSTRAINT [FK_CompliancePolicy_CompliancePolicyStatusType] FOREIGN KEY ([CompliancePolicyStatusTypeId]) REFERENCES [outreach].[CompliancePolicyStatusType] ([Id]);
    PRINT 'Added [FK_CompliancePolicy_CompliancePolicyStatusType].';
END
GO

-- ---- 9. [outreach].[DeliveryFailureClassType]  ->  [outreach].[DeliveryFailureRule].[DeliveryFailureClassTypeId] -----------------------------------
IF COL_LENGTH('outreach.DeliveryFailureRule', 'FailureClass') IS NOT NULL AND COL_LENGTH('outreach.DeliveryFailureRule', 'DeliveryFailureClassTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[DeliveryFailureRule].[FailureClass]', N'DeliveryFailureClassTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[DeliveryFailureRule].[FailureClass] to [DeliveryFailureClassTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[DeliveryFailureClassType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[DeliveryFailureClassType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_DeliveryFailureClassType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_DeliveryFailureClassType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[DeliveryFailureClassType].';
END
GO

MERGE [outreach].[DeliveryFailureClassType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Permanent recipient'),
    (CAST(2 AS TINYINT), N'Permanent policy'),
    (CAST(3 AS TINYINT), N'Temporary'),
    (CAST(4 AS TINYINT), N'Authentication')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_DeliveryFailureRule_DeliveryFailureClassType' AND parent_object_id = OBJECT_ID(N'[outreach].[DeliveryFailureRule]'))
BEGIN
    ALTER TABLE [outreach].[DeliveryFailureRule] WITH CHECK
        ADD CONSTRAINT [FK_DeliveryFailureRule_DeliveryFailureClassType] FOREIGN KEY ([DeliveryFailureClassTypeId]) REFERENCES [outreach].[DeliveryFailureClassType] ([Id]);
    PRINT 'Added [FK_DeliveryFailureRule_DeliveryFailureClassType].';
END
GO

-- ---- 10. [outreach].[DeliveryFailureActionType]  ->  [outreach].[DeliveryFailureRule].[DeliveryFailureActionTypeId] -----------------------------------
IF COL_LENGTH('outreach.DeliveryFailureRule', 'Action') IS NOT NULL AND COL_LENGTH('outreach.DeliveryFailureRule', 'DeliveryFailureActionTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[DeliveryFailureRule].[Action]', N'DeliveryFailureActionTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[DeliveryFailureRule].[Action] to [DeliveryFailureActionTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[DeliveryFailureActionType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[DeliveryFailureActionType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_DeliveryFailureActionType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_DeliveryFailureActionType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[DeliveryFailureActionType].';
END
GO

MERGE [outreach].[DeliveryFailureActionType] AS target
USING (VALUES
    (CAST(0 AS TINYINT), N'None'),
    (CAST(1 AS TINYINT), N'Suppress address'),
    (CAST(2 AS TINYINT), N'Pause sender')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_DeliveryFailureRule_DeliveryFailureActionType' AND parent_object_id = OBJECT_ID(N'[outreach].[DeliveryFailureRule]'))
BEGIN
    ALTER TABLE [outreach].[DeliveryFailureRule] WITH CHECK
        ADD CONSTRAINT [FK_DeliveryFailureRule_DeliveryFailureActionType] FOREIGN KEY ([DeliveryFailureActionTypeId]) REFERENCES [outreach].[DeliveryFailureActionType] ([Id]);
    PRINT 'Added [FK_DeliveryFailureRule_DeliveryFailureActionType].';
END
GO

-- ---- 11. [outreach].[SendStepType]  ->  [outreach].[SendAttempt].[SendStepTypeId] -----------------------------------
IF COL_LENGTH('outreach.SendAttempt', 'Step') IS NOT NULL AND COL_LENGTH('outreach.SendAttempt', 'SendStepTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[SendAttempt].[Step]', N'SendStepTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[SendAttempt].[Step] to [SendStepTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[SendStepType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[SendStepType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_SendStepType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_SendStepType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[SendStepType].';
END
GO

MERGE [outreach].[SendStepType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Connect'),
    (CAST(2 AS TINYINT), N'Authenticate'),
    (CAST(3 AS TINYINT), N'Sender'),
    (CAST(4 AS TINYINT), N'Recipient'),
    (CAST(5 AS TINYINT), N'Data'),
    (CAST(6 AS TINYINT), N'Accepted')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_SendAttempt_SendStepType' AND parent_object_id = OBJECT_ID(N'[outreach].[SendAttempt]'))
BEGIN
    ALTER TABLE [outreach].[SendAttempt] WITH CHECK
        ADD CONSTRAINT [FK_SendAttempt_SendStepType] FOREIGN KEY ([SendStepTypeId]) REFERENCES [outreach].[SendStepType] ([Id]);
    PRINT 'Added [FK_SendAttempt_SendStepType].';
END
GO

-- ---- 12. [outreach].[SendDecisionType]  ->  [outreach].[SendAttempt].[SendDecisionTypeId] -----------------------------------
IF COL_LENGTH('outreach.SendAttempt', 'Decision') IS NOT NULL AND COL_LENGTH('outreach.SendAttempt', 'SendDecisionTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[SendAttempt].[Decision]', N'SendDecisionTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[SendAttempt].[Decision] to [SendDecisionTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[SendDecisionType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[SendDecisionType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_SendDecisionType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_SendDecisionType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[SendDecisionType].';
END
GO

MERGE [outreach].[SendDecisionType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Accepted'),
    (CAST(2 AS TINYINT), N'Retry scheduled'),
    (CAST(3 AS TINYINT), N'Failed'),
    (CAST(4 AS TINYINT), N'Unknown')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_SendAttempt_SendDecisionType' AND parent_object_id = OBJECT_ID(N'[outreach].[SendAttempt]'))
BEGIN
    ALTER TABLE [outreach].[SendAttempt] WITH CHECK
        ADD CONSTRAINT [FK_SendAttempt_SendDecisionType] FOREIGN KEY ([SendDecisionTypeId]) REFERENCES [outreach].[SendDecisionType] ([Id]);
    PRINT 'Added [FK_SendAttempt_SendDecisionType].';
END
GO

-- ---- 13. [outreach].[SuppressionKeyType]  ->  [outreach].[Suppression].[SuppressionKeyTypeId] -----------------------------------
IF COL_LENGTH('outreach.Suppression', 'KeyType') IS NOT NULL AND COL_LENGTH('outreach.Suppression', 'SuppressionKeyTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[Suppression].[KeyType]', N'SuppressionKeyTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[Suppression].[KeyType] to [SuppressionKeyTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[SuppressionKeyType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[SuppressionKeyType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_SuppressionKeyType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_SuppressionKeyType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[SuppressionKeyType].';
END
GO

MERGE [outreach].[SuppressionKeyType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Address'),
    (CAST(2 AS TINYINT), N'Domain')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_Suppression_SuppressionKeyType' AND parent_object_id = OBJECT_ID(N'[outreach].[Suppression]'))
BEGIN
    ALTER TABLE [outreach].[Suppression] WITH CHECK
        ADD CONSTRAINT [FK_Suppression_SuppressionKeyType] FOREIGN KEY ([SuppressionKeyTypeId]) REFERENCES [outreach].[SuppressionKeyType] ([Id]);
    PRINT 'Added [FK_Suppression_SuppressionKeyType].';
END
GO

-- ---- 14. [outreach].[SuppressionSourceType]  ->  [outreach].[Suppression].[SuppressionSourceTypeId] -----------------------------------
IF COL_LENGTH('outreach.Suppression', 'Source') IS NOT NULL AND COL_LENGTH('outreach.Suppression', 'SuppressionSourceTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[Suppression].[Source]', N'SuppressionSourceTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[Suppression].[Source] to [SuppressionSourceTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[SuppressionSourceType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[SuppressionSourceType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_SuppressionSourceType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_SuppressionSourceType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[SuppressionSourceType].';
END
GO

MERGE [outreach].[SuppressionSourceType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Opt-out page'),
    (CAST(2 AS TINYINT), N'Reply'),
    (CAST(3 AS TINYINT), N'Hard bounce'),
    (CAST(4 AS TINYINT), N'Objection'),
    (CAST(5 AS TINYINT), N'Manual')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_Suppression_SuppressionSourceType' AND parent_object_id = OBJECT_ID(N'[outreach].[Suppression]'))
BEGIN
    ALTER TABLE [outreach].[Suppression] WITH CHECK
        ADD CONSTRAINT [FK_Suppression_SuppressionSourceType] FOREIGN KEY ([SuppressionSourceTypeId]) REFERENCES [outreach].[SuppressionSourceType] ([Id]);
    PRINT 'Added [FK_Suppression_SuppressionSourceType].';
END
GO

-- ---- 15. [outreach].[OutcomeType]  ->  [outreach].[OutcomeRecord].[OutcomeTypeId] -----------------------------------
IF COL_LENGTH('outreach.OutcomeRecord', 'OutcomeType') IS NOT NULL AND COL_LENGTH('outreach.OutcomeRecord', 'OutcomeTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[OutcomeRecord].[OutcomeType]', N'OutcomeTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[OutcomeRecord].[OutcomeType] to [OutcomeTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[OutcomeType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[OutcomeType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_OutcomeType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_OutcomeType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[OutcomeType].';
END
GO

MERGE [outreach].[OutcomeType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Positive reply'),
    (CAST(2 AS TINYINT), N'Question'),
    (CAST(3 AS TINYINT), N'Neutral reply'),
    (CAST(4 AS TINYINT), N'Negative reply'),
    (CAST(5 AS TINYINT), N'Opt-out'),
    (CAST(6 AS TINYINT), N'Hard bounce'),
    (CAST(7 AS TINYINT), N'Temporary delivery failure'),
    (CAST(8 AS TINYINT), N'Out of office'),
    (CAST(9 AS TINYINT), N'No response observed')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_OutcomeRecord_OutcomeType' AND parent_object_id = OBJECT_ID(N'[outreach].[OutcomeRecord]'))
BEGIN
    ALTER TABLE [outreach].[OutcomeRecord] WITH CHECK
        ADD CONSTRAINT [FK_OutcomeRecord_OutcomeType] FOREIGN KEY ([OutcomeTypeId]) REFERENCES [outreach].[OutcomeType] ([Id]);
    PRINT 'Added [FK_OutcomeRecord_OutcomeType].';
END
GO

-- ---- 16. [outreach].[OutcomeReviewStatusType]  ->  [outreach].[OutcomeRecord].[OutcomeReviewStatusTypeId] -----------------------------------
IF COL_LENGTH('outreach.OutcomeRecord', 'ReviewStatus') IS NOT NULL AND COL_LENGTH('outreach.OutcomeRecord', 'OutcomeReviewStatusTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[OutcomeRecord].[ReviewStatus]', N'OutcomeReviewStatusTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[OutcomeRecord].[ReviewStatus] to [OutcomeReviewStatusTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[OutcomeReviewStatusType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[OutcomeReviewStatusType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_OutcomeReviewStatusType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_OutcomeReviewStatusType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[OutcomeReviewStatusType].';
END
GO

MERGE [outreach].[OutcomeReviewStatusType] AS target
USING (VALUES
    (CAST(0 AS TINYINT), N'Not required'),
    (CAST(1 AS TINYINT), N'Pending'),
    (CAST(2 AS TINYINT), N'Confirmed'),
    (CAST(3 AS TINYINT), N'Rejected')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_OutcomeRecord_OutcomeReviewStatusType' AND parent_object_id = OBJECT_ID(N'[outreach].[OutcomeRecord]'))
BEGIN
    ALTER TABLE [outreach].[OutcomeRecord] WITH CHECK
        ADD CONSTRAINT [FK_OutcomeRecord_OutcomeReviewStatusType] FOREIGN KEY ([OutcomeReviewStatusTypeId]) REFERENCES [outreach].[OutcomeReviewStatusType] ([Id]);
    PRINT 'Added [FK_OutcomeRecord_OutcomeReviewStatusType].';
END
GO

-- ---- 17. [outreach].[ReadinessScopeType]  ->  [outreach].[ReadinessItem].[ReadinessScopeTypeId] -----------------------------------
IF COL_LENGTH('outreach.ReadinessItem', 'ScopeType') IS NOT NULL AND COL_LENGTH('outreach.ReadinessItem', 'ReadinessScopeTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[ReadinessItem].[ScopeType]', N'ReadinessScopeTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[ReadinessItem].[ScopeType] to [ReadinessScopeTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[ReadinessScopeType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[ReadinessScopeType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_ReadinessScopeType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_ReadinessScopeType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[ReadinessScopeType].';
END
GO

MERGE [outreach].[ReadinessScopeType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Sender'),
    (CAST(2 AS TINYINT), N'Campaign')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_ReadinessItem_ReadinessScopeType' AND parent_object_id = OBJECT_ID(N'[outreach].[ReadinessItem]'))
BEGIN
    ALTER TABLE [outreach].[ReadinessItem] WITH CHECK
        ADD CONSTRAINT [FK_ReadinessItem_ReadinessScopeType] FOREIGN KEY ([ReadinessScopeTypeId]) REFERENCES [outreach].[ReadinessScopeType] ([Id]);
    PRINT 'Added [FK_ReadinessItem_ReadinessScopeType].';
END
GO

-- ---- 18. [outreach].[ReadinessItemKeyType]  ->  [outreach].[ReadinessItem].[ReadinessItemKeyTypeId] -----------------------------------
IF COL_LENGTH('outreach.ReadinessItem', 'ItemKey') IS NOT NULL AND COL_LENGTH('outreach.ReadinessItem', 'ReadinessItemKeyTypeId') IS NULL
BEGIN
    EXEC sp_rename N'[outreach].[ReadinessItem].[ItemKey]', N'ReadinessItemKeyTypeId', N'COLUMN';
    PRINT 'Renamed [outreach].[ReadinessItem].[ItemKey] to [ReadinessItemKeyTypeId].';
END
GO

IF OBJECT_ID(N'[outreach].[ReadinessItemKeyType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[ReadinessItemKeyType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,

        CONSTRAINT [PK_ReadinessItemKeyType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_ReadinessItemKeyType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[ReadinessItemKeyType].';
END
GO

MERGE [outreach].[ReadinessItemKeyType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Mail authentication verified'),
    (CAST(2 AS TINYINT), N'Opt-out tested'),
    (CAST(3 AS TINYINT), N'Dry run passed'),
    (CAST(101 AS TINYINT), N'DKIM header verification (not gating)')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN
    INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_ReadinessItem_ReadinessItemKeyType' AND parent_object_id = OBJECT_ID(N'[outreach].[ReadinessItem]'))
BEGIN
    ALTER TABLE [outreach].[ReadinessItem] WITH CHECK
        ADD CONSTRAINT [FK_ReadinessItem_ReadinessItemKeyType] FOREIGN KEY ([ReadinessItemKeyTypeId]) REFERENCES [outreach].[ReadinessItemKeyType] ([Id]);
    PRINT 'Added [FK_ReadinessItem_ReadinessItemKeyType].';
END
GO

-- ---- 19. Re-create the constraints released in section 0, on the new column names -----
-- Definitions are identical to the current 235/236, so upgraded and freshly built databases
-- end up with the same objects. Each one is added only when missing.
DECLARE @Checks TABLE ([TableName] NVARCHAR(256), [ConstraintName] SYSNAME, [Definition] NVARCHAR(MAX));
INSERT INTO @Checks ([TableName], [ConstraintName], [Definition]) VALUES
    (N'[sales].[ProspectCampaign]',       N'CK_ProspectCampaign_OutreachChannel',     N'[OutreachChannelTypeId] IN (1, 2)'),
    (N'[outreach].[SenderAccount]',       N'CK_SenderAccount_SecurityMode',           N'[SmtpSecurityModeTypeId] IN (1, 2)'),
    (N'[outreach].[SenderAccount]',       N'CK_SenderAccount_Status',                 N'[SenderAccountStatusTypeId] BETWEEN 1 AND 4'),
    (N'[outreach].[CompliancePolicy]',    N'CK_CompliancePolicy_Status',              N'[CompliancePolicyStatusTypeId] BETWEEN 1 AND 4'),
    (N'[outreach].[CompliancePolicy]',    N'CK_CompliancePolicy_ApprovedHasApprover', N'[CompliancePolicyStatusTypeId] <> 2 OR ([ApprovedByUserId] IS NOT NULL AND [ApprovedAtUtc] IS NOT NULL)'),
    (N'[outreach].[DeliveryFailureRule]', N'CK_DeliveryFailureRule_FailureClass',     N'[DeliveryFailureClassTypeId] BETWEEN 1 AND 4'),
    (N'[outreach].[DeliveryFailureRule]', N'CK_DeliveryFailureRule_PermanentNoRetry', N'[DeliveryFailureClassTypeId] NOT IN (1, 2) OR [RetryCount] = 0'),
    (N'[outreach].[DeliveryFailureRule]', N'CK_DeliveryFailureRule_Action',           N'[DeliveryFailureActionTypeId] BETWEEN 0 AND 2'),
    (N'[outreach].[ReadinessItem]',       N'CK_ReadinessItem_ItemKey',                N'[ReadinessItemKeyTypeId] IN (1, 2, 3, 101)'),
    (N'[outreach].[ReadinessItem]',       N'CK_ReadinessItem_Scope',
        N'([ReadinessScopeTypeId] = 1 AND [ReadinessItemKeyTypeId] IN (1, 2, 101) AND [SenderAccountId] IS NOT NULL AND [ProspectCampaignId] IS NULL)
         OR ([ReadinessScopeTypeId] = 2 AND [ReadinessItemKeyTypeId] = 3 AND [ProspectCampaignId] IS NOT NULL AND [SenderAccountId] IS NULL)'),
    (N'[outreach].[OutreachMessage]',     N'CK_OutreachMessage_Status',               N'[OutreachMessageStatusTypeId] BETWEEN 1 AND 8'),
    (N'[outreach].[OutreachMessage]',     N'CK_OutreachMessage_ApprovalKind',         N'[ApprovalKindTypeId] IS NULL OR [ApprovalKindTypeId] IN (1, 2)'),
    (N'[outreach].[OutreachMessage]',     N'CK_OutreachMessage_FollowUpReviewState',  N'[FollowUpReviewStateTypeId] IS NULL OR [FollowUpReviewStateTypeId] BETWEEN 1 AND 3'),
    (N'[outreach].[OutreachMessage]',     N'CK_OutreachMessage_UnknownResolution',    N'[UnknownResolutionTypeId] IS NULL OR [UnknownResolutionTypeId] IN (1, 2)'),
    (N'[outreach].[SendAttempt]',         N'CK_SendAttempt_Step',                     N'[SendStepTypeId] BETWEEN 1 AND 6'),
    (N'[outreach].[SendAttempt]',         N'CK_SendAttempt_Decision',                 N'[SendDecisionTypeId] BETWEEN 1 AND 4'),
    (N'[outreach].[OutcomeRecord]',       N'CK_OutcomeRecord_OutcomeType',            N'[OutcomeTypeId] BETWEEN 1 AND 9'),
    (N'[outreach].[OutcomeRecord]',       N'CK_OutcomeRecord_ReviewStatus',           N'[OutcomeReviewStatusTypeId] BETWEEN 0 AND 3'),
    (N'[outreach].[Suppression]',         N'CK_Suppression_KeyType',                  N'[SuppressionKeyTypeId] IN (1, 2)'),
    (N'[outreach].[Suppression]',         N'CK_Suppression_Source',                   N'[SuppressionSourceTypeId] BETWEEN 1 AND 5');

DECLARE @TableName NVARCHAR(256), @ConstraintName SYSNAME, @Definition NVARCHAR(MAX), @Sql NVARCHAR(MAX);
DECLARE CheckCursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT [TableName], [ConstraintName], [Definition] FROM @Checks
    WHERE NOT EXISTS (SELECT 1 FROM sys.check_constraints
                      WHERE sys.check_constraints.name = [ConstraintName]
                        AND sys.check_constraints.parent_object_id = OBJECT_ID([TableName]));
OPEN CheckCursor;
FETCH NEXT FROM CheckCursor INTO @TableName, @ConstraintName, @Definition;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @Sql = N'ALTER TABLE ' + @TableName + N' WITH CHECK ADD CONSTRAINT ' + QUOTENAME(@ConstraintName)
             + N' CHECK (' + @Definition + N');';
    EXEC sp_executesql @Sql;
    PRINT 'Re-created ' + @ConstraintName + '.';
    FETCH NEXT FROM CheckCursor INTO @TableName, @ConstraintName, @Definition;
END
CLOSE CheckCursor;
DEALLOCATE CheckCursor;
GO

-- One Approved policy per business and market; same filtered index as the current 235.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UX_CompliancePolicy_Business_Market_Approved'
      AND object_id = OBJECT_ID(N'[outreach].[CompliancePolicy]')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UX_CompliancePolicy_Business_Market_Approved]
        ON [outreach].[CompliancePolicy] ([BusinessId], [MarketCode])
        WHERE [CompliancePolicyStatusTypeId] = 2;
    PRINT 'Re-created [UX_CompliancePolicy_Business_Market_Approved].';
END
GO

-- ---- Verification ---------------------------------------------------------------
DECLARE @OldNames INT = (
    SELECT COUNT(*) FROM sys.columns
    WHERE (object_id = OBJECT_ID(N'[sales].[ProspectCampaign]') AND name = N'OutreachChannel')
       OR (object_id IN (OBJECT_ID(N'[outreach].[OutreachMessage]'), OBJECT_ID(N'[outreach].[SenderAccount]'),
                         OBJECT_ID(N'[outreach].[CompliancePolicy]')) AND name = N'Status')
       OR (object_id = OBJECT_ID(N'[outreach].[DeliveryFailureRule]') AND name IN (N'FailureClass', N'Action'))
       OR (object_id = OBJECT_ID(N'[outreach].[SendAttempt]') AND name IN (N'Step', N'Decision'))
       OR (object_id = OBJECT_ID(N'[outreach].[Suppression]') AND name IN (N'KeyType', N'Source'))
       OR (object_id = OBJECT_ID(N'[outreach].[OutcomeRecord]') AND name IN (N'OutcomeType', N'ReviewStatus'))
       OR (object_id = OBJECT_ID(N'[outreach].[ReadinessItem]') AND name IN (N'ScopeType', N'ItemKey')));
DECLARE @LookupFks INT = (
    SELECT COUNT(*) FROM sys.foreign_keys
    WHERE referenced_object_id IN (SELECT object_id FROM sys.tables WHERE name LIKE N'%Type'
                                   AND schema_id IN (SCHEMA_ID(N'outreach'), SCHEMA_ID(N'sales')))
      AND parent_object_id IN (OBJECT_ID(N'[sales].[ProspectCampaign]'), OBJECT_ID(N'[outreach].[OutreachMessage]'),
                               OBJECT_ID(N'[outreach].[SenderAccount]'), OBJECT_ID(N'[outreach].[CompliancePolicy]'),
                               OBJECT_ID(N'[outreach].[DeliveryFailureRule]'), OBJECT_ID(N'[outreach].[SendAttempt]'),
                               OBJECT_ID(N'[outreach].[Suppression]'), OBJECT_ID(N'[outreach].[OutcomeRecord]'),
                               OBJECT_ID(N'[outreach].[ReadinessItem]'))
      AND name <> N'FK_ProspectCampaign_ActivityType');

PRINT 'Verification: ' + CAST(@OldNames AS NVARCHAR(10)) + ' old column name(s) left (0 expected), '
    + CAST(@LookupFks AS NVARCHAR(10)) + ' lookup foreign key(s) (18 expected).';
GO