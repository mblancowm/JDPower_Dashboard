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
    THROW 50001, 'Run this script in AWSDashboardDb.', 1;

BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.ImportBatch', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ImportBatch
    (
        ImportBatchId       uniqueidentifier NOT NULL CONSTRAINT PK_ImportBatch PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
        SnapshotDate        date NOT NULL,
        SourceScope         varchar(16) NOT NULL,
        OriginalFileName    nvarchar(260) NOT NULL,
        StoragePath         nvarchar(1024) NULL,
        FileSha256          char(64) NULL,
        FileSizeBytes       bigint NULL,
        SchemaProfile       varchar(32) NULL,
        Status              varchar(16) NOT NULL CONSTRAINT DF_ImportBatch_Status DEFAULT ('Receiving'),
        RecordsRead         bigint NOT NULL CONSTRAINT DF_ImportBatch_RecordsRead DEFAULT (0),
        RowsImported        bigint NOT NULL CONSTRAINT DF_ImportBatch_RowsImported DEFAULT (0),
        RecordsRejected     bigint NOT NULL CONSTRAINT DF_ImportBatch_RecordsRejected DEFAULT (0),
        UploadedBy          nvarchar(256) NULL,
        CreatedAtUtc        datetime2(3) NOT NULL CONSTRAINT DF_ImportBatch_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        UploadedAtUtc       datetime2(3) NULL,
        StartedAtUtc        datetime2(3) NULL,
        CompletedAtUtc      datetime2(3) NULL,
        FailureMessage      nvarchar(2000) NULL,
        CONSTRAINT CK_ImportBatch_SourceScope CHECK (SourceScope IN ('All', 'US', 'EU')),
        CONSTRAINT CK_ImportBatch_Status CHECK (Status IN ('Receiving', 'Queued', 'Importing', 'Completed', 'Failed'))
    );

    CREATE INDEX IX_ImportBatch_Status_CreatedAtUtc
        ON dbo.ImportBatch (Status, CreatedAtUtc DESC)
        INCLUDE (SnapshotDate, SourceScope, OriginalFileName, RowsImported);

    CREATE INDEX IX_ImportBatch_SnapshotDate
        ON dbo.ImportBatch (SnapshotDate DESC, SourceScope, Status)
        INCLUDE (RowsImported, OriginalFileName, UploadedAtUtc);
END;

IF OBJECT_ID(N'dbo.AwsFinding', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AwsFinding
    (
        AwsFindingId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AwsFinding PRIMARY KEY,
        ImportBatchId       uniqueidentifier NOT NULL,
        SourceRecordNumber  bigint NOT NULL,
        FindingId           nvarchar(512) NULL,
        FindingAccount      varchar(32) NULL,
        FindingRegion       nvarchar(128) NULL,
        CreatedAtUtc        datetimeoffset(3) NULL,
        FindingTitle        nvarchar(2048) NULL,
        FindingType         nvarchar(1024) NULL,
        FindingsSource      nvarchar(512) NULL,
        ResourceId          nvarchar(max) NULL,
        Severity            nvarchar(64) NULL,
        SourceStatus        nvarchar(64) NULL,
        ImportedAtUtc       datetime2(3) NOT NULL CONSTRAINT DF_AwsFinding_ImportedAtUtc DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT FK_AwsFinding_ImportBatch FOREIGN KEY (ImportBatchId)
            REFERENCES dbo.ImportBatch (ImportBatchId),
        CONSTRAINT UQ_AwsFinding_Batch_Record UNIQUE (ImportBatchId, SourceRecordNumber)
    );

    CREATE INDEX IX_AwsFinding_Batch_Severity_Status
        ON dbo.AwsFinding (ImportBatchId, Severity, SourceStatus)
        INCLUDE (FindingAccount, FindingRegion, CreatedAtUtc);

    CREATE INDEX IX_AwsFinding_Batch_Account_Region
        ON dbo.AwsFinding (ImportBatchId, FindingAccount, FindingRegion);

    CREATE INDEX IX_AwsFinding_Batch_FindingId
        ON dbo.AwsFinding (ImportBatchId, FindingId)
        WHERE FindingId IS NOT NULL;
END;

IF OBJECT_ID(N'dbo.ImportError', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ImportError
    (
        ImportErrorId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ImportError PRIMARY KEY,
        ImportBatchId       uniqueidentifier NOT NULL,
        SourceRecordNumber  bigint NULL,
        ErrorCode           varchar(64) NOT NULL,
        ErrorMessage        nvarchar(2000) NOT NULL,
        CreatedAtUtc        datetime2(3) NOT NULL CONSTRAINT DF_ImportError_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT FK_ImportError_ImportBatch FOREIGN KEY (ImportBatchId)
            REFERENCES dbo.ImportBatch (ImportBatchId)
    );

    CREATE INDEX IX_ImportError_Batch_Record
        ON dbo.ImportError (ImportBatchId, SourceRecordNumber);
END;

IF OBJECT_ID(N'dbo.vw_CompletedAwsFinding', N'V') IS NULL
    EXEC(N'CREATE VIEW dbo.vw_CompletedAwsFinding AS
        SELECT f.*, b.SnapshotDate, b.SourceScope, b.OriginalFileName, b.FileSha256
        FROM dbo.AwsFinding AS f
        INNER JOIN dbo.ImportBatch AS b ON b.ImportBatchId = f.ImportBatchId
        WHERE b.Status = ''Completed'';');

COMMIT TRANSACTION;

SELECT N'AWSDashboardDb schema is ready.' AS Result;
