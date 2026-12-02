SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF DB_NAME() <> N'AWSDashboardDb'
    THROW 50002, 'Run this script in AWSDashboardDb.', 1;

BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.WorkbookImportBatch', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WorkbookImportBatch
    (
        WorkbookImportBatchId uniqueidentifier NOT NULL CONSTRAINT PK_WorkbookImportBatch PRIMARY KEY,
        SnapshotDate          date NOT NULL,
        OriginalFileName      nvarchar(260) NOT NULL,
        StoragePath           nvarchar(1024) NULL,
        FileSha256            char(64) NULL,
        FileSizeBytes         bigint NOT NULL CONSTRAINT DF_WorkbookImportBatch_FileSizeBytes DEFAULT (0),
        Status                varchar(16) NOT NULL CONSTRAINT DF_WorkbookImportBatch_Status DEFAULT ('Receiving'),
        WorksheetsRead        int NOT NULL CONSTRAINT DF_WorkbookImportBatch_WorksheetsRead DEFAULT (0),
        RowsImported          bigint NOT NULL CONSTRAINT DF_WorkbookImportBatch_RowsImported DEFAULT (0),
        UploadedBy            nvarchar(256) NULL,
        CreatedAtUtc          datetime2(3) NOT NULL CONSTRAINT DF_WorkbookImportBatch_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        UploadedAtUtc         datetime2(3) NULL,
        StartedAtUtc          datetime2(3) NULL,
        CompletedAtUtc        datetime2(3) NULL,
        FailureMessage        nvarchar(2000) NULL,
        CONSTRAINT CK_WorkbookImportBatch_Status CHECK (Status IN ('Receiving', 'Queued', 'Importing', 'Completed', 'Failed'))
    );

    CREATE INDEX IX_WorkbookImportBatch_Status_CreatedAtUtc
        ON dbo.WorkbookImportBatch (Status, CreatedAtUtc DESC)
        INCLUDE (SnapshotDate, OriginalFileName, RowsImported, WorksheetsRead);

    CREATE INDEX IX_WorkbookImportBatch_SnapshotDate
        ON dbo.WorkbookImportBatch (SnapshotDate DESC, Status)
        INCLUDE (OriginalFileName, RowsImported, UploadedAtUtc);
END;

IF OBJECT_ID(N'dbo.WorkbookSheet', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WorkbookSheet
    (
        WorkbookSheetId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_WorkbookSheet PRIMARY KEY,
        WorkbookImportBatchId uniqueidentifier NOT NULL,
        SheetOrdinal          int NOT NULL,
        SheetName             nvarchar(128) NOT NULL,
        FirstPopulatedRowNumber int NULL,
        FirstPopulatedRowJson   nvarchar(max) NULL,
        RowsImported          bigint NOT NULL CONSTRAINT DF_WorkbookSheet_RowsImported DEFAULT (0),
        CONSTRAINT FK_WorkbookSheet_Batch FOREIGN KEY (WorkbookImportBatchId)
            REFERENCES dbo.WorkbookImportBatch (WorkbookImportBatchId) ON DELETE CASCADE,
        CONSTRAINT UQ_WorkbookSheet_Batch_Ordinal UNIQUE (WorkbookImportBatchId, SheetOrdinal),
        CONSTRAINT CK_WorkbookSheet_FirstRowJson CHECK (FirstPopulatedRowJson IS NULL OR ISJSON(FirstPopulatedRowJson) = 1)
    );

    CREATE INDEX IX_WorkbookSheet_Batch_Name
        ON dbo.WorkbookSheet (WorkbookImportBatchId, SheetName);
END;

IF OBJECT_ID(N'dbo.WorkbookSheetRow', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WorkbookSheetRow
    (
        WorkbookSheetId  int NOT NULL,
        SourceRowNumber  int NOT NULL,
        RowJson          nvarchar(max) NOT NULL,
        CONSTRAINT PK_WorkbookSheetRow PRIMARY KEY (WorkbookSheetId, SourceRowNumber),
        CONSTRAINT FK_WorkbookSheetRow_Sheet FOREIGN KEY (WorkbookSheetId)
            REFERENCES dbo.WorkbookSheet (WorkbookSheetId) ON DELETE CASCADE,
        CONSTRAINT CK_WorkbookSheetRow_RowJson CHECK (ISJSON(RowJson) = 1)
    );
END;

COMMIT TRANSACTION;

SELECT N'Workbook import tables are ready.' AS Result;
