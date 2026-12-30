-- ============================================================
-- Migration 245: Add CustomerName to ExternalSalesRecord
-- ============================================================
-- Purpose: Keeps the customer name that comes with an imported platform sale
--          (the CSV "CustomerName" column), so customer retention can be
--          analysed later. Free text exactly as supplied by the platform;
--          nullable. Existing records stay NULL (re-import to fill them).
-- Schema: [revenue]
-- ============================================================

USE [Portal]
GO

IF NOT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS
    WHERE TABLE_SCHEMA = 'revenue' AND TABLE_NAME = 'ExternalSalesRecord' AND COLUMN_NAME = 'CustomerName'
)
BEGIN
    ALTER TABLE [revenue].[ExternalSalesRecord]
        ADD [CustomerName] NVARCHAR(200) NULL;

    PRINT 'Added [CustomerName] to [revenue].[ExternalSalesRecord].';
END
ELSE
BEGIN
    PRINT '[CustomerName] already exists on [revenue].[ExternalSalesRecord].';
END
GO
