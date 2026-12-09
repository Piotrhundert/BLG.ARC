using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BLG.ARC.Web.Persistence;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record NormalizationResult(
    long Id, long ImportRunId, string FileName, string Status,
    long DataRows, long Warnings, long Errors, string? Message, string CompletedUtc);

public sealed record NormalizedRowPreview(
    string Sheet, long SourceRow, string? Market, string Status,
    string NormalizedJson, string WarningsJson);

// ARC-007: non-destructive normalization layer. RawReportRows are never updated or deleted.
public sealed class DataNormalizationService(ArcDatabaseService database, ILogger<DataNormalizationService> logger)
{
    private const int MaxPreviewRows = 25;
    private const int MaxHeaderColumns = 512;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly HashSet<string> KnownMarkets = new(StringComparer.OrdinalIgnoreCase)
        { "DE", "FR", "BE", "SE", "NL", "PL", "UK", "ES", "IT" };

    public sealed record VendorMarketObservation(string Code,string Market,string Status);

    private static IReadOnlyList<VendorMarketObservation> MarketObservations(SqliteConnection connection)
    {
        using var command=connection.CreateCommand();
        command.CommandText="""
            SELECT UPPER(TRIM(CAST(json_extract(r.NormalizedJson,'$.VendorCode') AS TEXT))),
                   UPPER(TRIM(CAST(json_extract(r.NormalizedJson,'$.Marketplace') AS TEXT)))
            FROM ImportRuns i JOIN NormalizationRuns n ON n.Id=(SELECT MAX(n2.Id) FROM NormalizationRuns n2
                WHERE n2.ImportRunId=i.Id AND n2.ReportType=i.ReportType)
            JOIN NormalizedReportRows r ON r.NormalizationRunId=n.Id AND r.ReportType=i.ReportType
            WHERE i.Status='Imported' AND i.ReportType='Return_Summary' AND n.Status IN ('Completed','NeedsReview')
              AND json_type(r.NormalizedJson,'$.VendorCode')='text' AND json_type(r.NormalizedJson,'$.Marketplace')='text'
            GROUP BY 1,2 ORDER BY 1,2;
            """;
        using var reader=command.ExecuteReader();
        var pairs=new List<(string Code,string Market)>();
        while(reader.Read()){var code=reader.GetString(0);var market=reader.GetString(1);if(code.Length>0&&market.Length>0)pairs.Add((code,market));}
        return pairs.GroupBy(x=>x.Code,StringComparer.OrdinalIgnoreCase).SelectMany(g=>g.Select(x=>new VendorMarketObservation(x.Code,x.Market,
            g.Count()!=1?"Konflikt rynków":KnownMarkets.Contains(x.Market)?"Potwierdzony":"Nieznany rynek"))).ToArray();
    }
    public IReadOnlyList<VendorMarketObservation> ReadMarketObservations(){using var c=OpenChecked();return MarketObservations(c);}
    private static IReadOnlyDictionary<string,string> ReadVendorMarkets(SqliteConnection c)=>MarketObservations(c)
        .Where(x=>x.Status=="Potwierdzony").ToDictionary(x=>x.Code,x=>x.Market,StringComparer.OrdinalIgnoreCase);

    private sealed record FieldDefinition(string Key, string Kind, string[] Aliases);
    private sealed record RawCell(string Type, string Value, string? Format);
    private sealed record SourceRow(long Id, int SheetIndex, string SheetName, long RowNumber, string CellsJson);
    private sealed record SourceSheet(int Index, string Name, IReadOnlyList<SourceRow> Rows);
    private sealed record HeaderMapping(
        Dictionary<string, int> IndexByField,
        List<object> Mapped,
        List<object> Unmapped,
        List<string> MissingRequired,
        List<string> DuplicateFields);
    private sealed record PreparedRow(long SourceRowId, string SheetName, long SourceRowNumber,
        string? Market, string Status, string NormalizedJson, string WarningsJson);

    private static readonly IReadOnlyDictionary<string, FieldDefinition[]> Definitions = BuildDefinitions();
    private static readonly IReadOnlyDictionary<string, string[]> RequiredFields = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["Return_Items"] = ["ReturnId", "ShipmentRequestId", "VendorCode", "ReturnDate", "PurchaseOrder", "EAN", "Quantity"],
        ["Return_Summary"] = ["ReturnId", "ShipmentRequestId", "Marketplace", "VendorCode", "ReturnDate", "ReturnQuantity", "TotalCost", "CurrencyCode"],
        ["ShipmentsSummary"] = ["ShipmentId", "TrackingId", "Status", "ExpectedDeliveryDate", "Quantity", "VendorCode", "DispatchDate", "ReturnId"]
    };

    public IReadOnlyList<NormalizationResult> NormalizeAll(string reportType, bool pendingOnly = false)
    {
        if (!VendorReportImporter.Supports(reportType))
            throw new ArgumentException("Nieobsługiwany typ raportu.", nameof(reportType));

        var status = database.Read(); // also performs the explicit v1 -> v2 migration.
        if (!status.IsReady) throw new InvalidOperationException($"Baza niedostępna: {status.Error}");

        using var connection = OpenChecked();
        var imports = new List<(long Id, string FileName)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT i.Id,i.FileName FROM ImportRuns i
                WHERE i.ReportType=$type AND i.Status='Imported'
                AND ($pending=0 OR COALESCE((SELECT n.Status FROM NormalizationRuns n
                    WHERE n.ImportRunId=i.Id AND n.ReportType=i.ReportType ORDER BY n.Id DESC LIMIT 1),'Failed')='Failed')
                ORDER BY i.Id;
                """;
            command.Parameters.AddWithValue("$pending", pendingOnly ? 1 : 0);
            command.Parameters.AddWithValue("$type", reportType);
            using var reader = command.ExecuteReader();
            while (reader.Read()) imports.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        var vendorMarkets = ReadVendorMarkets(connection);
        var results = new List<NormalizationResult>();
        foreach (var item in imports)
            results.Add(NormalizeOne(connection, item.Id, item.FileName, reportType, vendorMarkets));
        return results;
    }

    public IReadOnlyList<NormalizationResult> ReadHistory(string reportType)
    {
        if (!VendorReportImporter.Supports(reportType)) throw new ArgumentException("Nieobsługiwany typ raportu.", nameof(reportType));
        using var connection = OpenChecked();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT n.Id,n.ImportRunId,i.FileName,n.Status,n.DataRowCount,n.WarningCount,n.ErrorCount,n.Message,n.CompletedUtc
            FROM NormalizationRuns n JOIN ImportRuns i ON i.Id=n.ImportRunId
            WHERE n.ReportType=$type ORDER BY n.Id DESC LIMIT 50;
            """;
        command.Parameters.AddWithValue("$type", reportType);
        using var reader = command.ExecuteReader();
        var rows = new List<NormalizationResult>();
        while (reader.Read())
            rows.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8)));
        return rows;
    }

    public string ReadHeaderMap(long normalizationRunId)
    {
        using var connection = OpenChecked();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT HeaderMapJson FROM NormalizationRuns WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", normalizationRunId);
        return command.ExecuteScalar() as string ?? throw new InvalidOperationException("Nie znaleziono mapowania nagłówków.");
    }

    public IReadOnlyList<NormalizedRowPreview> ReadPreview(long normalizationRunId)
    {
        using var connection = OpenChecked();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.SheetName,r.RowNumber,n.Market,n.ValidationStatus,n.NormalizedJson,n.WarningsJson
            FROM NormalizedReportRows n
            JOIN RawReportRows r ON r.Id=n.SourceRowId
            WHERE n.NormalizationRunId=$id
            ORDER BY r.SheetIndex,r.RowNumber LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$id", normalizationRunId);
        command.Parameters.AddWithValue("$limit", MaxPreviewRows);
        using var reader = command.ExecuteReader();
        var rows = new List<NormalizedRowPreview>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        return rows;
    }

    private NormalizationResult NormalizeOne(SqliteConnection connection, long importRunId, string fileName, string reportType, IReadOnlyDictionary<string,string> vendorMarkets)
    {
        var started = UtcNow();
        try
        {
            var sheets = LoadSourceSheets(connection, importRunId);
            if (sheets.Count == 0) throw new InvalidDataException("Import nie zawiera zapisanych wierszy źródłowych.");

            var prepared = new List<PreparedRow>();
            var sheetMaps = new List<object>();
            long warningCount = 0;
            long errorCount = 0;
            bool hasHeaderProblems = false;

            foreach (var sheet in sheets)
            {
                if (sheet.Rows.Count == 0) continue;
                var headerCells = DecodeCells(sheet.Rows[0].CellsJson);
                if (headerCells.Count > MaxHeaderColumns)
                    throw new InvalidDataException($"Arkusz {sheet.Name}: przekroczono limit kolumn nagłówka.");

                var headerNames = headerCells.Select(x => x?.Value ?? "").ToArray();
                var mapping = MapHeaders(reportType, headerNames);
                if (mapping.MissingRequired.Count > 0 || mapping.DuplicateFields.Count > 0 || mapping.Unmapped.Count > 0)
                    hasHeaderProblems = true;
                warningCount += mapping.MissingRequired.Count + mapping.DuplicateFields.Count + mapping.Unmapped.Count;

                sheetMaps.Add(new
                {
                    SheetIndex = sheet.Index,
                    SheetName = sheet.Name,
                    HeaderRow = sheet.Rows[0].RowNumber,
                    MappedColumns = mapping.Mapped,
                    UnmappedColumns = mapping.Unmapped,
                    MissingRequiredFields = mapping.MissingRequired,
                    DuplicateFields = mapping.DuplicateFields
                });

                foreach (var sourceRow in sheet.Rows.Skip(1))
                {
                    var cells = DecodeCells(sourceRow.CellsJson);
                    if (cells.All(IsBlank)) continue;
                    var rowWarnings = new List<string>();
                    var normalized = new Dictionary<string, object?>(StringComparer.Ordinal);

                    foreach (var definition in Definitions[reportType])
                    {
                        if (!mapping.IndexByField.TryGetValue(definition.Key, out var index) || index >= cells.Count)
                        {
                            normalized[definition.Key] = null;
                            continue;
                        }

                        var cell = cells[index];
                        var value = NormalizeValue(definition, cell, rowWarnings);
                        normalized[definition.Key] = value;
                    }

                    var market = ResolveMarket(normalized, vendorMarkets, rowWarnings, out var marketSource);
                    normalized["Market"] = market;
                    normalized["_MarketSource"] = marketSource;
                    normalized["_Source"] = new { Sheet = sheet.Name, RowNumber = sourceRow.RowNumber };

                    var unmappedValues = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var entry in mapping.Unmapped)
                    {
                        if (entry is not Dictionary<string, object> unmapped ||
                            !unmapped.TryGetValue("Index", out var rawIndex) ||
                            !int.TryParse(Convert.ToString(rawIndex, CultureInfo.InvariantCulture), out var columnIndex) ||
                            columnIndex < 0 || columnIndex >= cells.Count) continue;
                        var header = Convert.ToString(unmapped.GetValueOrDefault("Header"), CultureInfo.InvariantCulture) ?? $"Kolumna {columnIndex + 1}";
                        var raw = cells[columnIndex];
                        if (!IsBlank(raw)) unmappedValues[header] = raw!.Value;
                    }
                    if (unmappedValues.Count > 0) normalized["_UnmappedColumns"] = unmappedValues;

                    // Extra cells are tolerated only when blank (Amazon CSV exports can append an empty field).
                    if (cells.Count > headerNames.Length && cells.Skip(headerNames.Length).Any(x => !IsBlank(x)))
                        rowWarnings.Add("Wiersz zawiera niepuste komórki poza zakresem rozpoznanego nagłówka.");

                    warningCount += rowWarnings.Count;
                    var rowStatus = rowWarnings.Count > 0 || hasHeaderProblems ? "NeedsReview" : "OK";
                    prepared.Add(new(sourceRow.Id, sheet.Name, sourceRow.RowNumber, market, rowStatus,
                        JsonSerializer.Serialize(normalized, JsonOptions), JsonSerializer.Serialize(rowWarnings, JsonOptions)));
                }
            }

            var completed = UtcNow();
            var headerMapJson = JsonSerializer.Serialize(sheetMaps, JsonOptions);
            var dataRows = prepared.Count;
            var status = dataRows == 0 ? (hasHeaderProblems ? "NeedsReview" : "NoData")
                : (hasHeaderProblems || warningCount > 0 ? "NeedsReview" : "Completed");
            var message = status switch
            {
                "NoData" => "Rozpoznano nagłówki, ale raport nie zawiera wierszy danych.",
                "NeedsReview" => "Dane znormalizowano, ale wykryto ostrzeżenia lub niepełne mapowanie nagłówków. Sprawdź szczegóły.",
                _ => "Dane znormalizowano poprawnie. Surowe rekordy pozostały bez zmian."
            };

            using var transaction = connection.BeginTransaction();
            var runId = InsertNormalizationRun(connection, transaction, importRunId, reportType, started, completed,
                status, headerMapJson, dataRows, warningCount, errorCount, message);
            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO NormalizedReportRows
                    (NormalizationRunId,SourceRowId,ReportType,Market,ValidationStatus,NormalizedJson,WarningsJson)
                    VALUES($run,$source,$type,$market,$status,$json,$warnings);
                    """;
                var pRun = insert.Parameters.Add("$run", SqliteType.Integer);
                var pSource = insert.Parameters.Add("$source", SqliteType.Integer);
                var pType = insert.Parameters.Add("$type", SqliteType.Text);
                var pMarket = insert.Parameters.Add("$market", SqliteType.Text);
                var pStatus = insert.Parameters.Add("$status", SqliteType.Text);
                var pJson = insert.Parameters.Add("$json", SqliteType.Text);
                var pWarnings = insert.Parameters.Add("$warnings", SqliteType.Text);
                foreach (var row in prepared)
                {
                    pRun.Value = runId;
                    pSource.Value = row.SourceRowId;
                    pType.Value = reportType;
                    pMarket.Value = (object?)row.Market ?? DBNull.Value;
                    pStatus.Value = row.Status;
                    pJson.Value = row.NormalizedJson;
                    pWarnings.Value = row.WarningsJson;
                    insert.ExecuteNonQuery();
                }
            }
            transaction.Commit();
            return new(runId, importRunId, fileName, status, dataRows, warningCount, errorCount, message, completed);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Normalization for import {ImportRunId} failed: {ErrorType}", importRunId, ex.GetType().Name);
            var completed = UtcNow();
            var message = ex.Message.Length > 800 ? ex.Message[..800] : ex.Message;
            using var transaction = connection.BeginTransaction();
            var runId = InsertNormalizationRun(connection, transaction, importRunId, reportType, started, completed,
                "Failed", "[]", 0, 0, 1, message);
            transaction.Commit();
            return new(runId, importRunId, fileName, "Failed", 0, 0, 1, message, completed);
        }
    }

    private static List<SourceSheet> LoadSourceSheets(SqliteConnection connection, long importRunId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,SheetIndex,SheetName,RowNumber,CellsJson
            FROM RawReportRows WHERE ImportRunId=$id
            ORDER BY SheetIndex,RowNumber;
            """;
        command.Parameters.AddWithValue("$id", importRunId);
        using var reader = command.ExecuteReader();
        var grouped = new SortedDictionary<int, List<SourceRow>>();
        var names = new Dictionary<int, string>();
        while (reader.Read())
        {
            var index = reader.GetInt32(1);
            if (!grouped.TryGetValue(index, out var rows)) grouped[index] = rows = [];
            var name = reader.GetString(2);
            names[index] = name;
            rows.Add(new(reader.GetInt64(0), index, name, reader.GetInt64(3), reader.GetString(4)));
        }
        return grouped.Select(x => new SourceSheet(x.Key, names[x.Key], x.Value)).ToList();
    }

    private static List<RawCell?> DecodeCells(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Nieprawidłowy zapis surowego wiersza.");
        var cells = new List<RawCell?>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.Null) { cells.Add(null); continue; }
            if (element.ValueKind != JsonValueKind.Object) { cells.Add(new("other", element.ToString(), null)); continue; }
            var type = element.TryGetProperty("Type", out var typeValue) ? typeValue.GetString() ?? "other" : "other";
            var value = element.TryGetProperty("Value", out var valueValue) ? valueValue.GetString() ?? "" : "";
            var format = element.TryGetProperty("Format", out var formatValue) && formatValue.ValueKind != JsonValueKind.Null
                ? formatValue.GetString() : null;
            cells.Add(new(type, value, format));
        }
        return cells;
    }

    private static bool IsBlank(RawCell? cell) => cell is null || string.IsNullOrWhiteSpace(cell.Value);

    private static HeaderMapping MapHeaders(string reportType, IReadOnlyList<string> headers)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in Definitions[reportType])
            foreach (var alias in field.Aliases)
                aliases[NormalizeHeader(alias)] = field.Key;

        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        var mapped = new List<object>();
        var unmapped = new List<object>();
        var duplicates = new List<string>();
        for (var index = 0; index < headers.Count; index++)
        {
            var header = headers[index]?.Trim() ?? "";
            if (header.Length == 0) continue;
            var normalized = NormalizeHeader(header);
            if (aliases.TryGetValue(normalized, out var field))
            {
                if (map.ContainsKey(field)) { duplicates.Add(field); continue; }
                map[field] = index;
                mapped.Add(new { Field = field, ColumnIndex = index, SourceHeader = header });
            }
            else unmapped.Add(new Dictionary<string, object> { ["Index"] = index, ["Header"] = header });
        }
        var missing = RequiredFields[reportType].Where(x => !map.ContainsKey(x)).ToList();
        return new(map, mapped, unmapped, missing, duplicates.Distinct(StringComparer.Ordinal).ToList());
    }

    private static string NormalizeHeader(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) result.Append(char.ToLowerInvariant(ch));
        }
        return result.ToString().Normalize(NormalizationForm.FormC);
    }

    private static object? NormalizeValue(FieldDefinition field, RawCell? cell, List<string> warnings)
    {
        if (IsBlank(cell)) return null;
        var raw = cell!.Value.Trim();
        if (field.Kind == "date")
        {
            if (TryParseDate(cell, out var date)) return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            warnings.Add($"{field.Key}: nie rozpoznano daty '{Short(raw)}'.");
            return null;
        }
        if (field.Kind == "decimal")
        {
            if (TryParseDecimal(raw, out var number))
            {
                if ((field.Key is "Quantity" or "ReturnQuantity") && number != decimal.Truncate(number))
                    warnings.Add($"{field.Key}: ilość zawiera część ułamkową ({number.ToString(CultureInfo.InvariantCulture)}).");
                return number;
            }
            warnings.Add($"{field.Key}: nie rozpoznano wartości liczbowej '{Short(raw)}'.");
            return null;
        }
        if (field.Kind == "identifier")
        {
            var identifier = FormatIdentifier(cell);
            if (cell.Type == "number")
                warnings.Add($"{field.Key}: identyfikator pochodzi z komórki liczbowej Excela; sprawdź zera wiodące i dokładność.");
            return identifier;
        }
        if (field.Kind == "currency")
        {
            var currency = raw.ToUpperInvariant();
            if (currency is not ("EUR" or "PLN" or "GBP"))
                warnings.Add($"CurrencyCode: waluta '{Short(currency)}' nie znajduje się na aktualnej liście EUR/PLN/GBP.");
            return currency;
        }
        return raw;
    }

    private static string FormatIdentifier(RawCell cell)
    {
        if (cell.Type != "number") return cell.Value.Trim();
        if (!decimal.TryParse(cell.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return cell.Value.Trim();
        var integer = decimal.Truncate(number).ToString("0", CultureInfo.InvariantCulture);
        var format = (cell.Format ?? "").Split(';')[0].Trim();
        if (format.Length > 0 && format.All(ch => ch == '0') && format.Length <= 40)
            return integer.PadLeft(format.Length, '0');
        return number == decimal.Truncate(number)
            ? integer
            : number.ToString("0.############################", CultureInfo.InvariantCulture);
    }

    private static bool TryParseDecimal(string value, out decimal result)
    {
        result = 0;
        var text = value.Replace('\u00A0', ' ').Replace('\u202F', ' ').Trim();
        bool negative = text.StartsWith('(') && text.EndsWith(')');
        if (negative) text = text[1..^1];
        text = Regex.Replace(text, @"\s+", "");
        text = text.Replace("'", "").Replace("’", "");
        var comma = text.LastIndexOf(',');
        var dot = text.LastIndexOf('.');
        if (comma >= 0 && dot >= 0)
        {
            if (comma > dot) text = text.Replace(".", "").Replace(',', '.');
            else text = text.Replace(",", "");
        }
        else if (comma >= 0) text = text.Replace(',', '.');
        if (negative) text = "-" + text;
        return decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out result);
    }

    private static bool TryParseDate(RawCell cell, out DateTime result)
    {
        result = default;
        if (cell.Type == "datetime" && DateTime.TryParse(cell.Value, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out result)) return true;

        if (cell.Type == "number" && LooksLikeExcelDateFormat(cell.Format) &&
            double.TryParse(cell.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial))
        {
            try { result = DateTime.FromOADate(serial); return true; }
            catch (ArgumentException) { }
        }

        string[] formats = [
            "d/M/yyyy", "dd/MM/yyyy", "d/M/yy", "dd/MM/yy",
            "yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "M/d/yyyy", "MM/dd/yyyy"
        ];
        return DateTime.TryParseExact(cell.Value.Trim(), formats, CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out result);
    }

    private static bool LooksLikeExcelDateFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format)) return false;
        var clean = Regex.Replace(format.ToLowerInvariant(), "\\\\.|\"[^\"]*\"|\\[[^\\]]*\\]", "");
        return clean.Contains('y') && clean.Contains('d') && clean.Contains('m');
    }

    private static string? ResolveMarket(IReadOnlyDictionary<string, object?> fields,
        IReadOnlyDictionary<string,string> vendorMarkets, List<string> warnings, out string source)
    {
        var direct = fields.TryGetValue("Marketplace", out var marketplace) ? marketplace as string : null;
        if (!string.IsNullOrWhiteSpace(direct))
        {
            var market = direct.Trim().ToUpperInvariant();
            source = "Marketplace";
            if (!KnownMarkets.Contains(market)){warnings.Add($"Marketplace: nieznany kod rynku '{Short(market)}'.");return null;}
            return market;
        }

        if(fields.ContainsKey("Marketplace")){source="Unavailable";warnings.Add("Brak jawnego rynku w Return_Summary.");return null;}
        var vendor = fields.TryGetValue("VendorCode", out var code) ? code as string : null;
        if (!string.IsNullOrWhiteSpace(vendor) && vendorMarkets.TryGetValue(vendor.Trim(), out var mapped))
        {
            source = "VendorCodeMap";
            return mapped;
        }
        source = string.IsNullOrWhiteSpace(vendor) ? "Unavailable" : "UnknownVendorCode";
        if (!string.IsNullOrWhiteSpace(vendor)) warnings.Add($"Nie znaleziono mapowania rynku dla Vendor code '{Short(vendor)}'.");
        return null;
    }

    private static IReadOnlyDictionary<string, FieldDefinition[]> BuildDefinitions() => new Dictionary<string, FieldDefinition[]>(StringComparer.Ordinal)
    {
        ["Return_Items"] = [
            F("ReturnId", "identifier", "Return ID", "Identyfikator zwrotu"),
            F("ShipmentRequestId", "identifier", "Shipment request ID", "Identyfikator żądania wysyłki"),
            F("VendorCode", "text", "Vendor code", "Kod dostawcy"),
            F("ReturnDate", "date", "Return date", "Data zwrotu"),
            F("AuthorizationId", "identifier", "Authorization ID", "Identyfikator autoryzacji"),
            F("Reason", "text", "Reason", "Powód"),
            F("TrackingNumber", "identifier", "Tracking number", "Numer śledzenia"),
            F("PurchaseOrder", "identifier", "Purchase order", "Zlecenie zakupu (PO)"),
            F("DistributorDeliveryId", "identifier", "Distributor delivery ID", "Identyfikator przesyłki dystrybutora"),
            F("Warehouse", "text", "Warehouse", "Magazyn"),
            F("Carton", "text", "Carton", "Karton"),
            F("Carrier", "text", "Carrier", "Przewoźnik"),
            F("ASIN", "identifier", "ASIN"),
            F("EAN", "identifier", "EAN"),
            F("UPC", "identifier", "UPC"),
            F("Product", "text", "Product", "Produkt"),
            F("ProductLine", "text", "Product line", "Linia produktów"),
            F("Quantity", "decimal", "Quantity", "Ilość"),
            F("CostPerUnit", "decimal", "Cost per unit", "Koszt jednostkowy"),
            F("CurrencyCode", "currency", "Currency code", "Kod waluty"),
            F("TotalAmount", "decimal", "Total amount", "Całkowita kwota")
        ],
        ["Return_Summary"] = [
            F("ReturnDate", "date", "Return date", "Data zwrotu"),
            F("ShipmentRequestId", "identifier", "Shipment request ID", "Identyfikator żądania wysyłki"),
            F("ReturnId", "identifier", "Return ID", "Identyfikator zwrotu"),
            F("Marketplace", "text", "Marketplace", "Rynek"),
            F("AuthorizationId", "identifier", "Authorization ID", "Identyfikator autoryzacji"),
            F("VendorCode", "text", "Vendor code", "Kod dostawcy"),
            F("InvoiceNumber", "identifier", "Invoice number", "Numer faktury"),
            F("Warehouse", "text", "Warehouse", "Magazyn"),
            F("ReturnQuantity", "decimal", "Return quantity", "Ilość zwrotu"),
            F("TotalCost", "decimal", "Total cost", "Suma całkowita"),
            F("TotalCostWithTax", "decimal", "Total cost with tax", "Suma całkowita z podatkiem"),
            F("CurrencyCode", "currency", "Currency code", "Kod waluty"),
            F("AmazonVatId", "text", "Amazon EU Sarl VAT-ID", "Numer VAT Amazon EU Sarl")
        ],
        ["ShipmentsSummary"] = [
            F("ShipmentId", "identifier", "Shipment ID", "Identyfikator dostawy"),
            F("TrackingId", "identifier", "Tracking ID", "Identyfikator śledzenia dostawy"),
            F("Status", "text", "Status"),
            F("ExpectedDeliveryDate", "date", "Expected Delivery Date", "Oczekiwana data dostawy"),
            F("Warehouse", "text", "Warehouse", "Magazyn"),
            F("Quantity", "decimal", "Quantity", "Ilość"),
            F("Carrier", "text", "Carrier", "Przewoźnik"),
            F("VendorCode", "text", "Vendor Code", "Kod dostawcy"),
            F("DispatchDate", "date", "Dispatch date", "Data wysyłki"),
            F("OrderId", "identifier", "Order ID", "Identyfikator zamówienia"),
            F("ReturnId", "identifier", "Return ID", "Identyfikator zwrotu"),
            F("AuthorizedId", "identifier", "Authorised ID", "Authorized ID", "Autoryzowany identyfikator")
        ]
    };

    private static FieldDefinition F(string key, string kind, params string[] aliases) => new(key, kind, aliases);

    private static long InsertNormalizationRun(SqliteConnection connection, SqliteTransaction transaction,
        long importRunId, string reportType, string started, string completed, string status,
        string headerMapJson, long dataRows, long warnings, long errors, string? message)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO NormalizationRuns
            (ImportRunId,ReportType,StartedUtc,CompletedUtc,Status,HeaderMapJson,DataRowCount,WarningCount,ErrorCount,Message)
            VALUES($import,$type,$start,$done,$status,$map,$rows,$warnings,$errors,$message);
            """;
        command.Parameters.AddWithValue("$import", importRunId);
        command.Parameters.AddWithValue("$type", reportType);
        command.Parameters.AddWithValue("$start", started);
        command.Parameters.AddWithValue("$done", completed);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$map", headerMapJson);
        command.Parameters.AddWithValue("$rows", dataRows);
        command.Parameters.AddWithValue("$warnings", warnings);
        command.Parameters.AddWithValue("$errors", errors);
        command.Parameters.AddWithValue("$message", (object?)message ?? DBNull.Value);
        command.ExecuteNonQuery();
        command.CommandText = "SELECT last_insert_rowid();";
        command.Parameters.Clear();
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private SqliteConnection OpenChecked()
    {
        var status = database.Read();
        if (!status.IsReady) throw new InvalidOperationException($"Baza niedostępna: {status.Error}");
        var connection = new SqliteConnection(database.GetConnectionString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            if (Convert.ToInt32(command.ExecuteScalar()) != ArcSchema.Version)
                throw new InvalidOperationException("Nieobsługiwana wersja schematu SQLite.");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static string Short(string value) => value.Length > 60 ? value[..60] + "…" : value;
    private static string UtcNow() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
}
