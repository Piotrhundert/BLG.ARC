using System.Globalization;
using System.Text.Json;
using BLG.ARC.Web.Persistence;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record VendorProfileRow(long ImportId, long NormalizationId, long SourceRowId,
    string FileName, string Type, string Market, string Validation, string Signature,
    IReadOnlyDictionary<string,string> Fields)
{
    public string Get(string name) => Fields.GetValueOrDefault(name, "");
}
public sealed record VendorSnapshot(long ImportId, string FileName, string Type, IReadOnlyList<VendorProfileRow> Rows);
public sealed record VendorTracking(string ShipmentId, string TrackingId, IReadOnlyList<VendorProfileRow> Observations,
    int Versions, bool NeedsReview);
public sealed record VendorProfile(string ReturnId, string VendorCode, string Market, string Vret,
    string Status, IReadOnlyList<string> Notes, QuantityCheck? Quantity,
    IReadOnlyList<VendorSnapshot> Summaries, IReadOnlyList<VendorSnapshot> Items,
    IReadOnlyList<VendorTracking> Tracking, int UnidentifiedTrackingRows);
public sealed record VendorProfileReport(DateTimeOffset CheckedAt, int Imports, int PendingImports,
    int UnassignedRows, IReadOnlyList<string> Issues, IReadOnlyList<VendorProfile> Profiles);

// ARC-010: read-only projection of independent report observations. No Cartesian joins, no write-back.
public sealed class VendorProfileService(ArcDatabaseService database)
{
    private sealed record Key(string Vendor, string ReturnId);
    private static readonly HashSet<string> Markets = new(StringComparer.Ordinal)
        { "DE", "FR", "BE", "SE", "NL", "PL", "UK", "ES", "IT" };
    private static string Id(string? x) => (x ?? "").Trim().ToUpperInvariant();
    private static string Display(string[] values) => values.Length == 0 ? "—" : string.Join(", ", values);
    private static string[] Values(IEnumerable<string> values) => values.Select(Id).Where(x=>x.Length>0)
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public VendorProfileReport Analyze()
    {
        var state=database.Read();
        if(!state.IsReady) throw new InvalidOperationException($"Baza niedostępna: {state.Error}");
        var builder=new SqliteConnectionStringBuilder(database.GetConnectionString()){Mode=SqliteOpenMode.ReadOnly};
        using var connection=new SqliteConnection(builder.ToString());
        connection.Open();
        using var tx=connection.BeginTransaction(deferred:true);
        using(var check=connection.CreateCommand())
        {
            check.Transaction=tx; check.CommandText="PRAGMA user_version;";
            if(Convert.ToInt32(check.ExecuteScalar())!=ArcSchema.Version) throw new InvalidOperationException("Nieobsługiwana wersja SQLite.");
        }
        var report=Analyze(connection,tx);
        tx.Commit();
        return report;
    }

    internal static VendorProfileReport Analyze(SqliteConnection connection, SqliteTransaction tx)
    {
        // Same SQLite read transaction for the quantity analysis and the three source reports.
        var quantity=QuantityControlService.Analyze(connection,tx);
        var quantityByKey=quantity.Returns.ToDictionary(x=>new Key(Id(x.VendorCode),Id(x.ReturnId)));
        var groups=new Dictionary<Key,List<VendorProfileRow>>();
        var imports=new HashSet<long>(); var pending=new HashSet<long>(); var issues=new List<string>();
        int unassigned=0;
        using(var command=connection.CreateCommand())
        {
            command.Transaction=tx;
            command.CommandText="""
                SELECT i.Id,i.FileName,i.ReportType,n.Id,n.Status,r.SourceRowId,r.Market,r.ValidationStatus,r.NormalizedJson
                FROM ImportRuns i
                LEFT JOIN NormalizationRuns n ON n.Id=(SELECT MAX(n2.Id) FROM NormalizationRuns n2
                    WHERE n2.ImportRunId=i.Id AND n2.ReportType=i.ReportType)
                LEFT JOIN NormalizedReportRows r ON r.NormalizationRunId=n.Id AND r.ReportType=i.ReportType
                    AND n.Status IN ('Completed','NeedsReview','NoData')
                WHERE i.Status='Imported' AND i.ReportType IN ('Return_Items','Return_Summary','ShipmentsSummary')
                ORDER BY i.Id,r.Id;
                """;
            using var reader=command.ExecuteReader();
            while(reader.Read())
            {
                long import=reader.GetInt64(0); imports.Add(import);
                string file=reader.GetString(1),type=reader.GetString(2);
                string? status=reader.IsDBNull(4)?null:reader.GetString(4);
                if(status is null or "Failed" || (reader.IsDBNull(5)&&status!="NoData"))
                {
                    if(pending.Add(import)) issues.Add($"#{import} · {type} · {file}: brak aktualnej normalizacji.");
                    continue;
                }
                if(reader.IsDBNull(5)) continue;
                try
                {
                    using var doc=JsonDocument.Parse(reader.GetString(8));
                    if(doc.RootElement.ValueKind!=JsonValueKind.Object){unassigned++;continue;}
                    var fields=new Dictionary<string,string>(StringComparer.Ordinal);
                    foreach(var p in doc.RootElement.EnumerateObject())
                    {
                        if(p.Name.StartsWith('_')) continue;
                        if(p.Value.ValueKind==JsonValueKind.String) fields[p.Name]=p.Value.GetString()??"";
                        else if(p.Value.ValueKind==JsonValueKind.Number) fields[p.Name]=p.Value.TryGetDecimal(out var d)?d.ToString("G29",CultureInfo.InvariantCulture):p.Value.GetRawText();
                    }
                    string vendor=Id(fields.GetValueOrDefault("VendorCode")),ret=Id(fields.GetValueOrDefault("ReturnId"));
                    if(vendor.Length==0||ret.Length==0){unassigned++;continue;}
                    string market=Id(reader.IsDBNull(6)?null:reader.GetString(6));
                    var key=new Key(vendor,ret);
                    if(!groups.TryGetValue(key,out var rows)) groups[key]=rows=[];
                    rows.Add(new(import,reader.GetInt64(3),reader.GetInt64(5),file,type,market,
                        reader.GetString(7),QuantityControlService.Signature(doc.RootElement),fields));
                }
                catch(JsonException){unassigned++;}
                catch(InvalidOperationException){unassigned++;}
            }
        }
        var profiles=groups.Select(g=>Build(g.Key,g.Value,quantityByKey.GetValueOrDefault(g.Key)))
            .OrderBy(x=>x.Status=="Powiązany"?1:0).ThenBy(x=>x.ReturnId,StringComparer.Ordinal)
            .ThenBy(x=>x.VendorCode,StringComparer.Ordinal).ToArray();
        return new(DateTimeOffset.Now,imports.Count,pending.Count,unassigned,issues,profiles);
    }

    private static VendorProfile Build(Key key,List<VendorProfileRow> rows,QuantityCheck? qty)
    {
        var notes=new List<string>();
        var markets=Values(rows.Select(x=>x.Market).Concat(rows.Where(x=>x.Type=="Return_Summary").Select(x=>x.Get("Marketplace"))));
        if(markets.Length!=1||markets.Any(x=>!Markets.Contains(x))||rows.Any(x=>!Markets.Contains(x.Market)))
            notes.Add("Brak potwierdzonego wspólnego rynku lub sprzeczne rynki. Profil jest kandydatem, nie zatwierdzonym połączeniem.");
        var vret=Values(rows.Where(x=>x.Type!="ShipmentsSummary").Select(x=>x.Get("ShipmentRequestId"))
            .Where(x=>x.Trim().StartsWith("VRET",StringComparison.OrdinalIgnoreCase)));
        if(vret.Length!=1) notes.Add(vret.Length==0?"Brak rozpoznanego VRET w Shipment request ID.":"Więcej niż jeden VRET dla tego konta i Return ID.");
        if(qty?.Status!="Zgodne") notes.Add(qty is null?"Brak deklaracji i pozycji produktowych.":$"Kontrola ilości: {qty.Status}.");
        if(rows.Any(x=>x.Validation!="OK")) notes.Add("Co najmniej jeden wiersz normalizacji wymaga kontroli.");
        var snapshots=rows.Where(x=>x.Type!="ShipmentsSummary").GroupBy(x=>new{x.ImportId,x.FileName,x.Type})
            .Select(g=>new VendorSnapshot(g.Key.ImportId,g.Key.FileName,g.Key.Type,g.ToArray())).OrderBy(x=>x.ImportId).ToArray();
        var ships=rows.Where(x=>x.Type=="ShipmentsSummary").ToArray();
        int unidentified=ships.Count(x=>Id(x.Get("ShipmentId")).Length==0||Id(x.Get("TrackingId")).Length==0);
        if(ships.Length==0) notes.Add("Brak danych ShipmentsSummary. Nie oznacza to braku dostawy.");
        if(unidentified>0) notes.Add($"Wiersze logistyczne bez pełnej pary Shipment ID / Tracking ID: {unidentified}.");
        // Full pair is required for collapsing repeat observations. Incomplete keys stay separate.
        var tracking=ships.GroupBy(x=>(Shipment:Id(x.Get("ShipmentId")),Tracking:Id(x.Get("TrackingId")),
                Separate:Id(x.Get("ShipmentId")).Length==0||Id(x.Get("TrackingId")).Length==0?x.SourceRowId:0L))
            .Select(g=>new VendorTracking(g.Key.Shipment,g.Key.Tracking,g.ToArray(),
                g.Select(x=>x.Signature).Distinct(StringComparer.Ordinal).Count(),
                g.Key.Separate!=0||g.Any(x=>x.Validation!="OK")))
            .OrderBy(x=>x.ShipmentId,StringComparer.Ordinal).ThenBy(x=>x.TrackingId,StringComparer.Ordinal).ToArray();
        if(tracking.Any(x=>x.Versions>1)) notes.Add("Zmiany w obserwacjach logistycznych. Nie wybrano automatycznie aktualnego statusu dostawy.");
        // Quantity belongs to the source shipment observation, never to the count of tracking IDs.
        return new(key.ReturnId,key.Vendor,Display(markets),Display(vret),notes.Count==0?"Powiązany":"Do weryfikacji",notes,qty,
            snapshots.Where(x=>x.Type=="Return_Summary").ToArray(),snapshots.Where(x=>x.Type=="Return_Items").ToArray(),tracking,unidentified);
    }
}
