SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET ARITHABORT ON;
SET NUMERIC_ROUNDABORT OFF;

IF DB_NAME() <> N'AWSDashboardDb'
    THROW 50005, 'Run this script in AWSDashboardDb.', 1;

IF OBJECT_ID(N'dbo.AwsFinding', N'U') IS NULL
    THROW 50006, 'dbo.AwsFinding does not exist. Run the initial schema first.', 1;

/*
    The explorer filters by normalized source labels and orders by source row.
    Materialize these normalized values in an index (not in the base table) so
    status and severity filters can seek instead of scanning millions of rows.
*/
IF NOT EXISTS
(
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.AwsFinding')
      AND name = N'SeverityNormalized'
)
BEGIN
    ALTER TABLE dbo.AwsFinding
        ADD SeverityNormalized AS (NULLIF(UPPER(LTRIM(RTRIM(Severity))), N''));
END;

IF NOT EXISTS
(
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.AwsFinding')
      AND name = N'SourceStatusNormalized'
)
BEGIN
    ALTER TABLE dbo.AwsFinding
        ADD SourceStatusNormalized AS (NULLIF(UPPER(LTRIM(RTRIM(SourceStatus))), N''));
END;

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.AwsFinding')
      AND name = N'IX_AwsFinding_Batch_Status_Record'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_AwsFinding_Batch_Status_Record
        ON dbo.AwsFinding (ImportBatchId, SourceStatusNormalized, SourceRecordNumber)
        INCLUDE (SeverityNormalized, FindingAccount, FindingRegion);
END;

SELECT N'Findings explorer performance index is ready.' AS Result;
