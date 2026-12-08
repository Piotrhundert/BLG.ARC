using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BLG.ARC.Web.Persistence;
using ExcelDataReader;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record ImportResult(long Id, string FileName, string Status, long? Rows, string? Message, string? CompletedUtc);
public sealed record RawRowPreview(string Sheet, long Row, string Json);

// ARC-006: shared manual, loss-aware raw ingestion; no business mappings or quantity aggregation.
public sealed class VendorReportImporter(ImportFolderService folders, ArcDatabaseService database, ILogger<VendorReportImporter> logger)
{
    public static bool Supports(string reportType) => reportType is "Return_Items" or "Return_Summary" or "ShipmentsSummary";
    private static void RequireReportType(string reportType)
    {
        if (!Supports(reportType)) throw new ArgumentException("Nieobsługiwany typ raportu.", nameof(reportType));
    }
    private const long MaxFileBytes = 100L * 1024 * 1024;
    private const long MaxRows = 250_000;
    private const int MaxColumns = 512;
    private const int MaxRowJsonChars = 1_000_000;
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".xlsx", ".xls", ".csv" };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<ImportResult>> ImportAsync(string reportType)
    {
        RequireReportType(reportType);
        if (!await _gate.WaitAsync(0)) throw new InvalidOperationException("Import już trwa.");
        try { return await Task.Run(() => ImportAll(reportType)); }
        finally { _gate.Release(); }
    }

    private IReadOnlyList<ImportResult> ImportAll(string reportType)
    {
        var snapshot = folders.Read();
        if (!snapshot.IsSaved) throw new InvalidOperationException("Najpierw zapisz foldery w Ustawieniach.");
        var folder = snapshot.Folders.Single(x => x.Name == reportType);
        if (folder.Status != "Dostępny") throw new InvalidOperationException($"Folder {reportType} jest niedostępny.");
        ArcDatabaseService.RejectLinks(folder.Path);
        var dbStatus = database.Read(verifyIntegrity: true);
        if (!dbStatus.IsReady) throw new InvalidOperationException($"Baza niedostępna: {dbStatus.Error}");
        var archiveRoot = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(database.DatabasePath)!)!, "Archive", reportType);
        database.ValidateStorageDirectory(archiveRoot);
        Directory.CreateDirectory(archiveRoot);
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        var files = Directory.EnumerateFiles(folder.Path, "*", options)
            .Where(x => Extensions.Contains(Path.GetExtension(x)) && !Path.GetFileName(x).StartsWith("~$", StringComparison.Ordinal))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        using var connection = new SqliteConnection(database.GetConnectionString());
        connection.Open();
        RequireSchema(connection);
        var results = new List<ImportResult>();
        foreach (var file in files) results.Add(ImportOne(connection, file, archiveRoot, reportType));
        return results;
    }

    private ImportResult ImportOne(SqliteConnection connection, string file, string archiveRoot, string reportType)
    {
        var name = Path.GetFileName(file);
        var started = UtcNow();
        string? sha = null;
        long? size = null;
        var temp = Path.Combine(archiveRoot, $"{Guid.NewGuid():N}.tmp");
        try
        {
            ArcDatabaseService.RejectLinks(file);
            ArcDatabaseService.RejectLinks(temp);
            // FileShare.Read denies concurrent writers on Windows. The source is never changed.
            using (var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                size = source.Length;
                if (size <= 0 || size > MaxFileBytes) throw new InvalidDataException("Plik pusty lub większy niż limit 100 MiB.");
                var modified = File.GetLastWriteTimeUtc(file);
                using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long copied = 0;
                    int n;
                    while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        copied += n;
                        if (copied > MaxFileBytes) throw new InvalidDataException("Plik przekroczył limit podczas kopiowania.");
                        target.Write(buffer, 0, n);
                    }
                    if (copied != size || source.Length != size || File.GetLastWriteTimeUtc(file) != modified)
                        throw new IOException("Plik zmienił się podczas kopiowania. Spróbuj ponownie po zakończeniu pobierania.");
                    target.Flush(flushToDisk: true);
                }
            }
            using (var content = File.OpenRead(temp)) sha = Convert.ToHexString(SHA256.HashData(content));
            var extension = Path.GetExtension(file).ToLowerInvariant();
            var archivedName = sha + extension;
            var archivedPath = Path.Combine(archiveRoot, archivedName);
            var relativePath = reportType + "/" + archivedName; // relative to %LOCALAPPDATA%/BLG.ARC/Archive
            using var transaction = connection.BeginTransaction();
            using (var duplicate = connection.CreateCommand())
            {
                duplicate.Transaction = transaction;
                duplicate.CommandText = "SELECT EXISTS(SELECT 1 FROM ImportRuns WHERE ReportType=$type AND Sha256=$sha AND Status='Imported');";
                duplicate.Parameters.AddWithValue("$type", reportType);
                duplicate.Parameters.AddWithValue("$sha", sha);
                if (Convert.ToInt64(duplicate.ExecuteScalar()) == 1)
                {
                    var done = UtcNow();
                    var message = "Identyczna zawartość została już zaimportowana.";
                    var skippedId = InsertRun(connection, transaction, reportType, name, sha, size, started, "Skipped", done, message);
                    transaction.Commit();
                    return new(skippedId, name, "Skipped", null, message, done);
                }
            }
            var id = InsertRun(connection, transaction, reportType, name, sha, size, started, "Pending", null, null);
            var count = ReadRows(connection, transaction, id, temp, extension);
            if (count == 0) throw new InvalidDataException("Brak niepustych wierszy w pliku.");
            ArcDatabaseService.RejectLinks(archivedPath);
            if (File.Exists(archivedPath))
            {
                using var previous = File.OpenRead(archivedPath);
                if (Convert.ToHexString(SHA256.HashData(previous)) != sha)
                    throw new IOException("Istniejący plik archiwum ma niezgodną sumę kontrolną.");
            }
            else File.Move(temp, archivedPath); // same directory, no overwrite
            var completed = UtcNow();
            using var finish = connection.CreateCommand();
            finish.Transaction = transaction;
            finish.CommandText = "UPDATE ImportRuns SET Status='Imported', CompletedUtc=$done, RowCount=$rows, ArchiveRelativePath=$archive WHERE Id=$id;";
            finish.Parameters.AddWithValue("$done", completed);
            finish.Parameters.AddWithValue("$rows", count);
            finish.Parameters.AddWithValue("$archive", relativePath);
            finish.Parameters.AddWithValue("$id", id);
            if (finish.ExecuteNonQuery() != 1) throw new InvalidOperationException("Nie udało się zakończyć importu.");
            transaction.Commit();
            return new(id, name, "Imported", count, null, completed);
        }
        catch (Exception ex)
        {
            // Disposing the transaction rolls back every raw row on failure.
            logger.LogWarning("Import {ReportType} failed: {ErrorType}", reportType, ex.GetType().Name);
            var completed = UtcNow();
            var message = ex.Message.Length > 800 ? ex.Message[..800] : ex.Message;
            using var failed = connection.BeginTransaction();
            var id = InsertRun(connection, failed, reportType, name, sha, size, started, "Failed", completed, message);
            failed.Commit();
            return new(id, name, "Failed", null, message, completed);
        }
        finally
        {
            // If cleanup fails, the orphaned .tmp is never scanned as a report.
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) { logger.LogWarning("Temporary archive cleanup failed: {ErrorType}", ex.GetType().Name); }
        }
    }

    private static long ReadRows(SqliteConnection connection, SqliteTransaction transaction, long runId, string temp, string extension)
    {
        using var stream = File.OpenRead(temp);
        var config = new ExcelReaderConfiguration
        {
            FallbackEncoding = Encoding.GetEncoding(1250),
            AutodetectSeparators = new[] { ',', ';', '\t', '|' },
            TrimWhiteSpace = false
        };
        using var reader = extension == ".csv" ? ExcelReaderFactory.CreateCsvReader(stream, config) : ExcelReaderFactory.CreateReader(stream, config);
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO RawReportRows(ImportRunId,SheetIndex,SheetName,RowNumber,CellsJson) VALUES($id,$sheet,$name,$row,$json);";
        insert.Parameters.AddWithValue("$id", runId);
        var sheetParameter = insert.Parameters.Add("$sheet", SqliteType.Integer);
        var nameParameter = insert.Parameters.Add("$name", SqliteType.Text);
        var rowParameter = insert.Parameters.Add("$row", SqliteType.Integer);
        var jsonParameter = insert.Parameters.Add("$json", SqliteType.Text);
        long stored = 0, scanned = 0;
        int sheet = 0;
        do
        {
            if (sheet >= 100) throw new InvalidDataException("Przekroczono limit 100 arkuszy.");
            long row = 0;
            var sheetName = extension == ".csv" ? "CSV" : reader.Name ?? $"Arkusz {sheet + 1}";
            while (reader.Read())
            {
                row++;
                if (++scanned > MaxRows) throw new InvalidDataException("Przekroczono limit 250 000 odczytanych wierszy.");
                if (reader.FieldCount > MaxColumns) throw new InvalidDataException("Przekroczono limit 512 kolumn.");
                var cells = new RawCell?[reader.FieldCount];
                bool nonempty = false;
                for (int col = 0; col < cells.Length; col++)
                {
                    var value = reader.GetValue(col);
                    if (value is null || value is DBNull) continue;
                    if (value is not string { Length: 0 }) nonempty = true;
                    var format = extension == ".csv" ? null : reader.GetNumberFormatString(col);
                    cells[col] = MakeCell(value, format);
                }
                if (!nonempty) continue;
                var json = JsonSerializer.Serialize(cells);
                if (json.Length > MaxRowJsonChars) throw new InvalidDataException("Wiersz przekracza limit rozmiaru JSON.");
                sheetParameter.Value = sheet;
                nameParameter.Value = sheetName;
                rowParameter.Value = row;
                jsonParameter.Value = json;
                insert.ExecuteNonQuery();
                stored++;
            }
            sheet++;
        } while (reader.NextResult());
        return stored;
    }

    // String representation is invariant and tagged; CSV/text identifiers keep leading zeroes.
    // Excel numeric cells retain their format, but Excel's own stored precision cannot be recovered.
    private sealed record RawCell(string Type, string Value, string? Format);
    private static RawCell MakeCell(object value, string? format) => value switch
    {
        string s => new("text", s, format),
        bool b => new("boolean", b ? "true" : "false", format),
        DateTime date => new("datetime", date.ToString("O", CultureInfo.InvariantCulture), format),
        TimeSpan time => new("timespan", time.ToString("c", CultureInfo.InvariantCulture), format),
        double d => new("number", d.ToString("R", CultureInfo.InvariantCulture), format),
        float f => new("number", f.ToString("R", CultureInfo.InvariantCulture), format),
        IFormattable v => new("number", v.ToString(null, CultureInfo.InvariantCulture) ?? "", format),
        _ => new("other", Convert.ToString(value, CultureInfo.InvariantCulture) ?? "", format)
    };

    private static long InsertRun(SqliteConnection connection, SqliteTransaction transaction, string reportType, string name, string? sha, long? size, string started, string status, string? completed, string? message)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO ImportRuns(ReportType,FileName,Sha256,FileSizeBytes,StartedUtc,CompletedUtc,Status,ErrorMessage) VALUES($type,$name,$sha,$size,$start,$done,$status,$message);";
        command.Parameters.AddWithValue("$type", reportType);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$sha", (object?)sha ?? DBNull.Value);
        command.Parameters.AddWithValue("$size", (object?)size ?? DBNull.Value);
        command.Parameters.AddWithValue("$start", started);
        command.Parameters.AddWithValue("$done", (object?)completed ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$message", (object?)message ?? DBNull.Value);
        command.ExecuteNonQuery();
        command.CommandText = "SELECT last_insert_rowid();";
        command.Parameters.Clear();
        return Convert.ToInt64(command.ExecuteScalar());
    }

    public IReadOnlyList<ImportResult> ReadHistory(string reportType)
    {
        RequireReportType(reportType);
        using var connection = OpenChecked();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,FileName,Status,RowCount,ErrorMessage,CompletedUtc FROM ImportRuns WHERE ReportType=$type ORDER BY Id DESC LIMIT 30;";
        command.Parameters.AddWithValue("$type", reportType);
        using var reader = command.ExecuteReader();
        var results = new List<ImportResult>();
        while (reader.Read()) results.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        return results;
    }

    public IReadOnlyList<RawRowPreview> ReadPreview(string reportType, long id)
    {
        RequireReportType(reportType);
        using var connection = OpenChecked();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT r.SheetName,r.RowNumber,r.CellsJson FROM RawReportRows r JOIN ImportRuns i ON i.Id=r.ImportRunId WHERE i.Id=$id AND i.ReportType=$type AND i.Status='Imported' ORDER BY r.SheetIndex,r.RowNumber LIMIT 10;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$type", reportType);
        using var reader = command.ExecuteReader();
        var results = new List<RawRowPreview>();
        while (reader.Read())
        {
            var json = reader.GetString(2);
            results.Add(new(reader.GetString(0), reader.GetInt64(1), json.Length > 4000 ? json[..4000] + " … [podgląd skrócony]" : json));
        }
        return results;
    }

    private SqliteConnection OpenChecked()
    {
        var status = database.Read();
        if (!status.IsReady) throw new InvalidOperationException($"Baza niedostępna: {status.Error}");
        var connection = new SqliteConnection(database.GetConnectionString());
        try { connection.Open(); RequireSchema(connection); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static void RequireSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(command.ExecuteScalar()) != ArcSchema.Version) throw new InvalidOperationException("Nieobsługiwana wersja schematu SQLite.");
    }

    private static string UtcNow() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
}
