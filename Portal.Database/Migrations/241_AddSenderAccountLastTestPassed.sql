-- ============================================================
-- Migration 241: AddSenderAccountLastTestPassed
-- Cold email outreach, task 14.1, Requirement 2.19.
--
-- Adds [outreach].[SenderAccount].[IsLastTestPassed]: true when the last connection test passed
-- with the current connection settings. A Super Admin can approve a sender only when it is 1, and
-- any change of host, port, security mode, username, password or from address clears it.
--
-- Back-fill (runs once, when the column is added):
--   * Active accounts get 1. They were approved already, so they keep working unchanged.
--   * Other accounts get 1 only when their stored last test passed ("Passed: ...") and nothing on
--     the row changed after that test. Everything else stays 0 and needs a new Test connection.
--
-- Idempotent: safe to run any number of times.
-- ============================================================

USE [Portal]
GO

IF COL_LENGTH(N'[outreach].[SenderAccount]', N'IsLastTestPassed') IS NULL
BEGIN
    ALTER TABLE [outreach].[SenderAccount]
        ADD [IsLastTestPassed] BIT NOT NULL
            CONSTRAINT [DF_SenderAccount_IsLastTestPassed] DEFAULT (0);

    PRINT 'Added [outreach].[SenderAccount].[IsLastTestPassed].';

    -- Dynamic SQL: the new column is not visible to statements compiled in the same batch.
    EXEC sp_executesql N'
        UPDATE [outreach].[SenderAccount]
        SET [IsLastTestPassed] = 1
        WHERE [outreach].[SenderAccount].[SenderAccountStatusTypeId] = 2
           OR ([outreach].[SenderAccount].[LastTestResult] LIKE N''Passed:%''
               AND [outreach].[SenderAccount].[LastTestAtUtc] IS NOT NULL
               AND ([outreach].[SenderAccount].[UpdatedAtUtc] IS NULL
                    OR [outreach].[SenderAccount].[LastTestAtUtc] >= [outreach].[SenderAccount].[UpdatedAtUtc]));
        PRINT CONCAT(''Back-filled IsLastTestPassed = 1 on '', @@ROWCOUNT, '' account(s).'');';
END
ELSE
    PRINT '[outreach].[SenderAccount].[IsLastTestPassed] already exists.';
GO

-- Verification. Dynamic SQL so editors that validate against the old schema do not flag the new column.
IF COL_LENGTH(N'[outreach].[SenderAccount]', N'IsLastTestPassed') IS NOT NULL
    EXEC sp_executesql N'
        SELECT
            [outreach].[SenderAccount].[Id],
            [outreach].[SenderAccount].[BusinessId],
            [outreach].[SenderAccount].[FromAddress],
            [outreach].[SenderAccount].[SenderAccountStatusTypeId],
            [outreach].[SenderAccount].[IsLastTestPassed]
        FROM [outreach].[SenderAccount]
        ORDER BY [outreach].[SenderAccount].[Id];';
ELSE
    PRINT 'Verification skipped: [outreach].[SenderAccount].[IsLastTestPassed] does not exist.';
GO
