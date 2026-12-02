namespace AwsFindings.Api.Models;

public sealed record ImportBatchDto(
    Guid ImportBatchId,
    DateOnly SnapshotDate,
    string SourceScope,
    string OriginalFileName,
    string Status,
    string? SchemaProfile,
    long FileSizeBytes,
    long RecordsRead,
    long RowsImported,
    string? FailureMessage,
    DateTime CreatedAtUtc,
    DateTime? UploadedAtUtc,
    DateTime? CompletedAtUtc);

public sealed record ImportErrorDto(
    long? SourceRecordNumber,
    string ErrorCode,
    string ErrorMessage,
    DateTime CreatedAtUtc);

public sealed record ImportBatchDetailDto(
    ImportBatchDto Batch,
    IReadOnlyList<ImportErrorDto> Errors);

public sealed record UploadAcceptedDto(
    Guid ImportBatchId,
    string Status,
    string StatusUrl,
    string Message);
