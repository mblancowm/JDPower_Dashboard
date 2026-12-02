using System.Data;
using System.Text;
using AwsFindings.Api.Data;
using AwsFindings.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace AwsFindings.Api.Controllers;

[ApiController]
[Route("api/dashboard")]
public sealed class DashboardController(SqlConnectionFactory connections, IMemoryCache cache) : ControllerBase
{
    [HttpGet("{batchId:guid}/summary")]
    public async Task<ActionResult<DashboardSummaryDto>> GetSummary(
        Guid batchId,
        [FromQuery] bool includeWithinSla = false,
        CancellationToken cancellationToken = default)
    {
        if (cache.TryGetValue(CacheKey(batchId, includeWithinSla), out DashboardSummaryDto? cached) && cached is not null)
        {
            return Ok(cached);
        }

        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);

        var snapshot = await ReadSnapshotAsync(connection, batchId, cancellationToken);
        if (snapshot is null)
        {
            return NotFound(new { message = "Completed snapshot not found." });
        }

        long accountsWithFindings;
        long regionsWithFindings;
        await using (var command = new SqlCommand($"""
            SELECT
                COUNT_BIG(DISTINCT CASE WHEN {SlaScopeSql.InScopePredicate("f")} THEN f.FindingAccount END),
                COUNT_BIG(DISTINCT CASE WHEN {SlaScopeSql.InScopePredicate("f")} THEN f.FindingRegion END)
            FROM dbo.AwsFinding AS f
            WHERE f.ImportBatchId = @ImportBatchId;
            """, connection) { CommandTimeout = 300 })
        {
            AddScopeParameters(command, batchId, snapshot.SnapshotDate, includeWithinSla);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            accountsWithFindings = reader.GetInt64(0);
            regionsWithFindings = reader.GetInt64(1);
        }

        var severity = new List<DashboardBreakdownDto>();
        var status = new List<DashboardBreakdownDto>();
        var regions = new List<DashboardBreakdownDto>();

        var breakdownSql = $"""
            SELECT
                CASE
                    WHEN GROUPING(d.SeverityLabel) = 0 THEN 'Severity'
                    WHEN GROUPING(d.StatusLabel) = 0 THEN 'Status'
                    ELSE 'Region'
                END AS GroupName,
                COALESCE(
                    CASE
                        WHEN GROUPING(d.SeverityLabel) = 0 THEN d.SeverityLabel
                        WHEN GROUPING(d.StatusLabel) = 0 THEN d.StatusLabel
                        WHEN GROUPING(d.RegionLabel) = 0 THEN d.RegionLabel
                    END,
                    N'Unspecified') AS Label,
                COUNT_BIG(*) AS FindingCount
            FROM dbo.AwsFinding AS f
            CROSS APPLY (VALUES
                (NULLIF(UPPER(LTRIM(RTRIM(f.Severity))), ''),
                 NULLIF(UPPER(LTRIM(RTRIM(f.SourceStatus))), ''),
                 NULLIF(LTRIM(RTRIM(f.FindingRegion)), ''))
            ) AS d(SeverityLabel, StatusLabel, RegionLabel)
            WHERE f.ImportBatchId = @ImportBatchId AND {SlaScopeSql.InScopePredicate("f")}
            GROUP BY GROUPING SETS
                ((d.SeverityLabel), (d.StatusLabel), (d.RegionLabel));
            """;

        await using (var command = new SqlCommand(breakdownSql, connection) { CommandTimeout = 300 })
        {
            AddScopeParameters(command, batchId, snapshot.SnapshotDate, includeWithinSla);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var item = new DashboardBreakdownDto(reader.GetString(1), reader.GetInt64(2));
                switch (reader.GetString(0))
                {
                    case "Severity": severity.Add(item); break;
                    case "Status": status.Add(item); break;
                    case "Region": regions.Add(item); break;
                }
            }
        }

        var orderedSeverity = OrderSeverity(severity);
        var result = new DashboardSummaryDto(
            snapshot,
            orderedSeverity.Sum(x => x.Value),
            orderedSeverity.FirstOrDefault(x => x.Label == "CRITICAL")?.Value ?? 0,
            orderedSeverity.FirstOrDefault(x => x.Label == "HIGH")?.Value ?? 0,
            accountsWithFindings,
            regionsWithFindings,
            orderedSeverity,
            status.OrderByDescending(x => x.Value).Take(8).ToArray(),
            regions.OrderByDescending(x => x.Value).Take(8).ToArray());

        cache.Set(CacheKey(batchId, includeWithinSla), result, TimeSpan.FromMinutes(10));
        return Ok(result);
    }

    [HttpGet("{batchId:guid}/types")]
    public async Task<ActionResult<IReadOnlyList<DashboardBreakdownDto>>> GetFindingTypes(
        Guid batchId,
        [FromQuery] bool includeWithinSla = false,
        CancellationToken cancellationToken = default)
    {
        if (cache.TryGetValue(TypeCacheKey(batchId, includeWithinSla), out IReadOnlyList<DashboardBreakdownDto>? cached) && cached is not null)
        {
            return Ok(cached);
        }

        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        var snapshot = await ReadSnapshotAsync(connection, batchId, cancellationToken);
        if (snapshot is null)
        {
            return NotFound(new { message = "Completed snapshot not found." });
        }

        var types = new List<DashboardBreakdownDto>();
        await using (var command = new SqlCommand($"""
            SELECT TOP (8)
                COALESCE(NULLIF(LTRIM(RTRIM(FindingType)), N''), N'Unspecified') AS Label,
                COUNT_BIG(*) AS FindingCount
            FROM dbo.AwsFinding AS f
            WHERE f.ImportBatchId = @ImportBatchId AND {SlaScopeSql.InScopePredicate("f")}
            GROUP BY COALESCE(NULLIF(LTRIM(RTRIM(f.FindingType)), N''), N'Unspecified')
            ORDER BY COUNT_BIG(*) DESC;
            """, connection) { CommandTimeout = 300 })
        {
            AddScopeParameters(command, batchId, snapshot.SnapshotDate, includeWithinSla);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                types.Add(new DashboardBreakdownDto(reader.GetString(0), reader.GetInt64(1)));
            }
        }

        cache.Set(TypeCacheKey(batchId, includeWithinSla), types, TimeSpan.FromMinutes(10));
        return Ok(types);
    }

    [HttpGet("{batchId:guid}/findings")]
    public async Task<ActionResult<DashboardFindingsPageDto>> GetFindings(
        Guid batchId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] string? severity = null,
        [FromQuery] string? status = null,
        [FromQuery] string? region = null,
        [FromQuery] string? accountPrefix = null,
        [FromQuery] string? search = null,
        [FromQuery] bool includeWithinSla = false,
        CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, 1_000_000);
        pageSize = Math.Clamp(pageSize, 10, 100);
        severity = Clean(severity, 64);
        status = Clean(status, 64);
        region = Clean(region, 128);
        accountPrefix = Clean(accountPrefix, 32);
        search = Clean(search, 120);

        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        var snapshot = await ReadSnapshotAsync(connection, batchId, cancellationToken);
        if (snapshot is null)
        {
            return NotFound(new { message = "Completed snapshot not found." });
        }

        var where = new StringBuilder($"ImportBatchId = @ImportBatchId AND {SlaScopeSql.InScopePredicate("AwsFinding")}");
        if (severity is not null)
        {
            where.Append(severity.Equals("UNSPECIFIED", StringComparison.OrdinalIgnoreCase)
                ? " AND SeverityNormalized IS NULL"
                : " AND SeverityNormalized = @Severity");
        }
        if (status is not null)
        {
            where.Append(status.Equals("UNSPECIFIED", StringComparison.OrdinalIgnoreCase)
                ? " AND SourceStatusNormalized IS NULL"
                : " AND SourceStatusNormalized = @Status");
        }
        if (region is not null)
        {
            where.Append(region.Equals("UNSPECIFIED", StringComparison.OrdinalIgnoreCase)
                ? " AND (FindingRegion IS NULL OR LTRIM(RTRIM(FindingRegion)) = '')"
                : " AND LTRIM(RTRIM(FindingRegion)) = @Region");
        }
        if (accountPrefix is not null) where.Append(" AND FindingAccount LIKE @AccountPrefix + '%'");
        if (search is not null) where.Append(" AND (FindingTitle LIKE @SearchTerm OR FindingId LIKE @SearchTerm)");

        long totalRows;
        await using (var count = new SqlCommand($"SELECT COUNT_BIG(*) FROM dbo.AwsFinding AS AwsFinding WHERE {where};", connection) { CommandTimeout = 300 })
        {
            AddFindingParameters(count, batchId, snapshot.SnapshotDate, includeWithinSla, severity, status, region, accountPrefix, search);
            totalRows = (long)(await count.ExecuteScalarAsync(cancellationToken) ?? 0L);
        }

        var items = new List<FindingRowDto>(pageSize);
        var offset = (long)(page - 1) * pageSize;
        var rowsSql = $"""
            SELECT SourceRecordNumber, FindingId, FindingAccount, FindingRegion, CreatedAtUtc,
                   FindingTitle, FindingType, FindingsSource, ResourceId, Severity, SourceStatus
            FROM dbo.AwsFinding AS AwsFinding
            WHERE {where}
            ORDER BY SourceRecordNumber
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """;
        await using (var command = new SqlCommand(rowsSql, connection) { CommandTimeout = 300 })
        {
            AddFindingParameters(command, batchId, snapshot.SnapshotDate, includeWithinSla, severity, status, region, accountPrefix, search);
            command.Parameters.Add("@Offset", SqlDbType.BigInt).Value = offset;
            command.Parameters.Add("@PageSize", SqlDbType.Int).Value = pageSize;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new FindingRowDto(
                    reader.GetInt64(0),
                    ReadNullableString(reader, 1),
                    ReadNullableString(reader, 2),
                    ReadNullableString(reader, 3),
                    reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                    ReadNullableString(reader, 5),
                    ReadNullableString(reader, 6),
                    ReadNullableString(reader, 7),
                    ReadNullableString(reader, 8),
                    ReadNullableString(reader, 9),
                    ReadNullableString(reader, 10)));
            }
        }

        return Ok(new DashboardFindingsPageDto(page, pageSize, totalRows, items));
    }

    private static async Task<DashboardSnapshotDto?> ReadSnapshotAsync(
        SqlConnection connection, Guid batchId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT ImportBatchId, SnapshotDate, SourceScope, OriginalFileName, RowsImported, FileSha256 " +
            "FROM dbo.ImportBatch WHERE ImportBatchId = @ImportBatchId AND Status = 'Completed';", connection);
        command.Parameters.Add("@ImportBatchId", SqlDbType.UniqueIdentifier).Value = batchId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new DashboardSnapshotDto(
            reader.GetGuid(0), DateOnly.FromDateTime(reader.GetDateTime(1)), reader.GetString(2), reader.GetString(3),
            reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5).TrimEnd());
    }

    private static void AddFindingParameters(
        SqlCommand command, Guid batchId, DateOnly snapshotDate, bool includeWithinSla,
        string? severity, string? status, string? region,
        string? accountPrefix, string? search)
    {
        command.Parameters.Add("@ImportBatchId", SqlDbType.UniqueIdentifier).Value = batchId;
        command.Parameters.Add("@SnapshotDate", SqlDbType.Date).Value = snapshotDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@IncludeWithinSla", SqlDbType.Bit).Value = includeWithinSla;
        if (severity is not null && !severity.Equals("UNSPECIFIED", StringComparison.OrdinalIgnoreCase))
            command.Parameters.Add("@Severity", SqlDbType.NVarChar, 64).Value = severity.ToUpperInvariant();
        if (status is not null && !status.Equals("UNSPECIFIED", StringComparison.OrdinalIgnoreCase))
            command.Parameters.Add("@Status", SqlDbType.NVarChar, 64).Value = status.ToUpperInvariant();
        if (region is not null && !region.Equals("UNSPECIFIED", StringComparison.OrdinalIgnoreCase))
            command.Parameters.Add("@Region", SqlDbType.NVarChar, 128).Value = region;
        if (accountPrefix is not null) command.Parameters.Add("@AccountPrefix", SqlDbType.VarChar, 32).Value = accountPrefix;
        if (search is not null) command.Parameters.Add("@SearchTerm", SqlDbType.NVarChar, 242).Value = $"%{search}%";
    }

    private static IReadOnlyList<DashboardBreakdownDto> OrderSeverity(IEnumerable<DashboardBreakdownDto> values)
    {
        var order = new[] { "CRITICAL", "HIGH", "MEDIUM", "LOW", "INFORMATIONAL", "UNKNOWN", "UNSPECIFIED" };
        return values.OrderBy(x => Array.IndexOf(order, x.Label) is var index && index >= 0 ? index : int.MaxValue)
            .ThenByDescending(x => x.Value).ToArray();
    }

    private static string? Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static string? ReadNullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static void AddScopeParameters(SqlCommand command, Guid batchId, DateOnly snapshotDate, bool includeWithinSla)
    {
        command.Parameters.Add("@ImportBatchId", SqlDbType.UniqueIdentifier).Value = batchId;
        SlaScopeSql.AddParameters(command, snapshotDate, includeWithinSla);
    }

    private static string CacheKey(Guid batchId, bool includeWithinSla) => $"dashboard-summary-{batchId:N}-{includeWithinSla}";
    private static string TypeCacheKey(Guid batchId, bool includeWithinSla) => $"dashboard-types-{batchId:N}-{includeWithinSla}";
}
