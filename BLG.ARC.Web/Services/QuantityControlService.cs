using System.Globalization;
using System.Text.Json;
using BLG.ARC.Web.Persistence;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record QuantitySnapshot(long ImportId, long NormalizationId, string FileName,
    string ReportType, string Market, int RowCount, decimal? Quantity, bool NeedsReview,
    string Note, string Signature);
public sealed record QuantityCheck(string ReturnId, string VendorCode, string Market,
    decimal? Declared, decimal? Items, long? CandidateImportId, string Status, string Note,
    IReadOnlyList<QuantitySnapshot> Snapshots);
public sealed record QuantityControlReport(DateTimeOffset CheckedAt, int Imports, int PendingImports,
    int UnassignedRows, IReadOnlyList<QuantityCheck> Returns, IReadOnlyList<string> ImportIssues);

// Read-only analysis. Each import is a separate observation, not an additive transaction.
public sealed class QuantityControlService(ArcDatabaseService database)
{
    private sealed record Source(long ImportId, long NormalizationId, string FileName,
        string Type, string Market, bool Review, decimal? Quantity, string Signature);
    private sealed record ReturnKey(string VendorCode, string ReturnId);
    private static readonly HashSet<string> Markets = new(StringComparer.Ordinal)
        { "DE", "FR", "BE", "SE", "NL", "PL", "UK", "ES", "IT" };

    public QuantityControlReport Analyze()
    {
        var state=database.Read();if(!state.IsReady)throw new InvalidOperationException(state.Error);
        var builder = new SqliteConnectionStringBuilder(database.GetConnectionString())
            { Mode = SqliteOpenMode.ReadOnly };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using (var version = connection.CreateCommand())
        {
            version.CommandText = "PRAGMA user_version;";
            if (Convert.ToInt32(version.ExecuteScalar()) != ArcSchema.Version)
                throw new InvalidOperationException("Nieobsługiwana wersja bazy. Najpierw otwórz panel Baza danych.");
        }
        using var transaction = connection.BeginTransaction(deferred: true);
        var result = Analyze(connection, transaction);
        transaction.Commit();
        return result;
    }

    internal static QuantityControlReport Analyze(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Latest attempt, including a failure. Never mix multiple normalization versions of one import.
        command.CommandText = """
            SELECT i.Id,i.FileName,i.ReportType,n.Id,n.Status,r.Id,r.Market,r.ValidationStatus,r.NormalizedJson
            FROM ImportRuns i
            LEFT JOIN NormalizationRuns n ON n.Id=(
                SELECT MAX(n2.Id) FROM NormalizationRuns n2 WHERE n2.ImportRunId=i.Id AND n2.ReportType=i.ReportType)
            LEFT JOIN NormalizedReportRows r ON r.NormalizationRunId=n.Id AND r.ReportType=i.ReportType
                AND n.Status IN ('Completed','NeedsReview','NoData')
            WHERE i.Status='Imported' AND i.ReportType IN ('Return_Items','Return_Summary')
            ORDER BY i.Id,r.Id;
            """;
        using var reader = command.ExecuteReader();
        var groups = new Dictionary<ReturnKey,List<Source>>();
        var imports = new HashSet<long>();
        var pending = new HashSet<long>();
        var issues = new List<string>();
        int unassigned = 0;
        while (reader.Read())
        {
            var importId = reader.GetInt64(0);
            var fileName = reader.GetString(1);
            var type = reader.GetString(2);
            imports.Add(importId);
            var normalizationStatus = reader.IsDBNull(4) ? null : reader.GetString(4);
            if (normalizationStatus is null or "Failed" || (reader.IsDBNull(5) && normalizationStatus != "NoData"))
            {
                if (pending.Add(importId)) issues.Add($"Import #{importId} · {fileName}: brak aktualnej normalizacji z danymi lub poprawnego pustego raportu.");
                continue;
            }
            if (reader.IsDBNull(5)) continue; // confirmed NoData
            try
            {
                using var doc = JsonDocument.Parse(reader.GetString(8));
                var root = doc.RootElement;
                var vendor = Key(Text(root,"VendorCode"));
                var returnId = Key(Text(root,"ReturnId"));
                if (vendor.Length == 0 || returnId.Length == 0) { unassigned++; continue; }
                var market = Key(reader.IsDBNull(6) ? null : reader.GetString(6));
                var qty = Quantity(root, type == "Return_Items" ? "Quantity" : "ReturnQuantity");
                bool review = reader.GetString(7) != "OK" || !Markets.Contains(market) || qty is null;
                if (type == "Return_Items" && (string.IsNullOrWhiteSpace(Text(root,"EAN")) || string.IsNullOrWhiteSpace(Text(root,"PurchaseOrder")))) review = true;
                var key = new ReturnKey(vendor,returnId);
                if (!groups.TryGetValue(key,out var rows)) groups[key] = rows = [];
                rows.Add(new(importId,reader.GetInt64(3),fileName,type,market,review,qty,Signature(root)));
            }
            catch (JsonException) { unassigned++; }
            catch (InvalidOperationException) { unassigned++; }
        }
        var results = groups.Select(x => Compare(x.Key,x.Value))
            .OrderBy(x => x.Status == "Zgodne" ? 1 : 0).ThenBy(x=>x.ReturnId,StringComparer.Ordinal)
            .ThenBy(x=>x.VendorCode,StringComparer.Ordinal).ToArray();
        return new(DateTimeOffset.Now,imports.Count,pending.Count,unassigned,results,issues);
    }

    private static QuantityCheck Compare(ReturnKey key, List<Source> rows)
    {
        var snapshots = rows.GroupBy(x => new { x.ImportId,x.NormalizationId,x.FileName,x.Type })
            .Select(g => MakeSnapshot(g.ToArray())).OrderBy(x => x.ImportId).ToArray();
        var summaries = snapshots.Where(x=>x.ReportType=="Return_Summary").ToArray();
        var items = snapshots.Where(x=>x.ReportType=="Return_Items").ToArray();
        var markets = rows.Select(x=>x.Market).Where(x=>x.Length>0).Distinct().Order().ToArray();
        var market = markets.Length == 0 ? "—" : string.Join(", ",markets);
        QuantityCheck Result(string status,string note,decimal? declared=null,QuantitySnapshot? candidate=null) =>
            new(key.ReturnId,key.VendorCode,market,declared,candidate?.Quantity,candidate?.ImportId,status,note,snapshots);
        if (markets.Length > 1) return Result("Do weryfikacji","Sprzeczne rynki dla tego samego konta i Return ID.");
        if (summaries.Length == 0) return Result("Brak Summary","Brak deklaracji ilości dla tego zwrotu. Nie wybieramy ilości automatycznie.");
        if (summaries.Any(x=>x.Quantity is null)) return Result("Do weryfikacji","Co najmniej jeden raport Summary ma niejednoznaczną lub błędną ilość.");
        var declaredValues = summaries.Select(x=>x.Quantity!.Value).Distinct().ToArray();
        if (declaredValues.Length != 1) return Result("Do weryfikacji","Różne deklaracje ilości w Summary. Nie wybieramy automatycznie najnowszego importu.");
        var declared = declaredValues[0];
        if (items.Length == 0) return Result("Brak Items","Brak pozycji produktowych dla tego zwrotu.",declared);
        var matches = items.Where(x=>x.Quantity==declared).ToArray();
        if (matches.Length == 0)
        {
            // A missing/invalid quantity is not a proven discrepancy.
            if (items.Any(x=>x.Quantity is null)) return Result("Do weryfikacji","Brak kompletnych wartości ilości w co najmniej jednym pliku Items.",declared);
            return Result("Niezgodność ilości","Żaden pojedynczy plik Items nie odpowiada deklaracji. Nie sumujemy różnych plików.",declared);
        }
        if (matches.Select(x=>x.Signature).Distinct(StringComparer.Ordinal).Count()>1)
            return Result("Do weryfikacji","Kilka różnych zestawów pozycji daje deklarowaną ilość. Nie wybieramy żadnego automatycznie.",declared);
        // Import ID is only a deterministic tie breaker between identical candidates, not a source report date.
        var candidate = matches.OrderByDescending(x=>!x.NeedsReview).ThenByDescending(x=>x.ImportId).First();
        if (summaries.Any(x=>x.NeedsReview) || items.Any(x=>x.NeedsReview) ||
            summaries.Select(x=>x.Signature).Distinct(StringComparer.Ordinal).Count()>1 ||
            items.Any(x=>x.Quantity!=declared))
            return Result("Zgodny wariant – sprawdź","Znaleziono zestaw zgodny ilościowo, ale inne obserwacje lub ostrzeżenia wymagają kontroli. To nie jest zatwierdzona ilość.",declared,candidate);
        return Result("Zgodne","Ilość pojedynczego zestawu Items odpowiada Summary. Powtórzone zestawy nie zwiększają ilości.",declared,candidate);
    }

    private static QuantitySnapshot MakeSnapshot(Source[] rows)
    {
        var first = rows[0];
        bool summary = first.Type=="Return_Summary";
        bool review = rows.Any(x=>x.Review);
        decimal? qty = null;
        string note;
        if (summary)
        {
            // Summary is a declared total, not a line-item quantity. Multiple distinct rows are ambiguous.
            if (rows.Select(x=>x.Signature).Distinct(StringComparer.Ordinal).Count()==1 && rows.All(x=>x.Quantity.HasValue)) qty=first.Quantity;
            review |= rows.Length!=1 || qty is null;
            note = rows.Length!=1 ? "Kilka wierszy Summary: nie sumowano; wymagana kontrola." : "Deklaracja Summary.";
        }
        else
        {
            if (rows.All(x=>x.Quantity.HasValue))
            {
                try { qty=rows.Sum(x=>x.Quantity!.Value); }
                catch (OverflowException) { review=true; }
            }
            review |= qty is null;
            note="Suma wszystkich pozycji w jednym pliku Items, z zachowaniem powtórzeń wewnątrz pliku.";
        }
        // Multiset signature: ordering is irrelevant; multiplicity remains significant for Items.
        var signatures=rows.Select(x=>x.Signature);
        if (summary) signatures=signatures.Distinct(StringComparer.Ordinal);
        var signature=JsonSerializer.Serialize(signatures.Order(StringComparer.Ordinal).ToArray());
        return new(first.ImportId,first.NormalizationId,first.FileName,first.Type,first.Market,rows.Length,qty,review,note,signature);
    }

    private static string Key(string? value)=> (value??"").Trim().ToUpperInvariant();
    private static string? Text(JsonElement root,string name)=>root.TryGetProperty(name,out var p)&&p.ValueKind==JsonValueKind.String?p.GetString():null;
    private static decimal? Quantity(JsonElement root,string name)
    {
        if (!root.TryGetProperty(name,out var p)||p.ValueKind!=JsonValueKind.Number||!p.TryGetDecimal(out var n)||n<0||n!=decimal.Truncate(n)) return null;
        return n;
    }
    internal static string Signature(JsonElement root)
    {
        // All known normalized fields, except metadata. No equality based on quantity alone.
        using var stream=new MemoryStream();
        using(var writer=new Utf8JsonWriter(stream)) WriteCanonical(writer,root);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream.ToArray()));
    }
    private static void WriteCanonical(Utf8JsonWriter writer,JsonElement value)
    {
        switch(value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach(var p in value.EnumerateObject().Where(x=>x.Name is not ("_Source" or "_MarketSource")).OrderBy(x=>x.Name,StringComparer.Ordinal))
                { writer.WritePropertyName(p.Name); WriteCanonical(writer,p.Value); }
                writer.WriteEndObject(); break;
            case JsonValueKind.Array:
                writer.WriteStartArray(); foreach(var item in value.EnumerateArray()) WriteCanonical(writer,item); writer.WriteEndArray(); break;
            case JsonValueKind.Number when value.TryGetDecimal(out var n):
                writer.WriteRawValue(n.ToString("G29",CultureInfo.InvariantCulture)); break;
            default: value.WriteTo(writer); break;
        }
    }
}
