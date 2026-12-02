using AwsFindings.Api.Data;
using AwsFindings.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using System.Data;
using System.Text;

namespace AwsFindings.Api.Controllers;

[ApiController]
[Route("api/analysis")]
public sealed class AnalysisController(SqlConnectionFactory connections, IMemoryCache cache) : ControllerBase
{
    private const string VulnerabilityPredicate = "FindingType LIKE N'%Vulnerabilities/CVE%'";
    private const string NetworkPredicate = "FindingType LIKE N'%Network Reachability%'";
    private const string ExposurePredicate = "FindingType LIKE N'%Exposure%'";
    private const string IdentityPredicate = "(FindingType LIKE N'%Unused Permission%' OR FindingType LIKE N'%Unused IAM%' OR FindingType LIKE N'%Credential%')";

    [HttpGet("{batchId:guid}/attack-path")]
    public async Task<ActionResult<AttackPathAnalysisDto>> GetAttackPathAnalysis(
        Guid batchId,
        [FromQuery] string? signal = "ALL",
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] bool includeWithinSla = false,
        CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, 1_000_000);
        pageSize = Math.Clamp(pageSize, 10, 100);
        signal = Clean(signal, 32)?.ToUpperInvariant() ?? "ALL";
        if (signal is not ("ALL" or "NETWORK" or "EXPOSURE" or "IDENTITY" or "VULNERABILITY"))
            signal = "ALL";

        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        var snapshot = await ReadSnapshotAsync(connection, batchId, cancellationToken);
        if (snapshot is null) return NotFound(new { message = "Completed snapshot not found." });
        var source = await ReadSourceAsync(connection, snapshot, cancellationToken);

        var cacheKey = $"analysis-attack-{batchId:N}-{includeWithinSla}";
        if (!cache.TryGetValue(cacheKey, out AttackPathMetrics? metrics) || metrics is null)
        {
            long networkSignals = 0;
            long exposureSignals = 0;
            long identitySignals = 0;
            long vulnerabilitySignals = 0;
            long allSignalRows;
            await using var command = new SqlCommand($"""
            SELECT f.FindingType, COUNT_BIG(*)
            FROM dbo.AwsFinding AS f
            WHERE f.ImportBatchId = @BatchId AND {SlaScopeSql.InScopePredicate("f")}
            GROUP BY f.FindingType;
            """, connection) { CommandTimeout = 300 };
            command.Parameters.Add("@BatchId", SqlDbType.UniqueIdentifier).Value = batchId;
            SlaScopeSql.AddParameters(command, snapshot.SnapshotDate, includeWithinSla);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            allSignalRows = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                var findingType = reader.IsDBNull(0) ? "" : reader.GetString(0);
                var count = reader.GetInt64(1);
                var network = findingType.Contains("Network Reachability", StringComparison.OrdinalIgnoreCase);
                var exposure = findingType.Contains("Exposure", StringComparison.OrdinalIgnoreCase);
                var identity = findingType.Contains("Unused Permission", StringComparison.OrdinalIgnoreCase) ||
                               findingType.Contains("Unused IAM", StringComparison.OrdinalIgnoreCase) ||
                               findingType.Contains("Credential", StringComparison.OrdinalIgnoreCase);
                var vulnerability = findingType.Contains("Vulnerabilities/CVE", StringComparison.OrdinalIgnoreCase);
                if (network) networkSignals += count;
                if (exposure) exposureSignals += count;
                if (identity) identitySignals += count;
                if (vulnerability) vulnerabilitySignals += count;
                if (network || exposure || identity || vulnerability) allSignalRows += count;
            }
            var summary = new AttackPathSummaryDto(networkSignals, exposureSignals, identitySignals, vulnerabilitySignals);
            metrics = new AttackPathMetrics(summary, allSignalRows);
            cache.Set(cacheKey, metrics, TimeSpan.FromMinutes(15));
        }
        var attackSummary = metrics.Summary;

        var predicate = signal switch
        {
            "NETWORK" => NetworkPredicate,
            "EXPOSURE" => ExposurePredicate,
            "IDENTITY" => IdentityPredicate,
            "VULNERABILITY" => VulnerabilityPredicate,
            _ => $"({NetworkPredicate} OR {ExposurePredicate} OR {IdentityPredicate} OR {VulnerabilityPredicate})"
        };
        var totalRows = signal switch
        {
            "NETWORK" => attackSummary.NetworkReachabilitySignals,
            "EXPOSURE" => attackSummary.ExposureSignals,
            "IDENTITY" => attackSummary.IdentityPermissionSignals,
            "VULNERABILITY" => attackSummary.VulnerabilitySignals,
            _ => metrics.AllSignalRows
        };

        var items = new List<AttackPathFindingDto>(pageSize);
        await using (var command = new SqlCommand($"""
            SELECT CASE
                    WHEN {NetworkPredicate} THEN N'Network reachability'
                    WHEN {ExposurePredicate} THEN N'Potential exposure or impact'
                    WHEN {IdentityPredicate} THEN N'Identity or credential posture'
                    ELSE N'Vulnerability'
                END AS SignalCategory,
                SourceRecordNumber, FindingId, FindingAccount, FindingRegion, CreatedAtUtc,
                FindingTitle, FindingType, FindingsSource, ResourceId, Severity, SourceStatus
            FROM dbo.AwsFinding AS f
            WHERE f.ImportBatchId = @BatchId AND {SlaScopeSql.InScopePredicate("f")} AND {predicate}
            ORDER BY SourceRecordNumber
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """, connection) { CommandTimeout = 300 })
        {
            command.Parameters.Add("@BatchId", SqlDbType.UniqueIdentifier).Value = batchId;
            SlaScopeSql.AddParameters(command, snapshot.SnapshotDate, includeWithinSla);
            AddPageParameters(command, page, pageSize);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                items.Add(new AttackPathFindingDto(reader.GetString(0), ReadFinding(reader, 1)));
        }

        return Ok(new AttackPathAnalysisDto(source, attackSummary, page, pageSize, totalRows, items));
    }

    [HttpGet("{batchId:guid}/sla-status")]
    public async Task<ActionResult<SlaStatusAnalysisDto>> GetSlaStatus(
        Guid batchId,
        [FromQuery] string? bucket = "ALL",
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] bool includeWithinSla = false,
        CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, 1_000_000);
        pageSize = Math.Clamp(pageSize, 10, 100);
        bucket = Clean(bucket, 24)?.ToUpperInvariant() ?? "ALL";
        if (bucket is not ("ALL" or "WITHIN" or "DUE" or "PAST" or "UNKNOWN")) bucket = "ALL";

        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        var snapshot = await ReadSnapshotAsync(connection, batchId, cancellationToken);
        if (snapshot is null) return NotFound(new { message = "Completed snapshot not found." });
        var source = await ReadSourceAsync(connection, snapshot, cancellationToken);

        var candidatesCte = $"""
            WITH Candidates AS
            (
                SELECT f.*,
                    SeverityLabel = COALESCE(NULLIF(UPPER(LTRIM(RTRIM(f.Severity))), N''), N'UNSPECIFIED'),
                    WindowDays = CASE UPPER(LTRIM(RTRIM(f.Severity)))
                        WHEN N'CRITICAL' THEN 14 WHEN N'HIGH' THEN 30
                        WHEN N'MEDIUM' THEN 90 WHEN N'LOW' THEN 90 ELSE NULL END,
                    DaysSinceCreated = CASE WHEN f.CreatedAtUtc IS NULL THEN NULL
                        ELSE DATEDIFF(day, CONVERT(date, f.CreatedAtUtc), @SnapshotDate) END
                FROM dbo.AwsFinding AS f
                WHERE f.ImportBatchId = @BatchId AND f.FindingType LIKE N'%Vulnerabilities/CVE%'
                  AND {SlaScopeSql.InScopePredicate("f")}
            ), Classified AS
            (
                SELECT *, EstimateBucket = CASE
                    WHEN WindowDays IS NULL OR DaysSinceCreated IS NULL OR DaysSinceCreated < 0 THEN N'UNKNOWN'
                    WHEN DaysSinceCreated = WindowDays THEN N'DUE'
                    WHEN DaysSinceCreated > WindowDays THEN N'PAST'
                    ELSE N'WITHIN' END
                FROM Candidates
            )
            """;

        var cacheKey = $"analysis-sla-{batchId:N}-{includeWithinSla}";
        if (!cache.TryGetValue(cacheKey, out SlaStatusSummaryDto? summary) || summary is null)
        {
            var bySeverity = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            await using var command = new SqlCommand(candidatesCte + """
            SELECT SeverityLabel, EstimateBucket, COUNT_BIG(*)
            FROM Classified
            GROUP BY SeverityLabel, EstimateBucket;
            """, connection) { CommandTimeout = 300 };
            AddSnapshotParameters(command, batchId, snapshot.SnapshotDate, includeWithinSla);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var severity = reader.GetString(0);
                var estimate = reader.GetString(1);
                var count = reader.GetInt64(2);
                if (!bySeverity.TryGetValue(severity, out var counts))
                {
                    counts = new long[4];
                    bySeverity[severity] = counts;
                }
                counts[BucketIndex(estimate)] = count;
                total += count;
            }
            var severityOrder = new[] { "CRITICAL", "HIGH", "MEDIUM", "LOW", "UNKNOWN", "INFORMATIONAL", "UNSPECIFIED" };
            var severitySummaries = bySeverity.OrderBy(x => Array.IndexOf(severityOrder, x.Key) is var i && i >= 0 ? i : int.MaxValue)
            .Select(x => new SlaSeveritySummaryDto(x.Key, x.Value[0], x.Value[1], x.Value[2], x.Value[3])).ToArray();
            summary = new SlaStatusSummaryDto(total,
                severitySummaries.Sum(x => x.WithinEstimatedWindow), severitySummaries.Sum(x => x.DueOnSnapshot),
                severitySummaries.Sum(x => x.PastEstimatedWindow), severitySummaries.Sum(x => x.UnknownOrNotEvaluated), severitySummaries);
            cache.Set(cacheKey, summary, TimeSpan.FromMinutes(15));
        }

        var totalRows = bucket switch
        {
            "WITHIN" => summary.WithinEstimatedWindow,
            "DUE" => summary.DueOnSnapshot,
            "PAST" => summary.PastEstimatedWindow,
            "UNKNOWN" => summary.UnknownOrNotEvaluated,
            _ => summary.TotalPatchCandidates
        };

        var items = new List<SlaFindingDto>(pageSize);
        await using (var command = new SqlCommand(candidatesCte + """
            SELECT EstimateBucket, DaysSinceCreated, WindowDays,
                   SourceRecordNumber, FindingId, FindingAccount, FindingRegion, CreatedAtUtc,
                   FindingTitle, FindingType, FindingsSource, ResourceId, Severity, SourceStatus
            FROM Classified
            WHERE @Bucket = N'ALL' OR EstimateBucket = @Bucket
            ORDER BY SourceRecordNumber
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """, connection) { CommandTimeout = 300 })
        {
            AddSnapshotParameters(command, batchId, snapshot.SnapshotDate, includeWithinSla);
            command.Parameters.Add("@Bucket", SqlDbType.NVarChar, 24).Value = bucket;
            AddPageParameters(command, page, pageSize);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new SlaFindingDto(ReadFinding(reader, 3),
                    reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.GetString(0)));
            }
        }

        return Ok(new SlaStatusAnalysisDto(source, summary, bucket, page, pageSize, totalRows, items));
    }

    [HttpGet("{batchId:guid}/duplicates")]
    public async Task<ActionResult<DuplicateFindingsAnalysisDto>> GetDuplicateCandidates(
        Guid batchId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, 1_000_000);
        pageSize = Math.Clamp(pageSize, 10, 100);
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        var snapshot = await ReadSnapshotAsync(connection, batchId, cancellationToken);
        if (snapshot is null) return NotFound(new { message = "Completed snapshot not found." });
        var source = await ReadSourceAsync(connection, snapshot, cancellationToken);

        const string duplicateSql = """
            WITH RepeatedIds AS
            (
                SELECT FindingId
                FROM dbo.AwsFinding
                WHERE ImportBatchId = @BatchId AND FindingId IS NOT NULL
                GROUP BY FindingId
                HAVING COUNT_BIG(*) > 1
            ), SourceRows AS
            (
                SELECT f.*,
                    ResourceHash = HASHBYTES('SHA2_256', CONVERT(varbinary(max), COALESCE(f.ResourceId, N'')))
                FROM dbo.AwsFinding AS f
                INNER JOIN RepeatedIds AS r ON r.FindingId = f.FindingId
                WHERE f.ImportBatchId = @BatchId
                UNION ALL
                SELECT f.*,
                    ResourceHash = HASHBYTES('SHA2_256', CONVERT(varbinary(max), COALESCE(f.ResourceId, N'')))
                FROM dbo.AwsFinding AS f
                WHERE f.ImportBatchId = @BatchId AND f.FindingId IS NULL
            ), DuplicateGroups AS
            (
                SELECT FindingId, FindingAccount, FindingRegion, CreatedAtUtc, FindingTitle, FindingType,
                       FindingsSource, Severity, SourceStatus, ResourceHash,
                       DuplicateRecordCount = COUNT_BIG(*),
                       FirstSourceRecordNumber = MIN(SourceRecordNumber),
                       MemberSourceRecordNumbers = STRING_AGG(CONVERT(nvarchar(max), SourceRecordNumber), N',')
                           WITHIN GROUP (ORDER BY SourceRecordNumber)
                FROM SourceRows
                GROUP BY FindingId, FindingAccount, FindingRegion, CreatedAtUtc, FindingTitle, FindingType,
                         FindingsSource, Severity, SourceStatus, ResourceHash
                HAVING COUNT_BIG(*) > 1
            ), CountedGroups AS
            (
                SELECT *, TotalGroups = COUNT_BIG(*) OVER (),
                       ExtraSourceRecords = SUM(DuplicateRecordCount - 1) OVER ()
                FROM DuplicateGroups
            )
            SELECT g.FindingId, g.FindingAccount, g.FindingRegion, g.CreatedAtUtc, g.FindingTitle, g.FindingType,
                   g.FindingsSource, g.Severity, g.SourceStatus, g.DuplicateRecordCount, g.FirstSourceRecordNumber,
                   g.MemberSourceRecordNumbers, g.TotalGroups, g.ExtraSourceRecords, f.ResourceId
            FROM CountedGroups AS g
            INNER JOIN dbo.AwsFinding AS f
                ON f.ImportBatchId = @BatchId AND f.SourceRecordNumber = g.FirstSourceRecordNumber
            ORDER BY g.DuplicateRecordCount DESC, g.FirstSourceRecordNumber
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """;

        var items = new List<DuplicateCandidateDto>(pageSize);
        long totalGroups = 0;
        long extraRecords = 0;
        await using (var command = new SqlCommand(duplicateSql, connection) { CommandTimeout = 240 })
        {
            command.Parameters.Add("@BatchId", SqlDbType.UniqueIdentifier).Value = batchId;
            AddPageParameters(command, page, pageSize);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                totalGroups = reader.GetInt64(12);
                extraRecords = reader.GetInt64(13);
                var row = new FindingRowDto(
                    reader.GetInt64(10), ReadNullableString(reader, 0), ReadNullableString(reader, 1),
                    ReadNullableString(reader, 2), reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                    ReadNullableString(reader, 4), ReadNullableString(reader, 5), ReadNullableString(reader, 6),
                    ReadNullableString(reader, 14), ReadNullableString(reader, 7), ReadNullableString(reader, 8));
                var keyInput = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(0, 9).Append(14)
                    .Select(i => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)));
                var candidateKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(keyInput))).ToLowerInvariant();
                items.Add(new DuplicateCandidateDto(candidateKey, reader.GetInt64(9), reader.GetInt64(10),
                    reader.GetString(11), row));
            }
        }

        return Ok(new DuplicateFindingsAnalysisDto(source, totalGroups, extraRecords, page, pageSize, totalGroups, items));
    }

    private static async Task<DashboardSnapshotDto?> ReadSnapshotAsync(SqlConnection connection, Guid batchId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT ImportBatchId, SnapshotDate, SourceScope, OriginalFileName, RowsImported, FileSha256 " +
            "FROM dbo.ImportBatch WHERE ImportBatchId = @BatchId AND Status = 'Completed';", connection);
        command.Parameters.Add("@BatchId", SqlDbType.UniqueIdentifier).Value = batchId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new DashboardSnapshotDto(reader.GetGuid(0), DateOnly.FromDateTime(reader.GetDateTime(1)), reader.GetString(2),
                reader.GetString(3), reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5).TrimEnd())
            : null;
    }

    private static async Task<AnalysisSourceDto> ReadSourceAsync(SqlConnection connection, DashboardSnapshotDto snapshot, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT TOP (1) SnapshotDate, OriginalFileName, RowsImported FROM dbo.WorkbookImportBatch " +
            "WHERE SnapshotDate = @SnapshotDate AND Status = 'Completed' ORDER BY CreatedAtUtc DESC;", connection);
        command.Parameters.Add("@SnapshotDate", SqlDbType.Date).Value = snapshot.SnapshotDate.ToDateTime(TimeOnly.MinValue);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var workbook = await reader.ReadAsync(cancellationToken)
            ? new WorkbookContextDto(true, DateOnly.FromDateTime(reader.GetDateTime(0)), reader.GetString(1), reader.GetInt64(2))
            : new WorkbookContextDto(false, null, null, 0);
        return new AnalysisSourceDto(snapshot, workbook);
    }

    private static FindingRowDto ReadFinding(SqlDataReader reader, int start) => new(
        reader.GetInt64(start), ReadNullableString(reader, start + 1), ReadNullableString(reader, start + 2),
        ReadNullableString(reader, start + 3), reader.IsDBNull(start + 4) ? null : reader.GetFieldValue<DateTimeOffset>(start + 4),
        ReadNullableString(reader, start + 5), ReadNullableString(reader, start + 6), ReadNullableString(reader, start + 7),
        ReadNullableString(reader, start + 8), ReadNullableString(reader, start + 9), ReadNullableString(reader, start + 10));

    private static void AddSnapshotParameters(SqlCommand command, Guid batchId, DateOnly snapshotDate, bool includeWithinSla)
    {
        command.Parameters.Add("@BatchId", SqlDbType.UniqueIdentifier).Value = batchId;
        SlaScopeSql.AddParameters(command, snapshotDate, includeWithinSla);
    }

    private static void AddPageParameters(SqlCommand command, int page, int pageSize)
    {
        command.Parameters.Add("@Offset", SqlDbType.BigInt).Value = (long)(page - 1) * pageSize;
        command.Parameters.Add("@PageSize", SqlDbType.Int).Value = pageSize;
    }

    private static int BucketIndex(string bucket) => bucket switch
    {
        "WITHIN" => 0, "DUE" => 1, "PAST" => 2, _ => 3
    };

    private static string? Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static string? ReadNullableString(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private sealed record AttackPathMetrics(AttackPathSummaryDto Summary, long AllSignalRows);
}
