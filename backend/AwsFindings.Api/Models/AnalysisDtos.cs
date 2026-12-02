namespace AwsFindings.Api.Models;

public sealed record WorkbookContextDto(
    bool Available,
    DateOnly? SnapshotDate,
    string? OriginalFileName,
    long RowsImported);

public sealed record AnalysisSourceDto(
    DashboardSnapshotDto Snapshot,
    WorkbookContextDto WorkbookContext);

public sealed record AttackPathSummaryDto(
    long NetworkReachabilitySignals,
    long ExposureSignals,
    long IdentityPermissionSignals,
    long VulnerabilitySignals);

public sealed record AttackPathFindingDto(string SignalCategory, FindingRowDto Finding);

public sealed record AttackPathAnalysisDto(
    AnalysisSourceDto Source,
    AttackPathSummaryDto Summary,
    int Page,
    int PageSize,
    long TotalRows,
    IReadOnlyList<AttackPathFindingDto> Items);

public sealed record SlaSeveritySummaryDto(
    string Severity,
    long WithinEstimatedWindow,
    long DueOnSnapshot,
    long PastEstimatedWindow,
    long UnknownOrNotEvaluated);

public sealed record SlaStatusSummaryDto(
    long TotalPatchCandidates,
    long WithinEstimatedWindow,
    long DueOnSnapshot,
    long PastEstimatedWindow,
    long UnknownOrNotEvaluated,
    IReadOnlyList<SlaSeveritySummaryDto> BySeverity);

public sealed record SlaFindingDto(
    FindingRowDto Finding,
    int? DaysSinceCreated,
    int? EstimatedWindowDays,
    string EstimateBucket);

public sealed record SlaStatusAnalysisDto(
    AnalysisSourceDto Source,
    SlaStatusSummaryDto Summary,
    string BucketFilter,
    int Page,
    int PageSize,
    long TotalRows,
    IReadOnlyList<SlaFindingDto> Items);

public sealed record DuplicateCandidateDto(
    string CandidateKey,
    long DuplicateRecordCount,
    long FirstSourceRecordNumber,
    string MemberSourceRecordNumbers,
    FindingRowDto Representative);

public sealed record DuplicateFindingsAnalysisDto(
    AnalysisSourceDto Source,
    long CandidateGroups,
    long ExtraSourceRecords,
    int Page,
    int PageSize,
    long TotalRows,
    IReadOnlyList<DuplicateCandidateDto> Items);
