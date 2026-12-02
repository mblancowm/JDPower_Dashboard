namespace AwsFindings.Api.Models;

public sealed record DashboardSnapshotDto(
    Guid ImportBatchId,
    DateOnly SnapshotDate,
    string SourceScope,
    string OriginalFileName,
    long RowsImported,
    string? FileSha256);

public sealed record DashboardBreakdownDto(string Label, long Value);

public sealed record DashboardSummaryDto(
    DashboardSnapshotDto Snapshot,
    long TotalFindings,
    long CriticalFindings,
    long HighFindings,
    long AccountsWithFindings,
    long RegionsWithFindings,
    IReadOnlyList<DashboardBreakdownDto> Severity,
    IReadOnlyList<DashboardBreakdownDto> Status,
    IReadOnlyList<DashboardBreakdownDto> Regions);

public sealed record FindingRowDto(
    long SourceRecordNumber,
    string? FindingId,
    string? FindingAccount,
    string? FindingRegion,
    DateTimeOffset? CreatedAtUtc,
    string? FindingTitle,
    string? FindingType,
    string? FindingsSource,
    string? ResourceId,
    string? Severity,
    string? SourceStatus);

public sealed record DashboardFindingsPageDto(
    int Page,
    int PageSize,
    long TotalRows,
    IReadOnlyList<FindingRowDto> Items);
