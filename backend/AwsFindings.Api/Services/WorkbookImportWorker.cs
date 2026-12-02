using System.Data;
using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using AwsFindings.Api.Data;
using Microsoft.Data.SqlClient;

namespace AwsFindings.Api.Services;

public sealed class WorkbookImportWorker(
    WorkbookImportQueue queue,
    SqlConnectionFactory connections,
    ILogger<WorkbookImportWorker> logger) : BackgroundService
{
    private const long MaxExpandedBytes = 2L * 1024 * 1024 * 1024;
    private const int RowsPerBatch = 2_000;
    private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace OfficeRelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverPendingImportsAsync(stoppingToken);

        await foreach (var batchId in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ImportAsync(batchId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Unhandled failure while importing workbook {WorkbookImportBatchId}", batchId);
            }
        }
    }

    private async Task RecoverPendingImportsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = connections.Create();
            await connection.OpenAsync(cancellationToken);
            await using (var recoverReceiving = new SqlCommand(
                "UPDATE dbo.WorkbookImportBatch SET Status = 'Failed', " +
                "FailureMessage = N'Upload did not finish before the application stopped. Upload the source workbook again.', " +
                "CompletedAtUtc = SYSUTCDATETIME() WHERE Status = 'Receiving';", connection))
            {
                await recoverReceiving.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var command = new SqlCommand(
                "SELECT WorkbookImportBatchId FROM dbo.WorkbookImportBatch " +
                "WHERE Status IN ('Queued', 'Importing') ORDER BY CreatedAtUtc;", connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var pending = new List<Guid>();
            while (await reader.ReadAsync(cancellationToken)) pending.Add(reader.GetGuid(0));
            await reader.DisposeAsync();

            foreach (var batchId in pending) await queue.EnqueueAsync(batchId, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not recover pending workbook imports at startup.");
        }
    }

    private async Task ImportAsync(Guid batchId, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);

        string filePath;
        string status;
        await using (var command = new SqlCommand(
            "SELECT StoragePath, Status FROM dbo.WorkbookImportBatch WHERE WorkbookImportBatchId = @BatchId;", connection))
        {
            command.Parameters.AddWithValue("@BatchId", batchId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return;
            filePath = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            status = reader.GetString(1);
        }

        if (status == "Completed") return;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            await FailAsync(connection, batchId, "The retained workbook file is missing.", cancellationToken);
            return;
        }

        await using (var reset = new SqlCommand(
            "DELETE FROM dbo.WorkbookSheet WHERE WorkbookImportBatchId = @BatchId; " +
            "UPDATE dbo.WorkbookImportBatch SET Status = 'Importing', StartedAtUtc = SYSUTCDATETIME(), " +
            "CompletedAtUtc = NULL, FailureMessage = NULL, WorksheetsRead = 0, RowsImported = 0 " +
            "WHERE WorkbookImportBatchId = @BatchId;", connection))
        {
            reset.Parameters.AddWithValue("@BatchId", batchId);
            await reset.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            using var archive = ZipFile.OpenRead(filePath);
            var expandedBytes = archive.Entries.Sum(entry => entry.Length);
            if (expandedBytes > MaxExpandedBytes)
                throw new InvalidDataException("The workbook expands beyond the 2 GiB processing limit.");

            var descriptors = ReadSheetDescriptors(archive);
            if (descriptors.Count == 0) throw new InvalidDataException("The workbook does not contain any worksheets.");

            var sharedStrings = await ReadSharedStringsAsync(archive, cancellationToken);
            long totalRows = 0;
            var sheetsRead = 0;

            foreach (var descriptor in descriptors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sheetEntry = archive.GetEntry(descriptor.Path)
                    ?? throw new InvalidDataException($"Worksheet '{descriptor.Name}' is missing from the workbook.");
                var sheetId = await CreateSheetAsync(connection, batchId, descriptor.Ordinal, descriptor.Name, cancellationToken);
                long sheetRows = 0;
                var firstPopulatedRowNumber = (int?)null;
                var firstPopulatedRowJson = (string?)null;
                var buffer = CreateRowTable();

                using (var sheetStream = sheetEntry.Open())
                using (var reader = XmlReader.Create(sheetStream, SecureReaderSettings()))
                {
                    var fallbackRowNumber = 0;
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "row") continue;

                        using var rowReader = reader.ReadSubtree();
                        var rowElement = XElement.Load(rowReader, LoadOptions.None);
                        fallbackRowNumber++;
                        var rowNumber = int.TryParse(rowElement.Attribute("r")?.Value, out var parsedRow)
                            ? parsedRow : fallbackRowNumber;
                        var values = ReadRow(rowElement, sharedStrings);
                        if (values.Count == 0 || values.All(string.IsNullOrEmpty)) continue;

                        if (firstPopulatedRowNumber is null)
                        {
                            firstPopulatedRowNumber = rowNumber;
                            firstPopulatedRowJson = JsonSerializer.Serialize(values);
                            await SetFirstPopulatedRowAsync(connection, sheetId, rowNumber, firstPopulatedRowJson, cancellationToken);
                        }

                        buffer.Rows.Add(sheetId, rowNumber, JsonSerializer.Serialize(values));
                        sheetRows++;
                        totalRows++;

                        if (buffer.Rows.Count >= RowsPerBatch)
                        {
                            await WriteRowsAsync(connection, buffer, cancellationToken);
                            buffer.Clear();
                            await UpdateProgressAsync(connection, batchId, sheetId, sheetRows, totalRows, cancellationToken);
                        }
                    }
                }

                if (buffer.Rows.Count > 0) await WriteRowsAsync(connection, buffer, cancellationToken);
                await UpdateProgressAsync(connection, batchId, sheetId, sheetRows, totalRows, cancellationToken);
                sheetsRead++;

                await using var sheetProgress = new SqlCommand(
                    "UPDATE dbo.WorkbookImportBatch SET WorksheetsRead = @WorksheetsRead WHERE WorkbookImportBatchId = @BatchId;", connection);
                sheetProgress.Parameters.AddWithValue("@WorksheetsRead", sheetsRead);
                sheetProgress.Parameters.AddWithValue("@BatchId", batchId);
                await sheetProgress.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var complete = new SqlCommand(
                "UPDATE dbo.WorkbookImportBatch SET Status = 'Completed', WorksheetsRead = @WorksheetsRead, " +
                "RowsImported = @RowsImported, CompletedAtUtc = SYSUTCDATETIME(), FailureMessage = NULL " +
                "WHERE WorkbookImportBatchId = @BatchId;", connection);
            complete.Parameters.AddWithValue("@WorksheetsRead", sheetsRead);
            complete.Parameters.AddWithValue("@RowsImported", totalRows);
            complete.Parameters.AddWithValue("@BatchId", batchId);
            await complete.ExecuteNonQueryAsync(cancellationToken);
            logger.LogInformation("Imported {RowsImported} workbook rows across {WorksheetsRead} sheets for {BatchId}",
                totalRows, sheetsRead, batchId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var message = exception is InvalidDataException or XmlException or IOException
                ? exception.Message
                : "The workbook import could not be completed. Check the workbook format and database connection.";
            await FailAsync(connection, batchId, message, cancellationToken);
            logger.LogError(exception, "Workbook import {BatchId} failed", batchId);
        }
    }

    private static List<SheetDescriptor> ReadSheetDescriptors(ZipArchive archive)
    {
        var workbookEntry = archive.GetEntry("xl/workbook.xml")
            ?? throw new InvalidDataException("The file is not a supported .xlsx workbook.");
        var relationsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels")
            ?? throw new InvalidDataException("The workbook is missing its worksheet map.");
        XDocument workbook;
        XDocument relations;
        using (var stream = workbookEntry.Open()) workbook = XDocument.Load(stream, LoadOptions.None);
        using (var stream = relationsEntry.Open()) relations = XDocument.Load(stream, LoadOptions.None);

        var targets = relations.Root?.Elements(PackageRelNs + "Relationship")
            .Where(element => !string.Equals((string?)element.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase))
            .Where(element => element.Attribute("Id") is not null && element.Attribute("Target") is not null)
            .ToDictionary(element => (string)element.Attribute("Id")!, element => (string)element.Attribute("Target")!, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);

        var result = new List<SheetDescriptor>();
        foreach (var sheet in workbook.Descendants(MainNs + "sheet"))
        {
            var name = (string?)sheet.Attribute("name");
            var relationId = (string?)sheet.Attribute(OfficeRelNs + "id");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(relationId) || !targets.TryGetValue(relationId, out var target))
                continue;
            result.Add(new SheetDescriptor(name, result.Count + 1, ResolveWorksheetPath(target)));
        }

        return result;
    }

    private static string ResolveWorksheetPath(string target)
    {
        var segments = new List<string>();
        var rooted = target.StartsWith("/", StringComparison.Ordinal);
        if (!rooted) segments.Add("xl");
        foreach (var segment in target.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (segments.Count == 0) throw new InvalidDataException("A worksheet path escapes the workbook archive.");
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(segment);
        }
        var path = string.Join('/', segments);
        if (!path.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The workbook uses an unsupported worksheet location.");
        return path;
    }

    private static async Task<List<string>> ReadSharedStringsAsync(ZipArchive archive, CancellationToken cancellationToken)
    {
        var entry = archive.GetEntry("xl/sharedStrings.xml");
        var values = new List<string>();
        if (entry is null) return values;

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, SecureReaderSettings());
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "si") continue;
            using var itemReader = reader.ReadSubtree();
            var item = XElement.Load(itemReader, LoadOptions.None);
            values.Add(string.Concat(item.Descendants(MainNs + "t").Select(text => text.Value)));
        }
        await Task.CompletedTask;
        return values;
    }

    private static List<string?> ReadRow(XElement row, IReadOnlyList<string> sharedStrings)
    {
        var cells = new SortedDictionary<int, string?>();
        foreach (var cell in row.Elements(MainNs + "c"))
        {
            var index = ColumnIndex((string?)cell.Attribute("r"));
            if (index < 0 || index >= 16_384) continue;
            var type = (string?)cell.Attribute("t");
            string? value;
            if (type == "inlineStr")
            {
                value = string.Concat(cell.Descendants(MainNs + "t").Select(text => text.Value));
            }
            else
            {
                value = cell.Element(MainNs + "v")?.Value;
                if (type == "s" && int.TryParse(value, out var sharedIndex))
                    value = sharedIndex >= 0 && sharedIndex < sharedStrings.Count ? sharedStrings[sharedIndex] : null;
                else if (type == "b")
                    value = value == "1" ? "true" : value == "0" ? "false" : value;
            }
            cells[index] = value;
        }

        if (cells.Count == 0) return [];
        var values = Enumerable.Repeat<string?>(null, cells.Keys.Max() + 1).ToList();
        foreach (var (index, value) in cells) values[index] = value;
        return values;
    }

    private static int ColumnIndex(string? cellReference)
    {
        if (string.IsNullOrWhiteSpace(cellReference)) return -1;
        var index = 0;
        var letters = 0;
        foreach (var character in cellReference)
        {
            if (!char.IsLetter(character)) break;
            index = (index * 26) + (char.ToUpperInvariant(character) - 'A' + 1);
            letters++;
        }
        return letters == 0 ? -1 : index - 1;
    }

    private static XmlReaderSettings SecureReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreWhitespace = true,
        MaxCharactersInDocument = MaxExpandedBytes
    };

    private static async Task<int> CreateSheetAsync(SqlConnection connection, Guid batchId, int ordinal,
        string sheetName, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "INSERT INTO dbo.WorkbookSheet (WorkbookImportBatchId, SheetOrdinal, SheetName) " +
            "VALUES (@BatchId, @Ordinal, @SheetName); SELECT CAST(SCOPE_IDENTITY() AS int);", connection);
        command.Parameters.AddWithValue("@BatchId", batchId);
        command.Parameters.AddWithValue("@Ordinal", ordinal);
        command.Parameters.AddWithValue("@SheetName", sheetName.Length > 128 ? sheetName[..128] : sheetName);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task SetFirstPopulatedRowAsync(SqlConnection connection, int sheetId, int rowNumber,
        string rowJson, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "UPDATE dbo.WorkbookSheet SET FirstPopulatedRowNumber = @RowNumber, FirstPopulatedRowJson = @RowJson WHERE WorkbookSheetId = @SheetId;", connection);
        command.Parameters.AddWithValue("@RowNumber", rowNumber);
        command.Parameters.Add("@RowJson", SqlDbType.NVarChar, -1).Value = rowJson;
        command.Parameters.AddWithValue("@SheetId", sheetId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DataTable CreateRowTable()
    {
        var table = new DataTable();
        table.Columns.Add("WorkbookSheetId", typeof(int));
        table.Columns.Add("SourceRowNumber", typeof(int));
        table.Columns.Add("RowJson", typeof(string));
        return table;
    }

    private static async Task WriteRowsAsync(SqlConnection connection, DataTable rows, CancellationToken cancellationToken)
    {
        using var bulk = new SqlBulkCopy(connection)
        {
            DestinationTableName = "dbo.WorkbookSheetRow",
            BatchSize = RowsPerBatch,
            BulkCopyTimeout = 180
        };
        bulk.ColumnMappings.Add("WorkbookSheetId", "WorkbookSheetId");
        bulk.ColumnMappings.Add("SourceRowNumber", "SourceRowNumber");
        bulk.ColumnMappings.Add("RowJson", "RowJson");
        await bulk.WriteToServerAsync(rows, DataRowState.Added, cancellationToken);
    }

    private static async Task UpdateProgressAsync(SqlConnection connection, Guid batchId, int sheetId,
        long sheetRows, long totalRows, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "UPDATE dbo.WorkbookSheet SET RowsImported = @SheetRows WHERE WorkbookSheetId = @SheetId; " +
            "UPDATE dbo.WorkbookImportBatch SET RowsImported = @TotalRows WHERE WorkbookImportBatchId = @BatchId;", connection);
        command.Parameters.AddWithValue("@SheetRows", sheetRows);
        command.Parameters.AddWithValue("@SheetId", sheetId);
        command.Parameters.AddWithValue("@TotalRows", totalRows);
        command.Parameters.AddWithValue("@BatchId", batchId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task FailAsync(SqlConnection connection, Guid batchId, string message,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "UPDATE dbo.WorkbookImportBatch SET Status = 'Failed', FailureMessage = @Message, " +
            "CompletedAtUtc = SYSUTCDATETIME() WHERE WorkbookImportBatchId = @BatchId;", connection);
        command.Parameters.Add("@Message", SqlDbType.NVarChar, 2000).Value = message.Length > 2000 ? message[..2000] : message;
        command.Parameters.AddWithValue("@BatchId", batchId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record SheetDescriptor(string Name, int Ordinal, string Path);
}
