using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BLG.ARC.Web.Persistence;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record DeduplicationRunSummary(
    long Id, string ReportType, string Status, long SourceImportCount, long SourceRowCount,
    long PositionCount, long DuplicateRowsInFileCount, long NewCount, long RepeatedCount,
    long ChangedCount, long AmbiguousCount, long NeedsReviewCount, string? Message, string CompletedUtc);

public sealed record DeduplicationResultPreview(
    long Id, long SourceImportRunId, string FileName, string? BusinessKey, string MatchStatus,
    string ValidationStatus, long SourceRowCount, long DuplicateRowsInFile,
    string? QuantityTotal, string? PreviousQuantity, string DetailsJson, string AggregatedJson);

/// <summary>
/// ARC-008 performs conservative, report-by-report business deduplication.
/// It never updates or deletes raw or normalized source rows.
/// </summary>
public sealed class BusinessDeduplicationService(ArcDatabaseService database, ILogger<BusinessDeduplicationService> logger)
{
    private sealed record ImportInfo(long Id, string FileName, long NormalizationRunId);
    private sealed record SourceRow(long Id, string SheetName, long RowNumber, string ValidationStatus,
        string NormalizedJson, string WarningsJson, JsonObject Data);
    private sealed record Identity(string? BusinessKey, string? RelaxedKey, bool NeedsReview, string? Issue);
    private sealed record Position(string? BusinessKey, string? RelaxedKey, IReadOnlyList<SourceRow> Rows,
        string AggregatedJson, string Fingerprint, string? QuantityTotal, bool NeedsReview,
        IReadOnlyList<string> Warnings, IReadOnlyList<string> ConflictingFields, string? IdentityIssue);
    private sealed record StateObservation(string BusinessKey, string RelaxedKey, string Fingerprint,
        string? Quantity, string FileName, bool Trusted);
    private sealed record ResultToSave(long ImportId, long NormalizationRunId, string FileName,
        string? BusinessKey, string? RelaxedKey, string MatchStatus, string ValidationStatus,
        long SourceRowCount, long DuplicateRowsInFile, string? QuantityTotal, string? PreviousQuantity,
        string? Fingerprint, string AggregatedJson, string SourceRowIdsJson, string DetailsJson);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public IReadOnlyList<DeduplicationRunSummary> ReadHistory(string reportType)
    {
        EnsureReportType(reportType);
        using var connection = OpenChecked();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,ReportType,Status,SourceImportCount,SourceRowCount,PositionCount,
                   DuplicateRowsInFileCount,NewCount,RepeatedCount,ChangedCount,AmbiguousCount,
                   NeedsReviewCount,Message,CompletedUtc
            FROM DeduplicationRuns
            WHERE ReportType=$type
            ORDER BY Id DESC LIMIT 30;
            """;
        command.Parameters.AddWithValue("$type", reportType);
        using var reader = command.ExecuteReader();
        var rows = new List<DeduplicationRunSummary>();
        while (reader.Read())
            rows.Add(ReadRun(reader));
        return rows;
    }

    public DeduplicationRunSummary ReadRun(long runId)
    {
        using var connection = OpenChecked();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,ReportType,Status,SourceImportCount,SourceRowCount,PositionCount,
                   DuplicateRowsInFileCount,NewCount,RepeatedCount,ChangedCount,AmbiguousCount,
                   NeedsReviewCount,Message,CompletedUtc
            FROM DeduplicationRuns WHERE Id=$id;
            """;
        command.Parameters.AddWithValue("$id", runId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Nie znaleziono przebiegu deduplikacji.");
        return ReadRun(reader);
    }

    public IReadOnlyList<DeduplicationResultPreview> ReadResults(long runId, int limit = 1000)
    {
        using var connection = OpenChecked();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,SourceImportRunId,FileName,BusinessKey,MatchStatus,ValidationStatus,
                   SourceRowCount,DuplicateRowsInFile,QuantityTotal,PreviousQuantity,DetailsJson,AggregatedJson
            FROM DeduplicationResults
            WHERE DeduplicationRunId=$id
            ORDER BY
                CASE MatchStatus
                    WHEN 'NeedsReview' THEN 1
                    WHEN 'Ambiguous' THEN 2
                    WHEN 'Changed' THEN 3
                    WHEN 'New' THEN 4
                    ELSE 5
                END,
                SourceImportRunId,Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$id", runId);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 5000));
        using var reader = command.ExecuteReader();
        var rows = new List<DeduplicationResultPreview>();
        while (reader.Read())
            rows.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetInt64(6), reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetString(10), reader.GetString(11)));
        return rows;
    }

    public DeduplicationRunSummary Run(string reportType)
    {
        EnsureReportType(reportType);
        var databaseStatus = database.Read();
        if (!databaseStatus.IsReady)
            throw new InvalidOperationException($"Baza niedostępna: {databaseStatus.Error}");

        var started = UtcNow();
        try
        {
            using var connection = OpenChecked();
            var imports = LoadImports(connection, reportType);
            var results = new List<ResultToSave>();
            var exactState = new Dictionary<string, StateObservation>(StringComparer.Ordinal);
            var relaxedState = new Dictionary<string, List<StateObservation>>(StringComparer.Ordinal);

            long sourceRows = 0;
            long positions = 0;
            long duplicateRows = 0;
            long newCount = 0;
            long repeatedCount = 0;
            long changedCount = 0;
            long ambiguousCount = 0;
            long reviewCount = 0;

            foreach (var import in imports.OrderBy(x => x.Id))
            {
                var rows = LoadRows(connection, import);
                sourceRows += rows.Count;
                var groupedPositions = BuildPositions(reportType, rows);
                positions += groupedPositions.Count;

                foreach (var position in groupedPositions)
                {
                    duplicateRows += Math.Max(0, position.Rows.Count - 1);
                    var matchStatus = "NeedsReview";
                    string? previousQuantity = null;
                    string? previousFile = null;
                    string? candidateKey = null;
                    string? candidateStatus = null;

                    if (!position.NeedsReview && position.BusinessKey is not null && position.RelaxedKey is not null)
                    {
                        if (exactState.TryGetValue(position.BusinessKey, out var exact))
                        {
                            previousQuantity = exact.Quantity;
                            previousFile = exact.FileName;
                            if (!exact.Trusted)
                            {
                                matchStatus = "NeedsReview";
                                candidateStatus = "Wcześniejsza obserwacja tego klucza wymaga weryfikacji.";
                            }
                            else if (string.Equals(exact.Fingerprint, position.Fingerprint, StringComparison.Ordinal))
                            {
                                matchStatus = "Repeated";
                            }
                            else
                            {
                                matchStatus = "Changed";
                                candidateStatus = "Dane tej samej pozycji różnią się od poprzedniego importu.";
                            }
                        }
                        else if (relaxedState.TryGetValue(position.RelaxedKey, out var candidates) &&
                                 candidates.Any(x => !string.Equals(x.BusinessKey, position.BusinessKey, StringComparison.Ordinal)))
                        {
                            var candidate = candidates.Last(x => !string.Equals(x.BusinessKey, position.BusinessKey, StringComparison.Ordinal));
                            matchStatus = "Ambiguous";
                            previousQuantity = candidate.Quantity;
                            previousFile = candidate.FileName;
                            candidateKey = candidate.BusinessKey;
                            candidateStatus = "Podobny klucz VRET/PO/produktu występuje z innym identyfikatorem przesyłki. Nie łączymy automatycznie.";
                        }
                        else if (relaxedState.TryGetValue(position.RelaxedKey, out candidates) &&
                                 candidates.Any(x => string.Equals(x.BusinessKey, position.BusinessKey, StringComparison.Ordinal) && !x.Trusted))
                        {
                            matchStatus = "NeedsReview";
                            var candidate = candidates.Last(x => string.Equals(x.BusinessKey, position.BusinessKey, StringComparison.Ordinal));
                            previousQuantity = candidate.Quantity;
                            previousFile = candidate.FileName;
                            candidateStatus = "Wcześniejsza obserwacja tego klucza nie została uznana za wiarygodną.";
                        }
                        else
                        {
                            matchStatus = "New";
                        }
                    }
                    else
                    {
                        candidateStatus = position.IdentityIssue ?? "Dane źródłowe lub pola identyfikacyjne wymagają weryfikacji.";
                    }

                    switch (matchStatus)
                    {
                        case "New": newCount++; break;
                        case "Repeated": repeatedCount++; break;
                        case "Changed": changedCount++; break;
                        case "Ambiguous": ambiguousCount++; break;
                        default: reviewCount++; break;
                    }

                    var details = JsonSerializer.Serialize(new
                    {
                        PreviousFile = previousFile,
                        CandidateBusinessKey = candidateKey,
                        CandidateStatus = candidateStatus,
                        Warnings = position.Warnings,
                        ConflictingFields = position.ConflictingFields,
                        SourceRows = position.Rows.Select(x => new { x.Id, x.SheetName, x.RowNumber }),
                        DuplicateRowsInThisFile = Math.Max(0, position.Rows.Count - 1)
                    }, JsonOptions);

                    results.Add(new ResultToSave(
                        import.Id, import.NormalizationRunId, import.FileName,
                        position.BusinessKey, position.RelaxedKey, matchStatus,
                        position.NeedsReview ? "NeedsReview" : "OK",
                        position.Rows.Count, Math.Max(0, position.Rows.Count - 1),
                        position.QuantityTotal, previousQuantity, position.Fingerprint,
                        position.AggregatedJson,
                        JsonSerializer.Serialize(position.Rows.Select(x => x.Id)),
                        details));

                    // Only trusted New/Changed observations become the comparison baseline.
                    // Ambiguous and review-required observations are retained in the relaxed index,
                    // but they never silently replace a trusted business identity.
                    if (position.BusinessKey is not null && position.RelaxedKey is not null)
                    {
                        if (matchStatus is "New" or "Changed")
                        {
                            var observation = new StateObservation(position.BusinessKey, position.RelaxedKey,
                                position.Fingerprint, position.QuantityTotal, import.FileName, true);
                            exactState[position.BusinessKey] = observation;
                            AddRelaxed(relaxedState, observation);
                        }
                        else if (matchStatus is "Ambiguous" or "NeedsReview")
                        {
                            var observation = new StateObservation(position.BusinessKey, position.RelaxedKey,
                                position.Fingerprint, position.QuantityTotal, import.FileName, false);
                            AddRelaxed(relaxedState, observation);
                        }
                    }
                }
            }

            var completed = UtcNow();
            var status = imports.Count == 0 || sourceRows == 0 ? "NoData"
                : (reviewCount > 0 || ambiguousCount > 0 || changedCount > 0 ? "NeedsReview" : "Completed");
            var message = status switch
            {
                "NoData" => "Brak znormalizowanych danych dla wybranego rodzaju raportu.",
                "NeedsReview" => "Analiza zakończona. Wykryto zmiany, niejednoznaczne dopasowania lub rekordy wymagające weryfikacji. Niczego nie usunięto ani nie scalono automatycznie.",
                _ => "Analiza zakończona. Powtórzenia między importami rozpoznano bez ponownego sumowania ilości."
            };

            using var transaction = connection.BeginTransaction();
            var runId = InsertRun(connection, transaction, reportType, started, completed, status,
                imports.Count, sourceRows, positions, duplicateRows, newCount, repeatedCount,
                changedCount, ambiguousCount, reviewCount, message);
            InsertResults(connection, transaction, runId, reportType, results);
            transaction.Commit();
            return ReadRun(runId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Business deduplication failed for {ReportType}.", reportType);
            using var connection = OpenChecked();
            using var transaction = connection.BeginTransaction();
            var completed = UtcNow();
            var message = ex.Message.Length > 800 ? ex.Message[..800] : ex.Message;
            var runId = InsertRun(connection, transaction, reportType, started, completed, "Failed",
                0, 0, 0, 0, 0, 0, 0, 0, 0, message);
            transaction.Commit();
            return ReadRun(runId);
        }
    }

    private static List<ImportInfo> LoadImports(SqliteConnection connection, string reportType)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.Id,i.FileName,n.Id
            FROM ImportRuns i
            JOIN NormalizationRuns n ON n.Id=(
                SELECT MAX(n2.Id) FROM NormalizationRuns n2
                WHERE n2.ImportRunId=i.Id AND n2.Status IN ('Completed','NeedsReview','NoData')
            )
            WHERE i.ReportType=$type AND i.Status='Imported'
            ORDER BY i.Id;
            """;
        command.Parameters.AddWithValue("$type", reportType);
        using var reader = command.ExecuteReader();
        var rows = new List<ImportInfo>();
        while (reader.Read()) rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2)));
        return rows;
    }

    private static List<SourceRow> LoadRows(SqliteConnection connection, ImportInfo import)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT n.SourceRowId,r.SheetName,r.RowNumber,n.ValidationStatus,n.NormalizedJson,n.WarningsJson
            FROM NormalizedReportRows n
            JOIN RawReportRows r ON r.Id=n.SourceRowId
            WHERE n.NormalizationRunId=$id
            ORDER BY r.SheetIndex,r.RowNumber;
            """;
        command.Parameters.AddWithValue("$id", import.NormalizationRunId);
        using var reader = command.ExecuteReader();
        var rows = new List<SourceRow>();
        while (reader.Read())
        {
            var json = reader.GetString(4);
            var data = JsonNode.Parse(json) as JsonObject
                ?? throw new InvalidDataException($"Nieprawidłowy JSON normalizacji, SourceRowId={reader.GetInt64(0)}.");
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2),
                reader.GetString(3), json, reader.GetString(5), data));
        }
        return rows;
    }

    private static List<Position> BuildPositions(string reportType, IReadOnlyList<SourceRow> rows)
    {
        var groups = new Dictionary<string, List<(SourceRow Row, Identity Identity)>>(StringComparer.Ordinal);
        var invalid = new List<(SourceRow Row, Identity Identity)>();

        foreach (var row in rows)
        {
            var identity = BuildIdentity(reportType, row.Data);
            if (identity.BusinessKey is null)
            {
                invalid.Add((row, identity));
                continue;
            }
            if (!groups.TryGetValue(identity.BusinessKey, out var list))
                groups[identity.BusinessKey] = list = [];
            list.Add((row, identity));
        }

        var positions = new List<Position>();
        foreach (var group in groups.Values)
        {
            var groupRows = group.Select(x => x.Row).ToList();
            var identity = group[0].Identity;
            positions.Add(BuildPosition(reportType, identity, groupRows));
        }

        foreach (var item in invalid)
            positions.Add(BuildPosition(reportType, item.Identity, [item.Row]));

        return positions.OrderBy(x => x.Rows.Min(r => r.Id)).ToList();
    }

    private static Position BuildPosition(string reportType, Identity identity, IReadOnlyList<SourceRow> rows)
    {
        var objects = rows.Select(x => (JsonObject)x.Data.DeepClone()).ToList();
        var aggregate = (JsonObject)objects[0].DeepClone();
        aggregate.Remove("_Source");
        aggregate.Remove("_MarketSource");

        var sumFields = reportType switch
        {
            "Return_Items" => new[] { "Quantity", "TotalAmount" },
            "Return_Summary" => new[] { "ReturnQuantity", "TotalCost", "TotalCostWithTax" },
            "ShipmentsSummary" => new[] { "Quantity" },
            _ => Array.Empty<string>()
        };

        var incompleteSumFields = new List<string>();
        var requiredSumFields = reportType switch
        {
            "Return_Items" => new HashSet<string>(new[] { "Quantity" }, StringComparer.Ordinal),
            "Return_Summary" => new HashSet<string>(new[] { "ReturnQuantity", "TotalCost" }, StringComparer.Ordinal),
            "ShipmentsSummary" => new HashSet<string>(new[] { "Quantity" }, StringComparer.Ordinal),
            _ => new HashSet<string>(StringComparer.Ordinal)
        };

        foreach (var field in sumFields)
        {
            var values = objects.Select(x => TryDecimal(x[field], out var number) ? (decimal?)number : null).ToList();
            if (values.Any(x => x.HasValue))
            {
                if (values.Any(x => !x.HasValue))
                {
                    aggregate[field] = null;
                    incompleteSumFields.Add(field);
                }
                else
                    aggregate[field] = JsonValue.Create(values.Sum(x => x!.Value));
            }
            else if (requiredSumFields.Contains(field))
            {
                incompleteSumFields.Add(field);
            }
        }

        var conflicts = new List<string>();
        var ignored = new HashSet<string>(sumFields.Concat(new[] { "_Source", "_MarketSource" }), StringComparer.Ordinal);
        var propertyNames = objects.SelectMany(x => x.Select(p => p.Key)).Distinct(StringComparer.Ordinal);
        foreach (var property in propertyNames)
        {
            if (ignored.Contains(property)) continue;
            var values = objects.Select(x => x[property]?.ToJsonString() ?? "null").Distinct(StringComparer.Ordinal).Take(2).Count();
            if (values > 1) conflicts.Add(property);
        }

        var warnings = rows.SelectMany(x => ReadWarnings(x.WarningsJson)).Distinct(StringComparer.Ordinal).ToList();
        if (rows.Any(x => x.ValidationStatus != "OK"))
            warnings.Add("Co najmniej jeden wiersz źródłowy ma status walidacji „Do weryfikacji”.");
        if (conflicts.Count > 0)
            warnings.Add("Powtarzające się pozycje mają różne wartości pól niepodlegających sumowaniu.");
        if (incompleteSumFields.Count > 0)
            warnings.Add("Nie można bezpiecznie zsumować brakujących wartości pól: " + string.Join(", ", incompleteSumFields.Distinct(StringComparer.Ordinal)) + ".");

        var quantityField = reportType switch
        {
            "Return_Items" => "Quantity",
            "Return_Summary" => "ReturnQuantity",
            "ShipmentsSummary" => "Quantity",
            _ => "Quantity"
        };
        var quantity = aggregate[quantityField];
        var quantityText = quantity is null ? null : quantity.ToJsonString();

        var aggregateJson = aggregate.ToJsonString(JsonOptions);
        var fingerprint = Fingerprint(aggregateJson);
        var needsReview = identity.NeedsReview || rows.Any(x => x.ValidationStatus != "OK") || conflicts.Count > 0 || incompleteSumFields.Count > 0;

        return new(identity.BusinessKey, identity.RelaxedKey, rows, aggregateJson, fingerprint,
            quantityText, needsReview, warnings, conflicts, identity.Issue);
    }

    private static Identity BuildIdentity(string reportType, JsonObject data)
    {
        var returnId = NormalizePart(GetText(data, "ReturnId"));
        var vendor = NormalizePart(GetText(data, "VendorCode"));
        var market = NormalizePart(GetText(data, "Market") ?? GetText(data, "Marketplace"));

        if (reportType == "Return_Items")
        {
            var po = NormalizePart(GetText(data, "PurchaseOrder"));
            var ean = NormalizePart(GetText(data, "EAN"));
            var product = NormalizePart(GetText(data, "Product"));
            var productKey = ean ?? product;
            var shipmentRequest = NormalizePart(GetText(data, "ShipmentRequestId"));
            var tracking = NormalizePart(GetText(data, "TrackingNumber"));
            if (returnId is null || po is null || vendor is null || productKey is null)
                return new(null, null, true, "Brak jednego z pól identyfikacyjnych: Return ID, PO, Vendor code oraz EAN lub Product.");
            var issue = ean is null ? "Brak EAN – do identyfikacji użyto nazwy produktu. Wymagana weryfikacja." : null;
            var strict = MakeKey("Return_Items", returnId, po, vendor, market, productKey, shipmentRequest, tracking);
            var relaxed = MakeKey("Return_Items", returnId, po, vendor, market, productKey);
            return new(strict, relaxed, issue is not null, issue);
        }

        if (reportType == "Return_Summary")
        {
            var shipmentRequest = NormalizePart(GetText(data, "ShipmentRequestId"));
            if (returnId is null || vendor is null || market is null)
                return new(null, null, true, "Brak Return ID, Vendor code lub rynku – nie można bezpiecznie zidentyfikować podsumowania.");
            var strict = MakeKey("Return_Summary", returnId, vendor, market, shipmentRequest);
            var relaxed = MakeKey("Return_Summary", returnId, vendor, market);
            return new(strict, relaxed, false, null);
        }

        if (reportType == "ShipmentsSummary")
        {
            var shipmentId = NormalizePart(GetText(data, "ShipmentId"));
            var trackingId = NormalizePart(GetText(data, "TrackingId"));
            if (returnId is null || vendor is null || (shipmentId is null && trackingId is null))
                return new(null, null, true, "Brak Return ID, Vendor code oraz identyfikatora Shipment ID lub Tracking ID.");
            var strict = MakeKey("ShipmentsSummary", returnId, vendor, market, shipmentId, trackingId);
            var relaxed = MakeKey("ShipmentsSummary", returnId, vendor, market, shipmentId);
            return new(strict, relaxed, false, null);
        }

        return new(null, null, true, "Nieobsługiwany rodzaj raportu.");
    }

    private static void AddRelaxed(Dictionary<string, List<StateObservation>> index, StateObservation observation)
    {
        if (!index.TryGetValue(observation.RelaxedKey, out var list))
            index[observation.RelaxedKey] = list = [];
        list.Add(observation);
    }

    private static string? GetText(JsonObject data, string key)
    {
        if (!data.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        var raw = node.ToJsonString();
        return raw == "null" ? null : raw.Trim('"');
    }

    private static string? NormalizePart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = Regex.Replace(value.Trim(), @"\s+", " ").ToUpperInvariant();
        return normalized.Length == 0 ? null : normalized;
    }

    private static string MakeKey(params string?[] parts) =>
        string.Join("|", parts.Select(x => $"{(x ?? "").Length}:{x ?? ""}"));

    private static bool TryDecimal(JsonNode? node, out decimal value)
    {
        value = 0;
        if (node is null) return false;
        return decimal.TryParse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static IReadOnlyList<string> ReadWarnings(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            return document.RootElement.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString() ?? "")
                .Where(x => x.Length > 0).ToArray();
        }
        catch (JsonException) { return ["Nie można odczytać ostrzeżeń normalizacji."]; }
    }

    private static string Fingerprint(string json)
    {
        using var document = JsonDocument.Parse(json);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteCanonical(writer, document.RootElement);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject()
                    .Where(x => x.Name is not ("_Source" or "_MarketSource"))
                    .OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static long InsertRun(SqliteConnection connection, SqliteTransaction transaction,
        string reportType, string started, string completed, string status,
        long importCount, long sourceRows, long positions, long duplicateRows,
        long newCount, long repeatedCount, long changedCount, long ambiguousCount,
        long reviewCount, string? message)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO DeduplicationRuns
            (ReportType,StartedUtc,CompletedUtc,Status,SourceImportCount,SourceRowCount,PositionCount,
             DuplicateRowsInFileCount,NewCount,RepeatedCount,ChangedCount,AmbiguousCount,NeedsReviewCount,Message)
            VALUES($type,$started,$completed,$status,$imports,$rows,$positions,$duplicates,
                   $new,$repeated,$changed,$ambiguous,$review,$message);
            """;
        command.Parameters.AddWithValue("$type", reportType);
        command.Parameters.AddWithValue("$started", started);
        command.Parameters.AddWithValue("$completed", completed);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$imports", importCount);
        command.Parameters.AddWithValue("$rows", sourceRows);
        command.Parameters.AddWithValue("$positions", positions);
        command.Parameters.AddWithValue("$duplicates", duplicateRows);
        command.Parameters.AddWithValue("$new", newCount);
        command.Parameters.AddWithValue("$repeated", repeatedCount);
        command.Parameters.AddWithValue("$changed", changedCount);
        command.Parameters.AddWithValue("$ambiguous", ambiguousCount);
        command.Parameters.AddWithValue("$review", reviewCount);
        command.Parameters.AddWithValue("$message", (object?)message ?? DBNull.Value);
        command.ExecuteNonQuery();
        using var idCommand = connection.CreateCommand();
        idCommand.Transaction = transaction;
        idCommand.CommandText = "SELECT last_insert_rowid();";
        return Convert.ToInt64(idCommand.ExecuteScalar());
    }

    private static void InsertResults(SqliteConnection connection, SqliteTransaction transaction,
        long runId, string reportType, IReadOnlyList<ResultToSave> results)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO DeduplicationResults
            (DeduplicationRunId,ReportType,SourceImportRunId,SourceNormalizationRunId,FileName,
             BusinessKey,RelaxedKey,MatchStatus,ValidationStatus,SourceRowCount,DuplicateRowsInFile,
             QuantityTotal,PreviousQuantity,Fingerprint,AggregatedJson,SourceRowIdsJson,DetailsJson)
            VALUES($run,$type,$import,$normalization,$file,$key,$relaxed,$match,$validation,$rowcount,
                   $duplicates,$quantity,$previous,$fingerprint,$json,$sourceids,$details);
            """;
        var p = new Dictionary<string, SqliteParameter>
        {
            ["$run"] = command.Parameters.Add("$run", SqliteType.Integer),
            ["$type"] = command.Parameters.Add("$type", SqliteType.Text),
            ["$import"] = command.Parameters.Add("$import", SqliteType.Integer),
            ["$normalization"] = command.Parameters.Add("$normalization", SqliteType.Integer),
            ["$file"] = command.Parameters.Add("$file", SqliteType.Text),
            ["$key"] = command.Parameters.Add("$key", SqliteType.Text),
            ["$relaxed"] = command.Parameters.Add("$relaxed", SqliteType.Text),
            ["$match"] = command.Parameters.Add("$match", SqliteType.Text),
            ["$validation"] = command.Parameters.Add("$validation", SqliteType.Text),
            ["$rowcount"] = command.Parameters.Add("$rowcount", SqliteType.Integer),
            ["$duplicates"] = command.Parameters.Add("$duplicates", SqliteType.Integer),
            ["$quantity"] = command.Parameters.Add("$quantity", SqliteType.Text),
            ["$previous"] = command.Parameters.Add("$previous", SqliteType.Text),
            ["$fingerprint"] = command.Parameters.Add("$fingerprint", SqliteType.Text),
            ["$json"] = command.Parameters.Add("$json", SqliteType.Text),
            ["$sourceids"] = command.Parameters.Add("$sourceids", SqliteType.Text),
            ["$details"] = command.Parameters.Add("$details", SqliteType.Text)
        };

        foreach (var item in results)
        {
            p["$run"].Value = runId;
            p["$type"].Value = reportType;
            p["$import"].Value = item.ImportId;
            p["$normalization"].Value = item.NormalizationRunId;
            p["$file"].Value = item.FileName;
            p["$key"].Value = (object?)item.BusinessKey ?? DBNull.Value;
            p["$relaxed"].Value = (object?)item.RelaxedKey ?? DBNull.Value;
            p["$match"].Value = item.MatchStatus;
            p["$validation"].Value = item.ValidationStatus;
            p["$rowcount"].Value = item.SourceRowCount;
            p["$duplicates"].Value = item.DuplicateRowsInFile;
            p["$quantity"].Value = (object?)item.QuantityTotal ?? DBNull.Value;
            p["$previous"].Value = (object?)item.PreviousQuantity ?? DBNull.Value;
            p["$fingerprint"].Value = (object?)item.Fingerprint ?? DBNull.Value;
            p["$json"].Value = item.AggregatedJson;
            p["$sourceids"].Value = item.SourceRowIdsJson;
            p["$details"].Value = item.DetailsJson;
            command.ExecuteNonQuery();
        }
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

    private static DeduplicationRunSummary ReadRun(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
            reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7),
            reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10), reader.GetInt64(11),
            reader.IsDBNull(12) ? null : reader.GetString(12), reader.GetString(13));

    private static void EnsureReportType(string reportType)
    {
        if (!VendorReportImporter.Supports(reportType))
            throw new ArgumentException("Nieobsługiwany rodzaj raportu.", nameof(reportType));
    }

    private static string UtcNow() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
}
