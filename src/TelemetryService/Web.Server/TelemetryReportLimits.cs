using UsageReporting;

namespace Web;

internal static class TelemetryReportLimits
{
    private const int MaxTables = 1024;
    private const long MaxRowsPerTable = 1_000_000_000_000L;
    private const decimal MaxSpacePerTableMB = 1_000_000_000m;

    public static bool Accepts(AnonUsageStatsModel report)
    {
        // Never allow a legacy upload to address a signed client's current record or history.
        return (report.UploadProtocolVersion == SignedTelemetry.Version
                ? report.AnonClientId is { Length: 67 } signed && signed.StartsWith("v2-", StringComparison.Ordinal)
                : report.AnonClientId is { Length: 32 or 64 } id && id.All(char.IsAsciiHexDigit))
            && (report.TableStats is null
                || (report.TableStats.Count <= MaxTables && report.TableStats.All(IsValidTable)));
    }

    public static IEnumerable<AnonUsageStatsModel.TableStat> ReadStoredTables(AnonUsageStatsModel report) =>
        report.TableStats is { Count: <= MaxTables } tables ? tables.Where(IsValidTable) : [];

    private static bool IsValidTable(AnonUsageStatsModel.TableStat? table) =>
        table is not null && !string.IsNullOrEmpty(table.TableName)
            && table.Rows is >= 0 and <= MaxRowsPerTable
            && table.TotalSpaceMB is >= 0 and <= MaxSpacePerTableMB;
}
