using System.Data;
using Microsoft.Data.SqlClient;

namespace AwsFindings.Api.Data;

internal static class SlaScopeSql
{
    public static string InScopePredicate(string alias) =>
        $"(@IncludeWithinSla = 1 OR NOT ({WithinWindowPredicate(alias)}))";

    public static string WithinWindowPredicate(string alias) => $"""
        CASE WHEN {alias}.FindingType LIKE N'%Vulnerabilities/CVE%'
              AND {alias}.CreatedAtUtc IS NOT NULL
              AND DATEDIFF(day, CONVERT(date, {alias}.CreatedAtUtc), @SnapshotDate) >= 0
              AND DATEDIFF(day, CONVERT(date, {alias}.CreatedAtUtc), @SnapshotDate) <
                  CASE UPPER(LTRIM(RTRIM({alias}.Severity)))
                      WHEN N'CRITICAL' THEN 14 WHEN N'HIGH' THEN 30
                      WHEN N'MEDIUM' THEN 90 WHEN N'LOW' THEN 90 ELSE NULL END
             THEN 1 ELSE 0 END = 1
        """;

    public static void AddParameters(SqlCommand command, DateOnly snapshotDate, bool includeWithinSla)
    {
        command.Parameters.Add("@SnapshotDate", SqlDbType.Date).Value = snapshotDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@IncludeWithinSla", SqlDbType.Bit).Value = includeWithinSla;
    }
}
