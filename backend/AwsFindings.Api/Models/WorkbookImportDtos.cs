namespace AwsFindings.Api.Models;

public sealed record WorkbookImportBatchDto(
    Guid WorkbookImportBatchId,
    DateOnly SnapshotDate,
    string OriginalFileName,
    string Status,
    long FileSizeBytes,
    int WorksheetsRead,
    long RowsImported,
    string? FailureMessage,
    DateTime CreatedAtUtc,
    DateTime? UploadedAtUtc,
    DateTime? CompletedAtUtc);

public sealed record WorkbookSheetDto(
    string SheetName,
    int SheetOrdinal,
    int? FirstPopulatedRowNumber,
    long RowsImported);

public sealed record WorkbookImportDetailDto(
    WorkbookImportBatchDto Batch,
    IReadOnlyList<WorkbookSheetDto> Worksheets);
