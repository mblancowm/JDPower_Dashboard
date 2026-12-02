SET NOCOUNT ON;
SET XACT_ABORT ON;

IF DB_NAME() <> N'AWSDashboardDb'
    THROW 50003, 'Run this script in AWSDashboardDb.', 1;

/*
    Covers the per-snapshot analysis summaries without reading the wide
    AwsFinding rows (which include ResourceId nvarchar(max)).
*/
IF OBJECT_ID(N'dbo.AwsFinding', N'U') IS NULL
    THROW 50004, 'dbo.AwsFinding does not exist. Run the initial schema first.', 1;

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.AwsFinding')
      AND name = N'IX_AwsFinding_Batch_Analysis'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_AwsFinding_Batch_Analysis
        ON dbo.AwsFinding (ImportBatchId)
        INCLUDE (FindingType, Severity, CreatedAtUtc);
END;

SELECT N'Analysis summary index is ready.' AS Result;
