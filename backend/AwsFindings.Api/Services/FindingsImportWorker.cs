using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.VisualBasic.FileIO;
using AwsFindings.Api.Data;

namespace AwsFindings.Api.Services;

public sealed class FindingsImportWorker(
    ImportQueue queue,
    SqlConnectionFactory connections,
    ILogger<FindingsImportWorker> logger) : BackgroundService
{
    private const int BulkBatchSize = 25_000;
    private static readonly string[] RequiredHeaders =
    [
        "Finding account", "Finding region", "Created at", "Finding title", "Finding type",
        "Findings source", "Resource ID", "Severity", "Status"
    ];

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
                logger.LogError(exception, "Unhandled failure while importing batch {ImportBatchId}", batchId);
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
                "UPDATE dbo.ImportBatch SET Status = 'Failed', " +
                "FailureMessage = N'Upload did not finish before the application stopped. Upload the source file again.', " +
                "CompletedAtUtc = SYSUTCDATETIME() WHERE Status = 'Receiving';", connection))
            {
                await recoverReceiving.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var command = new SqlCommand(
                "SELECT ImportBatchId FROM dbo.ImportBatch WHERE Status IN ('Queued', 'Importing') ORDER BY CreatedAtUtc;",
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var pending = new List<Guid>();
            while (await reader.ReadAsync(cancellationToken))
            {
                pending.Add(reader.GetGuid(0));
            }

            await reader.DisposeAsync();
            foreach (var batchId in pending)
            {
                await queue.EnqueueAsync(batchId, cancellationToken);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not recover pending AWS finding imports at startup.");
        }
    }

    private async Task ImportAsync(Guid batchId, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);

        string storagePath;
        string currentStatus;
        await using (var loadCommand = new SqlCommand(
            "SELECT StoragePath, Status FROM dbo.ImportBatch WHERE ImportBatchId = @ImportBatchId;", connection))
        {
            loadCommand.Parameters.AddWithValue("@ImportBatchId", batchId);
            await using var reader = await loadCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                logger.LogWarning("Import batch {ImportBatchId} no longer exists.", batchId);
                return;
            }

            storagePath = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            currentStatus = reader.GetString(1);
        }

        if (currentStatus == "Completed") return;

        var filePaths = Directory.Exists(storagePath)
            ? Directory.GetFiles(storagePath, "*.csv").OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray()
            : File.Exists(storagePath) ? [storagePath] : [];
        if (filePaths.Length == 0)
        {
            await FailAsync(connection, batchId, null, "SOURCE_FILE_MISSING", "The retained upload file is missing.", 0, cancellationToken);
            return;
        }

        await using (var startCommand = new SqlCommand(
            "DELETE FROM dbo.AwsFinding WHERE ImportBatchId = @ImportBatchId; " +
            "DELETE FROM dbo.ImportError WHERE ImportBatchId = @ImportBatchId; " +
            "UPDATE dbo.ImportBatch SET Status = 'Importing', StartedAtUtc = SYSUTCDATETIME(), " +
            "CompletedAtUtc = NULL, FailureMessage = NULL, RecordsRead = 0, RowsImported = 0, RecordsRejected = 0 " +
            "WHERE ImportBatchId = @ImportBatchId;", connection))
        {
            startCommand.Parameters.AddWithValue("@ImportBatchId", batchId);
            await startCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        long recordsRead = 0;
        long rowsImported = 0;
        long currentRecordNumber = 1;
        string? profile = null;

        try
        {
            var rows = CreateImportTable();
            foreach (var filePath in filePaths)
            {
                using var parser = new TextFieldParser(filePath, Encoding.UTF8, detectEncoding: true)
                {
                    TextFieldType = FieldType.Delimited,
                    HasFieldsEnclosedInQuotes = true,
                    TrimWhiteSpace = false
                };
                parser.SetDelimiters(",");

                var headers = parser.ReadFields();
                if (headers is null || headers.Length == 0)
                {
                    throw new CsvImportException(1, "The CSV has no header row.");
                }

                var headerMap = BuildHeaderMap(headers);
                foreach (var required in RequiredHeaders)
                {
                    if (!headerMap.ContainsKey(required))
                    {
                        throw new CsvImportException(1, $"Required column '{required}' is missing.");
                    }
                }

                var hasFindingId = headerMap.ContainsKey("Finding ID");
                profile = filePaths.Length > 1 ? "AWS-Multi-CSV" : hasFindingId ? "AWS-10-column" : "AWS-9-column";

                while (!parser.EndOfData)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string[]? fields;
                    try
                    {
                        fields = parser.ReadFields();
                    }
                    catch (MalformedLineException exception)
                    {
                        throw new CsvImportException(currentRecordNumber + 1, "Malformed CSV quoting or field data.", exception);
                    }

                    if (fields is null)
                    {
                        continue;
                    }

                    currentRecordNumber++;
                    if (fields.Length != headers.Length)
                    {
                        throw new CsvImportException(currentRecordNumber,
                            $"Record has {fields.Length} fields; the header has {headers.Length}.");
                    }

                    var createdAtText = Get(fields, headerMap, "Created at");
                    object createdAt = DBNull.Value;
                    if (!string.IsNullOrWhiteSpace(createdAtText))
                    {
                        if (!DateTimeOffset.TryParse(createdAtText, CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDate))
                        {
                            throw new CsvImportException(currentRecordNumber, "Created at is not a valid timestamp.");
                        }

                        createdAt = parsedDate;
                    }

                    rows.Rows.Add(
                        batchId,
                        currentRecordNumber,
                        DbNullIfEmpty(GetOptional(fields, headerMap, "Finding ID")),
                        DbNullIfEmpty(Get(fields, headerMap, "Finding account")?.Trim()),
                        DbNullIfEmpty(Get(fields, headerMap, "Finding region")),
                        createdAt,
                        DbNullIfEmpty(Get(fields, headerMap, "Finding title")),
                        DbNullIfEmpty(Get(fields, headerMap, "Finding type")),
                        DbNullIfEmpty(Get(fields, headerMap, "Findings source")),
                        DbNullIfEmpty(Get(fields, headerMap, "Resource ID")),
                        DbNullIfEmpty(Get(fields, headerMap, "Severity")),
                        DbNullIfEmpty(Get(fields, headerMap, "Status")));

                    recordsRead++;
                    if (rows.Rows.Count >= BulkBatchSize)
                    {
                        await WriteBatchAsync(connection, rows, cancellationToken);
                        rowsImported += rows.Rows.Count;
                        rows.Clear();
                        await UpdateProgressAsync(connection, batchId, recordsRead, rowsImported, profile, cancellationToken);
                    }
                }

            }

            if (rows.Rows.Count > 0)
            {
                await WriteBatchAsync(connection, rows, cancellationToken);
                rowsImported += rows.Rows.Count;
            }

            await using var completeCommand = new SqlCommand(
                "UPDATE dbo.ImportBatch SET Status = 'Completed', SchemaProfile = @SchemaProfile, " +
                "RecordsRead = @RecordsRead, RowsImported = @RowsImported, RecordsRejected = 0, " +
                "CompletedAtUtc = SYSUTCDATETIME(), FailureMessage = NULL WHERE ImportBatchId = @ImportBatchId;",
                connection);
            completeCommand.Parameters.AddWithValue("@SchemaProfile", profile ?? "Unknown");
            completeCommand.Parameters.AddWithValue("@RecordsRead", recordsRead);
            completeCommand.Parameters.AddWithValue("@RowsImported", rowsImported);
            completeCommand.Parameters.AddWithValue("@ImportBatchId", batchId);
            await completeCommand.ExecuteNonQueryAsync(cancellationToken);
            logger.LogInformation("Imported {RowsImported} rows from batch {ImportBatchId}", rowsImported, batchId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var failure = exception is CsvImportException csvException
                ? csvException.Message
                : "The import could not be completed. Check the CSV format and database connection.";
            var errorCode = exception is CsvImportException ? "CSV_VALIDATION_FAILED" : "IMPORT_FAILED";
            var errorRecord = exception is CsvImportException error ? error.SourceRecordNumber : currentRecordNumber;
            await FailAsync(connection, batchId, errorRecord, errorCode, failure, recordsRead, cancellationToken);
            logger.LogError(exception, "Import batch {ImportBatchId} failed at record {RecordNumber}", batchId, errorRecord);
        }
    }

    private static Dictionary<string, int> BuildHeaderMap(string[] headers)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < headers.Length; index++)
        {
            var normalized = headers[index].Trim().TrimStart('\uFEFF');
            if (!result.TryAdd(normalized, index))
            {
                throw new CsvImportException(1, $"Duplicate column '{normalized}' was found.");
            }
        }

        return result;
    }

    private static string? Get(string[] fields, Dictionary<string, int> headerMap, string header) =>
        headerMap.TryGetValue(header, out var index) && index < fields.Length ? fields[index] : null;

    private static string? GetOptional(string[] fields, Dictionary<string, int> headerMap, string header) =>
        Get(fields, headerMap, header);

    private static object DbNullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? DBNull.Value : value;

    private static DataTable CreateImportTable()
    {
        var table = new DataTable();
        table.Columns.Add("ImportBatchId", typeof(Guid));
        table.Columns.Add("SourceRecordNumber", typeof(long));
        table.Columns.Add("FindingId", typeof(string));
        table.Columns.Add("FindingAccount", typeof(string));
        table.Columns.Add("FindingRegion", typeof(string));
        table.Columns.Add("CreatedAtUtc", typeof(DateTimeOffset));
        table.Columns.Add("FindingTitle", typeof(string));
        table.Columns.Add("FindingType", typeof(string));
        table.Columns.Add("FindingsSource", typeof(string));
        table.Columns.Add("ResourceId", typeof(string));
        table.Columns.Add("Severity", typeof(string));
        table.Columns.Add("SourceStatus", typeof(string));
        return table;
    }

    private static async Task WriteBatchAsync(SqlConnection connection, DataTable rows, CancellationToken cancellationToken)
    {
        using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.TableLock, null)
        {
            DestinationTableName = "dbo.AwsFinding",
            BatchSize = BulkBatchSize,
            BulkCopyTimeout = 0,
            EnableStreaming = true
        };

        foreach (DataColumn column in rows.Columns)
        {
            bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        }

        await bulk.WriteToServerAsync(rows, cancellationToken);
    }

    private static async Task UpdateProgressAsync(SqlConnection connection, Guid batchId, long recordsRead,
        long rowsImported, string profile, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "UPDATE dbo.ImportBatch SET RecordsRead = @RecordsRead, RowsImported = @RowsImported, SchemaProfile = @SchemaProfile " +
            "WHERE ImportBatchId = @ImportBatchId;", connection);
        command.Parameters.AddWithValue("@RecordsRead", recordsRead);
        command.Parameters.AddWithValue("@RowsImported", rowsImported);
        command.Parameters.AddWithValue("@SchemaProfile", profile);
        command.Parameters.AddWithValue("@ImportBatchId", batchId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task FailAsync(SqlConnection connection, Guid batchId, long? recordNumber,
        string errorCode, string message, long recordsRead, CancellationToken cancellationToken)
    {
        var safeMessage = message.Length > 1900 ? message[..1900] : message;
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var deleteCommand = new SqlCommand(
                "DELETE FROM dbo.AwsFinding WHERE ImportBatchId = @ImportBatchId;", connection, transaction))
            {
                deleteCommand.Parameters.AddWithValue("@ImportBatchId", batchId);
                await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var errorCommand = new SqlCommand(
                "INSERT INTO dbo.ImportError (ImportBatchId, SourceRecordNumber, ErrorCode, ErrorMessage) " +
                "VALUES (@ImportBatchId, @SourceRecordNumber, @ErrorCode, @ErrorMessage);", connection, transaction))
            {
                errorCommand.Parameters.AddWithValue("@ImportBatchId", batchId);
                errorCommand.Parameters.Add("@SourceRecordNumber", SqlDbType.BigInt).Value = recordNumber.HasValue ? recordNumber.Value : DBNull.Value;
                errorCommand.Parameters.AddWithValue("@ErrorCode", errorCode);
                errorCommand.Parameters.AddWithValue("@ErrorMessage", safeMessage);
                await errorCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var updateCommand = new SqlCommand(
                "UPDATE dbo.ImportBatch SET Status = 'Failed', RecordsRead = @RecordsRead, RowsImported = 0, RecordsRejected = 1, " +
                "CompletedAtUtc = SYSUTCDATETIME(), FailureMessage = @FailureMessage WHERE ImportBatchId = @ImportBatchId;",
                connection, transaction))
            {
                updateCommand.Parameters.AddWithValue("@RecordsRead", recordsRead);
                updateCommand.Parameters.AddWithValue("@FailureMessage", safeMessage);
                updateCommand.Parameters.AddWithValue("@ImportBatchId", batchId);
                await updateCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private sealed class CsvImportException(long sourceRecordNumber, string message, Exception? innerException = null)
        : Exception(message, innerException)
    {
        public long SourceRecordNumber { get; } = sourceRecordNumber;
    }
}
