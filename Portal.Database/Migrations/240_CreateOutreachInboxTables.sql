/*
    Migration: 240_CreateOutreachInboxTables
    Description: Phase D of the cold email outreach module (R34, task 26.1): the reply mailbox of a
                 sender, the log of the messages the inbox reader looked at, and the designated
                 outcome reviewers.

                 1. Static lookups: [outreach].[ReplyMailboxModeType] (0 None, 1 Same as the sender,
                    2 Separate mailbox), [outreach].[ReplyMailboxStatusType] (1 Pending approval,
                    2 Approved, 3 Failing), [outreach].[InboundClassificationType] (1 Reply,
                    2 Failed report, 3 Delayed report, 4 Automatic reply, 5 Unmatched) and
                    [outreach].[InboundMatchKindType] (0 None, 1 Message-ID, 2 Address or domain).
                 2. [outreach].[ReplyMailbox]     one per sender account. The IMAP password of a
                    Separate mailbox is stored encrypted only (own protector purpose), never plain.
                    LastUidValidity and LastProcessedUid are the reader's cursor.
                 3. [outreach].[InboundMessage]   what the reader looked at, never a body or an
                    attachment. Unique by folder, UID validity and UID, and by the inbound
                    Message-ID, so no message is applied twice.
                 4. [outreach].[OutcomeReviewer]  Operators designated to confirm or reject
                    automatic outcomes.
                 5. [outreach].[OutreachMessage]  IsReplyReceived, ReplyReceivedAtUtc and
                    HasDeliveryEvidence (R34.15, R34.25).
                 6. Adds the foreign key from [outreach].[OutcomeRecord].[InboundMessageId] to
                    [outreach].[InboundMessage].

                 Naming follows the schema convention: [Id] on reference tables, [<Table>Id] on
                 dependent columns, BIT columns prefixed Is or Has, CreatedAtUtc on every table
                 except the static lookups.

    Requires migrations 235 to 239 (and 238 for [outreach].[SmtpSecurityModeType]).
    This script is idempotent - safe to run multiple times.
*/

USE [Portal]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

-- ============================================================================
-- 1. Static lookups (exempt from CreatedAtUtc)
-- ============================================================================

IF OBJECT_ID(N'[outreach].[ReplyMailboxModeType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[ReplyMailboxModeType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,
        CONSTRAINT [PK_ReplyMailboxModeType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_ReplyMailboxModeType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[ReplyMailboxModeType].';
END
GO

MERGE [outreach].[ReplyMailboxModeType] AS target
USING (VALUES
    (CAST(0 AS TINYINT), N'No reply mailbox'),
    (CAST(1 AS TINYINT), N'Same as the sender'),
    (CAST(2 AS TINYINT), N'Separate mailbox')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF OBJECT_ID(N'[outreach].[ReplyMailboxStatusType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[ReplyMailboxStatusType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,
        CONSTRAINT [PK_ReplyMailboxStatusType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_ReplyMailboxStatusType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[ReplyMailboxStatusType].';
END
GO

MERGE [outreach].[ReplyMailboxStatusType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Pending approval'),
    (CAST(2 AS TINYINT), N'Approved'),
    (CAST(3 AS TINYINT), N'Failing')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF OBJECT_ID(N'[outreach].[InboundClassificationType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[InboundClassificationType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,
        CONSTRAINT [PK_InboundClassificationType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_InboundClassificationType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[InboundClassificationType].';
END
GO

MERGE [outreach].[InboundClassificationType] AS target
USING (VALUES
    (CAST(1 AS TINYINT), N'Reply'),
    (CAST(2 AS TINYINT), N'Failed delivery report'),
    (CAST(3 AS TINYINT), N'Delayed delivery report'),
    (CAST(4 AS TINYINT), N'Automatic reply'),
    (CAST(5 AS TINYINT), N'Unmatched')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

IF OBJECT_ID(N'[outreach].[InboundMatchKindType]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[InboundMatchKindType] (
        [Id]   TINYINT       NOT NULL,
        [Name] NVARCHAR(50)  NOT NULL,
        CONSTRAINT [PK_InboundMatchKindType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_InboundMatchKindType_Name] UNIQUE ([Name])
    );
    PRINT 'Created [outreach].[InboundMatchKindType].';
END
GO

MERGE [outreach].[InboundMatchKindType] AS target
USING (VALUES
    (CAST(0 AS TINYINT), N'No match'),
    (CAST(1 AS TINYINT), N'Message-ID'),
    (CAST(2 AS TINYINT), N'Address or domain (uncertain)')
) AS source ([Id], [Name])
ON target.[Id] = source.[Id]
WHEN NOT MATCHED BY TARGET THEN INSERT ([Id], [Name]) VALUES (source.[Id], source.[Name]);
GO

-- ============================================================================
-- 2. [outreach].[ReplyMailbox]
-- ============================================================================

IF OBJECT_ID(N'[outreach].[ReplyMailbox]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[ReplyMailbox] (
        [Id]                       INT             IDENTITY(1,1) NOT NULL,
        [BusinessId]               INT             NOT NULL,
        [SenderAccountId]          INT             NOT NULL,
        [ReplyMailboxModeTypeId]   TINYINT         NOT NULL CONSTRAINT [DF_ReplyMailbox_Mode] DEFAULT (0),
        [ImapHost]                 NVARCHAR(255)   NULL,
        [ImapPort]                 INT             NULL,
        [SmtpSecurityModeTypeId]   TINYINT         NULL,                 -- 1 SslOnConnect, 2 StartTls (the same lookup as the sender)
        [Username]                 NVARCHAR(255)   NULL,                 -- Separate mailbox only; Same as the sender reuses the sender's
        [PasswordCipher]           NVARCHAR(MAX)   NULL,                 -- Separate mailbox only; Data Protection ciphertext, never plain text
        [ReplyAddress]             NVARCHAR(254)   NULL,                 -- Separate mailbox only
        [IsBounceAddress]          BIT             NOT NULL CONSTRAINT [DF_ReplyMailbox_IsBounceAddress] DEFAULT (0),
        [FolderName]               NVARCHAR(100)   NOT NULL CONSTRAINT [DF_ReplyMailbox_FolderName] DEFAULT (N'INBOX'),
        [ReplyMailboxStatusTypeId] TINYINT         NOT NULL CONSTRAINT [DF_ReplyMailbox_Status] DEFAULT (1),
        [ApprovedByUserId]         NVARCHAR(450)   NULL,
        [ApprovedAtUtc]            DATETIME        NULL,
        [LastUidValidity]          BIGINT          NULL,                 -- the reader's cursor: UID validity of the folder
        [LastProcessedUid]         BIGINT          NULL,                 -- and the highest UID processed for it
        [LastReadAtUtc]            DATETIME        NULL,
        [LastTestResult]           NVARCHAR(500)   NULL,
        [LastTestAtUtc]            DATETIME        NULL,
        [ConsecutiveFailureCount]  INT             NOT NULL CONSTRAINT [DF_ReplyMailbox_FailureCount] DEFAULT (0),
        [LastError]                NVARCHAR(500)   NULL,
        [UpdatedAtUtc]             DATETIME        NULL,
        [CreatedAtUtc]             DATETIME        NOT NULL CONSTRAINT [DF_ReplyMailbox_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_ReplyMailbox] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [FK_ReplyMailbox_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business] ([Id]),
        CONSTRAINT [FK_ReplyMailbox_SenderAccount] FOREIGN KEY ([SenderAccountId]) REFERENCES [outreach].[SenderAccount] ([Id]),
        CONSTRAINT [FK_ReplyMailbox_ReplyMailboxModeType] FOREIGN KEY ([ReplyMailboxModeTypeId]) REFERENCES [outreach].[ReplyMailboxModeType] ([Id]),
        CONSTRAINT [FK_ReplyMailbox_SmtpSecurityModeType] FOREIGN KEY ([SmtpSecurityModeTypeId]) REFERENCES [outreach].[SmtpSecurityModeType] ([Id]),
        CONSTRAINT [FK_ReplyMailbox_ReplyMailboxStatusType] FOREIGN KEY ([ReplyMailboxStatusTypeId]) REFERENCES [outreach].[ReplyMailboxStatusType] ([Id]),
        CONSTRAINT [UQ_ReplyMailbox_SenderAccount] UNIQUE ([SenderAccountId]),
        CONSTRAINT [CK_ReplyMailbox_Port] CHECK ([ImapPort] IS NULL OR [ImapPort] BETWEEN 1 AND 65535),
        -- R34.2, R34.3: the modes that read a mailbox need a host, a port and a security mode; Separate also a user and a reply address.
        CONSTRAINT [CK_ReplyMailbox_ModeFields] CHECK (
            [ReplyMailboxModeTypeId] = 0
            OR ([ReplyMailboxModeTypeId] = 1 AND [ImapHost] IS NOT NULL AND [ImapPort] IS NOT NULL AND [SmtpSecurityModeTypeId] IS NOT NULL)
            OR ([ReplyMailboxModeTypeId] = 2 AND [ImapHost] IS NOT NULL AND [ImapPort] IS NOT NULL AND [SmtpSecurityModeTypeId] IS NOT NULL
                AND [Username] IS NOT NULL AND [ReplyAddress] IS NOT NULL)),
        CONSTRAINT [CK_ReplyMailbox_FailureCount] CHECK ([ConsecutiveFailureCount] >= 0),
        CONSTRAINT [CK_ReplyMailbox_ApprovedHasUser] CHECK ([ReplyMailboxStatusTypeId] <> 2 OR ([ApprovedByUserId] IS NOT NULL AND [ApprovedAtUtc] IS NOT NULL))
    );
    PRINT 'Created [outreach].[ReplyMailbox].';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_ReplyMailbox_Business' AND [object_id] = OBJECT_ID(N'[outreach].[ReplyMailbox]'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ReplyMailbox_Business] ON [outreach].[ReplyMailbox] ([BusinessId], [ReplyMailboxStatusTypeId]);
    PRINT 'Created [IX_ReplyMailbox_Business].';
END
GO

-- ============================================================================
-- 3. [outreach].[InboundMessage] (no bodies, no attachments)
-- ============================================================================

IF OBJECT_ID(N'[outreach].[InboundMessage]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[InboundMessage] (
        [Id]                          INT             IDENTITY(1,1) NOT NULL,
        [BusinessId]                  INT             NOT NULL,
        [ReplyMailboxId]              INT             NOT NULL,
        [FolderName]                  NVARCHAR(100)   NOT NULL,
        [UidValidity]                 BIGINT          NOT NULL,
        [Uid]                         BIGINT          NOT NULL,
        [InboundMessageIdHeader]      NVARCHAR(500)   NULL,
        [ReceivedAtUtc]               DATETIME        NOT NULL,
        [FromAddress]                 NVARCHAR(320)   NULL,
        [InboundClassificationTypeId] TINYINT         NOT NULL,
        [InboundMatchKindTypeId]      TINYINT         NOT NULL,
        [OutreachMessageId]           INT             NULL,
        [OutcomeRecordId]             INT             NULL,
        [Evidence]                    NVARCHAR(200)   NULL,                -- status code, header name; short note, never content
        [CreatedAtUtc]                DATETIME        NOT NULL CONSTRAINT [DF_InboundMessage_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_InboundMessage] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [FK_InboundMessage_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business] ([Id]),
        CONSTRAINT [FK_InboundMessage_ReplyMailbox] FOREIGN KEY ([ReplyMailboxId]) REFERENCES [outreach].[ReplyMailbox] ([Id]),
        CONSTRAINT [FK_InboundMessage_InboundClassificationType] FOREIGN KEY ([InboundClassificationTypeId]) REFERENCES [outreach].[InboundClassificationType] ([Id]),
        CONSTRAINT [FK_InboundMessage_InboundMatchKindType] FOREIGN KEY ([InboundMatchKindTypeId]) REFERENCES [outreach].[InboundMatchKindType] ([Id]),
        CONSTRAINT [FK_InboundMessage_OutreachMessage] FOREIGN KEY ([OutreachMessageId]) REFERENCES [outreach].[OutreachMessage] ([Id]),
        CONSTRAINT [FK_InboundMessage_OutcomeRecord] FOREIGN KEY ([OutcomeRecordId]) REFERENCES [outreach].[OutcomeRecord] ([Id]),
        CONSTRAINT [UQ_InboundMessage_Mailbox_Folder_Uid] UNIQUE ([ReplyMailboxId], [FolderName], [UidValidity], [Uid])
    );
    PRINT 'Created [outreach].[InboundMessage].';
END
GO

-- One processed row per inbound Message-ID per mailbox (R34.9); messages without an id are not limited by it.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'UX_InboundMessage_Mailbox_MessageId' AND [object_id] = OBJECT_ID(N'[outreach].[InboundMessage]'))
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UX_InboundMessage_Mailbox_MessageId]
        ON [outreach].[InboundMessage] ([ReplyMailboxId], [InboundMessageIdHeader])
        WHERE [InboundMessageIdHeader] IS NOT NULL;
    PRINT 'Created [UX_InboundMessage_Mailbox_MessageId].';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_InboundMessage_OutreachMessage' AND [object_id] = OBJECT_ID(N'[outreach].[InboundMessage]'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_InboundMessage_OutreachMessage] ON [outreach].[InboundMessage] ([OutreachMessageId]);
    PRINT 'Created [IX_InboundMessage_OutreachMessage].';
END
GO

-- ============================================================================
-- 4. [outreach].[OutcomeReviewer]
-- ============================================================================

IF OBJECT_ID(N'[outreach].[OutcomeReviewer]', N'U') IS NULL
BEGIN
    CREATE TABLE [outreach].[OutcomeReviewer] (
        [Id]               INT             IDENTITY(1,1) NOT NULL,
        [BusinessId]       INT             NOT NULL,
        [UserId]           NVARCHAR(450)   NOT NULL,
        [AddedByUserId]    NVARCHAR(450)   NOT NULL,
        [CreatedAtUtc]     DATETIME        NOT NULL CONSTRAINT [DF_OutcomeReviewer_CreatedAtUtc] DEFAULT (GETUTCDATE()),

        CONSTRAINT [PK_OutcomeReviewer] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [FK_OutcomeReviewer_Business] FOREIGN KEY ([BusinessId]) REFERENCES [portal].[Business] ([Id]),
        CONSTRAINT [UQ_OutcomeReviewer_Business_User] UNIQUE ([BusinessId], [UserId])
    );
    PRINT 'Created [outreach].[OutcomeReviewer].';
END
GO

-- ============================================================================
-- 5. [outreach].[OutreachMessage]: reply and delivery evidence flags
-- ============================================================================

IF COL_LENGTH('outreach.OutreachMessage', 'IsReplyReceived') IS NULL
BEGIN
    ALTER TABLE [outreach].[OutreachMessage] ADD [IsReplyReceived] BIT NOT NULL CONSTRAINT [DF_OutreachMessage_IsReplyReceived] DEFAULT (0);
    PRINT 'Added [IsReplyReceived].';
END
GO

IF COL_LENGTH('outreach.OutreachMessage', 'ReplyReceivedAtUtc') IS NULL
BEGIN
    ALTER TABLE [outreach].[OutreachMessage] ADD [ReplyReceivedAtUtc] DATETIME NULL;
    PRINT 'Added [ReplyReceivedAtUtc].';
END
GO

IF COL_LENGTH('outreach.OutreachMessage', 'HasDeliveryEvidence') IS NULL
BEGIN
    ALTER TABLE [outreach].[OutreachMessage] ADD [HasDeliveryEvidence] BIT NOT NULL CONSTRAINT [DF_OutreachMessage_HasDeliveryEvidence] DEFAULT (0);
    PRINT 'Added [HasDeliveryEvidence].';
END
GO

-- ============================================================================
-- 6. [outreach].[OutcomeRecord].[InboundMessageId] -> [outreach].[InboundMessage]
-- ============================================================================

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name] = N'FK_OutcomeRecord_InboundMessage')
BEGIN
    ALTER TABLE [outreach].[OutcomeRecord] WITH CHECK
        ADD CONSTRAINT [FK_OutcomeRecord_InboundMessage] FOREIGN KEY ([InboundMessageId]) REFERENCES [outreach].[InboundMessage] ([Id]);
    PRINT 'Added [FK_OutcomeRecord_InboundMessage].';
END
GO
