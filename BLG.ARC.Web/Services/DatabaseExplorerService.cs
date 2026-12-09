using System.Text.Json;
using BLG.ARC.Web.Persistence;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record ExplorerImport(long Id, string Name, long Rows);
public sealed record ExplorerSheet(int Index, string Name, long Rows);
public sealed record ExplorerRow(long Number, IReadOnlyList<string> Cells);
public sealed record ExplorerPage(IReadOnlyList<string> Headers, IReadOnlyList<ExplorerRow> Rows, bool ColumnsLimited);

// Read-only viewer of stored raw data. Never modifies the database or accepts SQL from the UI.
public sealed class DatabaseExplorerService(ArcDatabaseService database)
{
    public const int PageSize = 50;
    private const int MaxColumns = 64;
    private const int MaxCellChars = 1000;

    private SqliteConnection Open()
    {
        var status = database.Read();
        if (!status.IsReady) throw new InvalidOperationException($"Baza niedostępna: {status.Error}");
        var builder = new SqliteConnectionStringBuilder(database.GetConnectionString()) { Mode = SqliteOpenMode.ReadOnly };
        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            if (Convert.ToInt32(command.ExecuteScalar()) != ArcSchema.Version)
                throw new InvalidOperationException("Nieobsługiwana wersja schematu bazy.");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static void CheckType(string type)
    {
        if (!VendorReportImporter.Supports(type)) throw new ArgumentException("Nieobsługiwany raport.");
    }

    public IReadOnlyList<ExplorerImport> Imports(string type)
    {
        CheckType(type);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,FileName,RowCount FROM ImportRuns WHERE ReportType=$type AND Status='Imported' ORDER BY Id DESC LIMIT 100;";
        command.Parameters.AddWithValue("$type", type);
        using var reader = command.ExecuteReader();
        var items = new List<ExplorerImport>();
        while (reader.Read()) items.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2)));
        return items;
    }

    public IReadOnlyList<ExplorerSheet> Sheets(string type, long id)
    {
        CheckType(type);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.SheetIndex,r.SheetName,COUNT(*) FROM RawReportRows r
            JOIN ImportRuns i ON i.Id=r.ImportRunId
            WHERE i.ReportType=$type AND i.Status='Imported' AND i.Id=$id
            GROUP BY r.SheetIndex,r.SheetName ORDER BY r.SheetIndex;
            """;
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        var items = new List<ExplorerSheet>();
        while (reader.Read()) items.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2)));
        return items;
    }

    public ExplorerPage Page(string type, long id, int sheet, long offset)
    {
        CheckType(type);
        if (offset < 0 || sheet < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        using var connection = Open();
        using var command = connection.CreateCommand();
        const string query = """
            SELECT r.RowNumber,r.CellsJson FROM RawReportRows r
            JOIN ImportRuns i ON i.Id=r.ImportRunId
            WHERE i.ReportType=$type AND i.Status='Imported' AND i.Id=$id AND r.SheetIndex=$sheet
            ORDER BY r.RowNumber
            """;
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$sheet", sheet);
        command.CommandText = query + " LIMIT 1;";
        string[] header = [];
        bool limited = false;
        using (var first = command.ExecuteReader())
            if (first.Read()) header = Decode(first.GetString(1), ref limited);
        command.CommandText = query + " LIMIT $limit OFFSET $offset;";
        command.Parameters.AddWithValue("$limit", PageSize);
        command.Parameters.AddWithValue("$offset", offset);
        var rows = new List<ExplorerRow>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) rows.Add(new(reader.GetInt64(0), Decode(reader.GetString(1), ref limited)));
        int width = Math.Max(header.Length, rows.Count == 0 ? 0 : rows.Max(x => x.Cells.Count));
        var headers = Enumerable.Range(0, width).Select(i =>
            i < header.Length && !string.IsNullOrWhiteSpace(header[i]) ? $"{i + 1}. {header[i]}" : $"Kolumna {i + 1}").ToArray();
        return new(headers, rows, limited);
    }

    private static string[] Decode(string json, ref bool limited)
    {
        using var document = JsonDocument.Parse(json);
        var array = document.RootElement;
        if (array.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Nieprawidłowy zapis wiersza JSON.");
        limited |= array.GetArrayLength() > MaxColumns;
        var cells = new List<string>();
        foreach (var cell in array.EnumerateArray())
        {
            if (cells.Count == MaxColumns) break;
            var value = cell.ValueKind == JsonValueKind.Object && cell.TryGetProperty("Value", out var text)
                ? text.GetString() ?? "" : cell.ValueKind == JsonValueKind.Null ? "" : cell.ToString();
            cells.Add(value.Length > MaxCellChars ? value[..MaxCellChars] + " …" : value);
        }
        return cells.ToArray();
    }
}
