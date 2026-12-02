using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AwsFindings.Api.Data;
using AwsFindings.Api.Models;
using AwsFindings.Api.Services;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;

namespace AwsFindings.Api.Controllers;

[ApiController]
[Route("api/uploads")]
public sealed class UploadsController(
    IConfiguration configuration,
    IWebHostEnvironment environment,
    SqlConnectionFactory connections,
    ImportQueue queue,
    WorkbookImportQueue workbookQueue,
    IMemoryCache cache) : ControllerBase
{
    [HttpPost("findings")]
    [RequestSizeLimit(2L * 1024 * 1024 * 1024)]
    public async Task<ActionResult<UploadAcceptedDto>> UploadFindings(
        [FromQuery] DateOnly snapshotDate,
        [FromQuery] string scope,
        CancellationToken cancellationToken)
    {
        if (snapshotDate == default)
        {
            return BadRequest(new { message = "Choose the snapshot date represented by this file." });
        }

        scope = scope.Trim();
        if (!new[] { "All", "US", "EU" }.Contains(scope, StringComparer.OrdinalIgnoreCase))
        {
            return BadRequest(new { message = "Scope must be All, US, or EU." });
        }
        scope = scope.Equals("US", StringComparison.OrdinalIgnoreCase) ? "US"
            : scope.Equals("EU", StringComparison.OrdinalIgnoreCase) ? "EU" : "All";

        var encodedName = Request.Headers["X-File-Name"].FirstOrDefault();
        var originalFileName = Path.GetFileName(Uri.UnescapeDataString(encodedName ?? string.Empty));
        if (string.IsNullOrWhiteSpace(originalFileName) ||
            !Path.GetExtension(originalFileName).Equals(".csv", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { message = "Select a CSV file to upload." });
        }

        var maxBytes = configuration.GetValue<long>("MaxUploadBytes", 2L * 1024 * 1024 * 1024);
        if (Request.ContentLength is > 0 && Request.ContentLength > maxBytes)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                new { message = $"The file is larger than the {maxBytes / 1024 / 1024 / 1024} GiB upload limit." });
        }

        var batchId = Guid.NewGuid();
        var storageRoot = configuration.GetValue<string>("UploadStorageRoot") ?? "storage/uploads";
        var uploadDirectory = Path.GetFullPath(Path.Combine(environment.ContentRootPath, storageRoot));
        Directory.CreateDirectory(uploadDirectory);
        var safeName = Regex.Replace(originalFileName, "[^A-Za-z0-9._-]", "_");
        if (safeName.Length > 150) safeName = safeName[..150];
        var filePath = Path.Combine(uploadDirectory, $"{batchId:N}_{safeName}");

        await using (var connection = connections.Create())
        {
            await connection.OpenAsync(cancellationToken);
            await using var insert = new SqlCommand(
                "INSERT INTO dbo.ImportBatch (ImportBatchId, SnapshotDate, SourceScope, OriginalFileName, Status, UploadedBy) " +
                "VALUES (@ImportBatchId, @SnapshotDate, @SourceScope, @OriginalFileName, 'Receiving', @UploadedBy);",
                connection);
            insert.Parameters.AddWithValue("@ImportBatchId", batchId);
            insert.Parameters.Add("@SnapshotDate", SqlDbType.Date).Value = snapshotDate.ToDateTime(TimeOnly.MinValue);
            insert.Parameters.AddWithValue("@SourceScope", scope);
            insert.Parameters.AddWithValue("@OriginalFileName", originalFileName.Length > 260 ? originalFileName[..260] : originalFileName);
            insert.Parameters.AddWithValue("@UploadedBy", User.Identity?.Name ?? Environment.UserName);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        long bytesWritten = 0;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[1024 * 1024];
                int bytesRead;
                while ((bytesRead = await Request.Body.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
                {
                    bytesWritten += bytesRead;
                    if (bytesWritten > maxBytes)
                    {
                        throw new UploadTooLargeException();
                    }

                    hash.AppendData(buffer, 0, bytesRead);
                    await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                }
            }

            if (bytesWritten == 0)
            {
                throw new InvalidDataException("The uploaded file is empty.");
            }

            var sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            await using var connection = connections.Create();
            await connection.OpenAsync(cancellationToken);
            await using var update = new SqlCommand(
                "UPDATE dbo.ImportBatch SET Status = 'Queued', StoragePath = @StoragePath, FileSha256 = @FileSha256, " +
                "FileSizeBytes = @FileSizeBytes, UploadedAtUtc = SYSUTCDATETIME() WHERE ImportBatchId = @ImportBatchId;",
                connection);
            update.Parameters.AddWithValue("@StoragePath", filePath);
            update.Parameters.AddWithValue("@FileSha256", sha256);
            update.Parameters.AddWithValue("@FileSizeBytes", bytesWritten);
            update.Parameters.AddWithValue("@ImportBatchId", batchId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            await queue.EnqueueAsync(batchId, cancellationToken);

            return AcceptedAtAction(nameof(GetUpload), new { id = batchId }, new UploadAcceptedDto(
                batchId, "Queued", $"/api/uploads/{batchId}", "Upload received. CSV validation and database import have started."));
        }
        catch (UploadTooLargeException)
        {
            await FailUploadAsync(batchId, filePath, "The file exceeded the upload size limit.");
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { message = "The file exceeded the upload size limit." });
        }
        catch (OperationCanceledException)
        {
            await FailUploadAsync(batchId, filePath, "The upload was interrupted.");
            throw;
        }
        catch (Exception)
        {
            await FailUploadAsync(batchId, filePath, "The upload could not be saved. Check the local storage and database connection.");
            return Problem("The upload could not be saved. The source file was not queued for import.");
        }
    }

    [HttpPost("findings/multiple")]
    [RequestSizeLimit(2L * 1024 * 1024 * 1024)]
    public async Task<ActionResult<UploadAcceptedDto>> UploadMultipleFindings(
        [FromQuery] DateOnly snapshotDate,
        [FromQuery] string scope,
        CancellationToken cancellationToken)
    {
        if (snapshotDate == default)
            return BadRequest(new { message = "Choose the snapshot date represented by these files." });

        scope = scope.Trim();
        if (!new[] { "All", "US", "EU" }.Contains(scope, StringComparer.OrdinalIgnoreCase))
            return BadRequest(new { message = "Scope must be All, US, or EU." });
        scope = scope.Equals("US", StringComparison.OrdinalIgnoreCase) ? "US"
            : scope.Equals("EU", StringComparison.OrdinalIgnoreCase) ? "EU" : "All";

        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "Send the CSV files as multipart form data." });

        var boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary))
            return BadRequest(new { message = "The multipart upload boundary is missing." });

        var maxBytes = configuration.GetValue<long>("MaxUploadBytes", 2L * 1024 * 1024 * 1024);
        if (Request.ContentLength is > 0 && Request.ContentLength > maxBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                new { message = $"The combined upload is larger than the {maxBytes / 1024 / 1024 / 1024} GiB upload limit." });

        var batchId = Guid.NewGuid();
        var storageRoot = configuration.GetValue<string>("UploadStorageRoot") ?? "storage/uploads";
        var uploadDirectory = Path.GetFullPath(Path.Combine(environment.ContentRootPath, storageRoot));
        Directory.CreateDirectory(uploadDirectory);
        var batchDirectory = Path.Combine(uploadDirectory, $"{batchId:N}_multiple");
        Directory.CreateDirectory(batchDirectory);

        await using (var connection = connections.Create())
        {
            await connection.OpenAsync(cancellationToken);
            await using var insert = new SqlCommand(
                "INSERT INTO dbo.ImportBatch (ImportBatchId, SnapshotDate, SourceScope, OriginalFileName, Status, UploadedBy) " +
                "VALUES (@ImportBatchId, @SnapshotDate, @SourceScope, N'Multiple CSV files', 'Receiving', @UploadedBy);", connection);
            insert.Parameters.AddWithValue("@ImportBatchId", batchId);
            insert.Parameters.Add("@SnapshotDate", SqlDbType.Date).Value = snapshotDate.ToDateTime(TimeOnly.MinValue);
            insert.Parameters.AddWithValue("@SourceScope", scope);
            insert.Parameters.AddWithValue("@UploadedBy", User.Identity?.Name ?? Environment.UserName);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        long bytesWritten = 0;
        var fileNames = new List<string>();
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var multipart = new MultipartReader(boundary, Request.Body) { BodyLengthLimit = maxBytes };
            var buffer = new byte[1024 * 1024];
            MultipartSection? section;
            while ((section = await multipart.ReadNextSectionAsync(cancellationToken)) is not null)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                    continue;

                var nameHeader = disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName;
                var originalFileName = Path.GetFileName(HeaderUtilities.RemoveQuotes(nameHeader).Value ?? string.Empty);
                if (string.IsNullOrWhiteSpace(originalFileName))
                    continue;
                if (!Path.GetExtension(originalFileName).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"'{originalFileName}' is not a CSV file.");

                var safeName = Regex.Replace(originalFileName, "[^A-Za-z0-9._-]", "_");
                if (safeName.Length > 150) safeName = safeName[..150];
                var filePath = Path.Combine(batchDirectory, $"{fileNames.Count + 1:D4}_{safeName}");
                hash.AppendData(Encoding.UTF8.GetBytes(originalFileName));
                long fileBytes = 0;
                await using (var output = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    int bytesRead;
                    while ((bytesRead = await section.Body.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
                    {
                        bytesWritten += bytesRead;
                        fileBytes += bytesRead;
                        if (bytesWritten > maxBytes) throw new UploadTooLargeException();
                        hash.AppendData(buffer, 0, bytesRead);
                        await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    }
                }

                if (fileBytes == 0)
                    throw new InvalidDataException($"'{originalFileName}' is empty.");
                fileNames.Add(originalFileName);
            }

            if (fileNames.Count == 0)
                throw new InvalidDataException("Select one or more CSV files to upload.");

            var displayNames = string.Join(", ", fileNames);
            if (displayNames.Length > 260) displayNames = $"Multiple CSV files ({fileNames.Count})";
            await using var connection = connections.Create();
            await connection.OpenAsync(cancellationToken);
            await using var update = new SqlCommand(
                "UPDATE dbo.ImportBatch SET Status = 'Queued', OriginalFileName = @OriginalFileName, " +
                "StoragePath = @StoragePath, FileSha256 = @FileSha256, FileSizeBytes = @FileSizeBytes, " +
                "UploadedAtUtc = SYSUTCDATETIME() WHERE ImportBatchId = @ImportBatchId;", connection);
            update.Parameters.AddWithValue("@OriginalFileName", displayNames);
            update.Parameters.AddWithValue("@StoragePath", batchDirectory);
            update.Parameters.AddWithValue("@FileSha256", Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
            update.Parameters.AddWithValue("@FileSizeBytes", bytesWritten);
            update.Parameters.AddWithValue("@ImportBatchId", batchId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            await queue.EnqueueAsync(batchId, cancellationToken);

            return AcceptedAtAction(nameof(GetUpload), new { id = batchId }, new UploadAcceptedDto(
                batchId, "Queued", $"/api/uploads/{batchId}",
                $"{fileNames.Count} CSV files received as one snapshot. Validation and database import have started."));
        }
        catch (UploadTooLargeException)
        {
            await FailUploadAsync(batchId, batchDirectory, "The combined files exceeded the upload size limit.");
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { message = "The combined files exceeded the upload size limit." });
        }
        catch (InvalidDataException exception)
        {
            await FailUploadAsync(batchId, batchDirectory, exception.Message);
            return BadRequest(new { message = exception.Message });
        }
        catch (OperationCanceledException)
        {
            await FailUploadAsync(batchId, batchDirectory, "The upload was interrupted.");
            throw;
        }
        catch (Exception)
        {
            await FailUploadAsync(batchId, batchDirectory, "The files could not be saved. Check local storage and the database connection.");
            return Problem("The files could not be saved. They were not queued for import.");
        }
    }

    [HttpDelete("data")]
    public async Task<IActionResult> ClearAllData(CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);

        try
        {
            await using var lockAndCheck = new SqlCommand(
                "DECLARE @RawRows bigint, @WorkbookRows bigint; " +
                "SELECT @RawRows = COUNT_BIG(*) FROM dbo.ImportBatch WITH (TABLOCKX, HOLDLOCK); " +
                "SELECT @WorkbookRows = COUNT_BIG(*) FROM dbo.WorkbookImportBatch WITH (TABLOCKX, HOLDLOCK); " +
                "SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.ImportBatch WHERE Status IN ('Receiving','Queued','Importing')) " +
                "OR EXISTS (SELECT 1 FROM dbo.WorkbookImportBatch WHERE Status IN ('Receiving','Queued','Importing')) " +
                "THEN 1 ELSE 0 END AS bit);", connection, transaction);
            var hasActiveImports = (bool)(await lockAndCheck.ExecuteScalarAsync(cancellationToken) ?? false);
            if (hasActiveImports)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Conflict(new { message = "Wait for all uploads and imports to finish before clearing the database." });
            }

            await using var clear = new SqlCommand(
                "DELETE FROM dbo.AwsFinding; " +
                "DELETE FROM dbo.ImportError; " +
                "DELETE FROM dbo.ImportBatch; " +
                "DELETE FROM dbo.WorkbookImportBatch;", connection, transaction);
            clear.CommandTimeout = 0;
            await clear.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (cache is MemoryCache memoryCache) memoryCache.Compact(1.0);
            return Ok(new { message = "All AWS findings, workbook rows, and upload history were cleared. Local source files remain in upload storage." });
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    [HttpPost("workbooks")]
    [RequestSizeLimit(300L * 1024 * 1024)]
    public async Task<ActionResult<UploadAcceptedDto>> UploadWorkbook(
        [FromQuery] DateOnly snapshotDate,
        CancellationToken cancellationToken)
    {
        if (snapshotDate == default)
            return BadRequest(new { message = "Choose the snapshot date represented by this workbook." });

        var encodedName = Request.Headers["X-File-Name"].FirstOrDefault();
        var originalFileName = Path.GetFileName(Uri.UnescapeDataString(encodedName ?? string.Empty));
        if (string.IsNullOrWhiteSpace(originalFileName) ||
            !Path.GetExtension(originalFileName).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "Select the AWS findings .xlsx workbook." });

        const long defaultMaxWorkbookBytes = 300L * 1024 * 1024;
        var maxBytes = configuration.GetValue<long>("MaxWorkbookUploadBytes", defaultMaxWorkbookBytes);
        if (Request.ContentLength is > 0 && Request.ContentLength > maxBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                new { message = $"The workbook is larger than the {maxBytes / 1024 / 1024} MiB upload limit." });

        var batchId = Guid.NewGuid();
        var storageRoot = configuration.GetValue<string>("UploadStorageRoot") ?? "storage/uploads";
        var uploadDirectory = Path.GetFullPath(Path.Combine(environment.ContentRootPath, storageRoot, "workbooks"));
        Directory.CreateDirectory(uploadDirectory);
        var safeName = System.Text.RegularExpressions.Regex.Replace(originalFileName, "[^A-Za-z0-9._-]", "_");
        if (safeName.Length > 150) safeName = safeName[..150];
        var filePath = Path.Combine(uploadDirectory, $"{batchId:N}_{safeName}");

        long bytesWritten = 0;
        try
        {
            await using (var insertConnection = connections.Create())
            {
                await insertConnection.OpenAsync(cancellationToken);
                await using var insert = new SqlCommand(
                    "INSERT INTO dbo.WorkbookImportBatch (WorkbookImportBatchId, SnapshotDate, OriginalFileName, Status, UploadedBy) " +
                    "VALUES (@BatchId, @SnapshotDate, @OriginalFileName, 'Receiving', @UploadedBy);", insertConnection);
                insert.Parameters.AddWithValue("@BatchId", batchId);
                insert.Parameters.Add("@SnapshotDate", SqlDbType.Date).Value = snapshotDate.ToDateTime(TimeOnly.MinValue);
                insert.Parameters.AddWithValue("@OriginalFileName", originalFileName.Length > 260 ? originalFileName[..260] : originalFileName);
                insert.Parameters.AddWithValue("@UploadedBy", User.Identity?.Name ?? Environment.UserName);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[1024 * 1024];
                int bytesRead;
                while ((bytesRead = await Request.Body.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
                {
                    bytesWritten += bytesRead;
                    if (bytesWritten > maxBytes) throw new WorkbookUploadTooLargeException();
                    hash.AppendData(buffer, 0, bytesRead);
                    await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                }
            }

            if (bytesWritten == 0) throw new InvalidDataException("The uploaded workbook is empty.");

            var sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            await using var connection = connections.Create();
            await connection.OpenAsync(cancellationToken);
            await using var update = new SqlCommand(
                "UPDATE dbo.WorkbookImportBatch SET Status = 'Queued', StoragePath = @StoragePath, FileSha256 = @FileSha256, " +
                "FileSizeBytes = @FileSizeBytes, UploadedAtUtc = SYSUTCDATETIME() WHERE WorkbookImportBatchId = @BatchId;", connection);
            update.Parameters.AddWithValue("@StoragePath", filePath);
            update.Parameters.AddWithValue("@FileSha256", sha256);
            update.Parameters.AddWithValue("@FileSizeBytes", bytesWritten);
            update.Parameters.AddWithValue("@BatchId", batchId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            await workbookQueue.EnqueueAsync(batchId, cancellationToken);

            return Accepted(new UploadAcceptedDto(
                batchId, "Queued", $"/api/uploads/workbooks/{batchId}",
                "Workbook received. Worksheet validation and database import have started."));
        }
        catch (WorkbookUploadTooLargeException)
        {
            await FailWorkbookUploadAsync(batchId, filePath, "The workbook exceeded the upload size limit.");
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { message = "The workbook exceeded the upload size limit." });
        }
        catch (OperationCanceledException)
        {
            await FailWorkbookUploadAsync(batchId, filePath, "The workbook upload was interrupted.");
            throw;
        }
        catch (Exception)
        {
            await FailWorkbookUploadAsync(batchId, filePath, "The workbook could not be saved. Check local storage, the database, and that migration 002 has been applied.");
            return Problem("The workbook could not be saved. Confirm the workbook import migration has been applied to AWSDashboardDb.");
        }
    }

    [HttpGet("workbooks/{id:guid}")]
    public async Task<ActionResult<WorkbookImportDetailDto>> GetWorkbookUpload(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);

        WorkbookImportBatchDto? batch;
        await using (var command = new SqlCommand(
            "SELECT WorkbookImportBatchId, SnapshotDate, OriginalFileName, Status, FileSizeBytes, WorksheetsRead, " +
            "RowsImported, FailureMessage, CreatedAtUtc, UploadedAtUtc, CompletedAtUtc " +
            "FROM dbo.WorkbookImportBatch WHERE WorkbookImportBatchId = @BatchId;", connection))
        {
            command.Parameters.AddWithValue("@BatchId", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            batch = await reader.ReadAsync(cancellationToken) ? ReadWorkbookBatch(reader) : null;
        }
        if (batch is null) return NotFound();

        var sheets = new List<WorkbookSheetDto>();
        await using (var command = new SqlCommand(
            "SELECT SheetName, SheetOrdinal, FirstPopulatedRowNumber, RowsImported FROM dbo.WorkbookSheet " +
            "WHERE WorkbookImportBatchId = @BatchId ORDER BY SheetOrdinal;", connection))
        {
            command.Parameters.AddWithValue("@BatchId", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                sheets.Add(new WorkbookSheetDto(reader.GetString(0), reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetInt64(3)));
            }
        }

        return Ok(new WorkbookImportDetailDto(batch, sheets));
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ImportBatchDto>>> ListUploads([FromQuery] int take = 10,
        CancellationToken cancellationToken = default)
    {
        take = Math.Clamp(take, 1, 50);
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT TOP (@Take) ImportBatchId, SnapshotDate, SourceScope, OriginalFileName, Status, SchemaProfile, " +
            "FileSizeBytes, RecordsRead, RowsImported, FailureMessage, CreatedAtUtc, UploadedAtUtc, CompletedAtUtc " +
            "FROM dbo.ImportBatch ORDER BY CreatedAtUtc DESC;", connection);
        command.Parameters.AddWithValue("@Take", take);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var batches = new List<ImportBatchDto>();
        while (await reader.ReadAsync(cancellationToken))
        {
            batches.Add(ReadBatch(reader));
        }

        return Ok(batches);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ImportBatchDetailDto>> GetUpload(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);

        ImportBatchDto? batch;
        await using (var command = new SqlCommand(
            "SELECT ImportBatchId, SnapshotDate, SourceScope, OriginalFileName, Status, SchemaProfile, FileSizeBytes, " +
            "RecordsRead, RowsImported, FailureMessage, CreatedAtUtc, UploadedAtUtc, CompletedAtUtc " +
            "FROM dbo.ImportBatch WHERE ImportBatchId = @ImportBatchId;", connection))
        {
            command.Parameters.AddWithValue("@ImportBatchId", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            batch = await reader.ReadAsync(cancellationToken) ? ReadBatch(reader) : null;
        }

        if (batch is null)
        {
            return NotFound();
        }

        var errors = new List<ImportErrorDto>();
        await using (var command = new SqlCommand(
            "SELECT TOP (20) SourceRecordNumber, ErrorCode, ErrorMessage, CreatedAtUtc " +
            "FROM dbo.ImportError WHERE ImportBatchId = @ImportBatchId ORDER BY ImportErrorId DESC;", connection))
        {
            command.Parameters.AddWithValue("@ImportBatchId", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                errors.Add(new ImportErrorDto(
                    reader.IsDBNull(0) ? null : reader.GetInt64(0),
                    reader.GetString(1), reader.GetString(2), reader.GetDateTime(3)));
            }
        }

        return Ok(new ImportBatchDetailDto(batch, errors));
    }

    private static ImportBatchDto ReadBatch(SqlDataReader reader) => new(
        reader.GetGuid(0),
        DateOnly.FromDateTime(reader.GetDateTime(1)),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? 0 : reader.GetInt64(6),
        reader.GetInt64(7),
        reader.GetInt64(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.GetDateTime(10),
        reader.IsDBNull(11) ? null : reader.GetDateTime(11),
        reader.IsDBNull(12) ? null : reader.GetDateTime(12));

    private static WorkbookImportBatchDto ReadWorkbookBatch(SqlDataReader reader) => new(
        reader.GetGuid(0), DateOnly.FromDateTime(reader.GetDateTime(1)), reader.GetString(2), reader.GetString(3),
        reader.GetInt64(4), reader.GetInt32(5), reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.GetDateTime(8), reader.IsDBNull(9) ? null : reader.GetDateTime(9),
        reader.IsDBNull(10) ? null : reader.GetDateTime(10));

    private async Task FailWorkbookUploadAsync(Guid batchId, string path, string message)
    {
        try
        {
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
            await using var connection = connections.Create();
            await connection.OpenAsync(CancellationToken.None);
            await using var command = new SqlCommand(
                "UPDATE dbo.WorkbookImportBatch SET Status = 'Failed', FailureMessage = @Message, " +
                "CompletedAtUtc = SYSUTCDATETIME() WHERE WorkbookImportBatchId = @BatchId;", connection);
            command.Parameters.AddWithValue("@Message", message);
            command.Parameters.AddWithValue("@BatchId", batchId);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch
        {
            // Preserve the original request failure if cleanup is unavailable.
        }
    }

    private async Task FailUploadAsync(Guid batchId, string path, string message)
    {
        try
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            await using var connection = connections.Create();
            await connection.OpenAsync(CancellationToken.None);
            await using var command = new SqlCommand(
                "UPDATE dbo.ImportBatch SET Status = 'Failed', FailureMessage = @Message, " +
                "CompletedAtUtc = SYSUTCDATETIME() WHERE ImportBatchId = @ImportBatchId;", connection);
            command.Parameters.AddWithValue("@Message", message);
            command.Parameters.AddWithValue("@ImportBatchId", batchId);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch
        {
            // Preserve the original request failure if cleanup is unavailable.
        }
    }

    private sealed class UploadTooLargeException : Exception { }
    private sealed class WorkbookUploadTooLargeException : Exception { }
}
