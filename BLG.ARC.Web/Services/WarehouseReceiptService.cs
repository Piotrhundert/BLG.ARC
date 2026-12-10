using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record ReceiptProductLink(long RegisterId,long SnapshotId,string Vret,string ReturnId,string Vendor,string Market,
    string Date,string ProductSummary,string PurchaseOrders,decimal Declared,long ParcelQuantity,bool FullMatch,bool HasOtherTracking);
public sealed record ReceiptLinkSearch(bool HasBlg,string Message,IReadOnlyList<ReceiptProductLink> Candidates);
public sealed record ReceiptExpected(string Ean,string Product,string MaterialCode,string PO,int Quantity);
public sealed record ReceiptSuggestion(string Ean,string Product,string MaterialCode,string PO,int? Quantity);
public sealed record ReceiptCandidate(long RegisterId,long SnapshotId,string Vret,string ReturnId,string Vendor,string Market,
    string Status,IReadOnlyList<ReceiptExpected> Expected,IReadOnlyList<string> Observations,
    IReadOnlyList<ReceiptSuggestion> Suggested);
public sealed record ReceiptBlgRow(string Vret,string Product,string PO,string? Quantity,string Status);
public sealed record ReceiptHistory(long Id,long? RegisterId,string Tracking,string Vret,string SavedUtc,string Status,string Note,
    IReadOnlyList<ReceiptSavedLine> Lines);
public sealed record ReceiptSavedLine(string Ean,string Product,string MaterialCode,string PO,int? Expected,int Received,string Condition);
public sealed record ReceiptLookup(string Tracking,IReadOnlyList<ReceiptCandidate> Candidates,IReadOnlyList<ReceiptBlgRow> Blg,
    IReadOnlyList<ReceiptHistory> History,bool RequiresSync);
public sealed class ReceiptDraftLine
{
    public string Ean {get;set;}="";
    public string Product {get;set;}="";
    public string MaterialCode {get;set;}="";
    public string PO {get;set;}="";
    public int? Expected {get;init;}
    public bool IsSuggestion {get;init;}
    public int? SuggestedQuantity {get;init;}
    public bool Checked {get;set;}
    public bool VariantConfirmed {get;set;}
    public int Received {get;set;}
    public string Condition {get;set;}="Nie oceniono";
}

public sealed class WarehouseReceiptService(ArcDatabaseService database, MaterialCatalogService catalog)
{
    public static IReadOnlyList<string> Conditions {get;}=Array.AsReadOnly(new[]{"Nie oceniono","Kompletny","Uszkodzony","Niekompletny","Inny"});
    private static string Id(string? s)=>(s??"").Trim().ToUpperInvariant();
    private SqliteConnection Open()
    {
        var state=database.Read();if(!state.IsReady)throw new InvalidOperationException($"Baza niedostępna: {state.Error}");
        var c=new SqliteConnection(database.GetConnectionString());try{c.Open();return c;}catch{c.Dispose();throw;}
    }
    private static SqliteCommand Cmd(SqliteConnection c,SqliteTransaction tx,string sql,params (string Name,object? Value)[] ps)
    {var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;foreach(var p in ps)cmd.Parameters.AddWithValue(p.Name,p.Value??DBNull.Value);return cmd;}
    private static string Clean(string? x,int max,string label)
    {var s=(x??"").Trim();if(s.Length>max||s.Any(char.IsControl))throw new ArgumentException($"Nieprawidłowe pole: {label}.");return s;}
    private static bool Qty(string s,out int result)
    {result=0;if(!decimal.TryParse(s,NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var d)||d<0||d>1000000||d!=decimal.Truncate(d))return false;result=(int)d;return true;}
    public ReceiptLookup Lookup(string input)
    {
        var tracking=Id(Clean(input,250,"numer listu"));if(tracking.Length==0)throw new ArgumentException("Wpisz lub zeskanuj numer listu.");
        var candidates=new List<(long RegisterId,long SnapshotId,VendorProfile Profile)>();var blg=new List<ReceiptBlgRow>();IReadOnlyList<ReceiptHistory> history;bool requiresSync=false;
        using(var c=Open())using(var tx=c.BeginTransaction(deferred:true))
        {
            using(var cmd=Cmd(c,tx,"""
                SELECT r.Id,s.Id,s.ProfileJson FROM ReturnRegister r
                JOIN RegisterSnapshots s ON s.Id=(SELECT MAX(t.Id) FROM RegisterSnapshots t WHERE t.RegisterId=r.Id)
                WHERE instr(r.SearchText,$tracking)>0 ORDER BY r.Id;
                """,("$tracking",tracking)))using(var reader=cmd.ExecuteReader())
            while(reader.Read())
            {
                var p=JsonSerializer.Deserialize<VendorProfile>(reader.GetString(2))??throw new InvalidDataException("Nieprawidłowy profil.");
                if(p.Tracking.Any(t=>Id(t.TrackingId)==tracking)||p.Items.SelectMany(s=>s.Rows).Any(r=>Id(r.Get("TrackingNumber"))==tracking))
                    candidates.Add((reader.GetInt64(0),reader.GetInt64(1),p));
            }
            using(var cmd=Cmd(c,tx,"""
                SELECT Vret,Product,PurchaseOrder,Quantity,WorkStatus FROM OperationalBlgVendor
                WHERE ImportId=(SELECT MAX(Id) FROM BlgReturnImports) AND upper(trim(Tracking))=$tracking ORDER BY RowNumber;
                """,("$tracking",tracking)))using(var r=cmd.ExecuteReader())while(r.Read())
                    blg.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.GetString(4)));
            var represented=candidates.SelectMany(x=>x.Profile.Items.SelectMany(i=>i.Rows)
                .Concat(x.Profile.Tracking.SelectMany(t=>t.Observations)))
                .Select(r=>(r.NormalizationId,r.SourceRowId)).ToHashSet();
            using(var cmd=Cmd(c,tx,"""
                SELECT r.NormalizationRunId,r.SourceRowId
                FROM ImportRuns i JOIN NormalizationRuns n ON n.Id=(SELECT MAX(n2.Id) FROM NormalizationRuns n2 WHERE n2.ImportRunId=i.Id AND n2.ReportType=i.ReportType)
                JOIN NormalizedReportRows r ON r.NormalizationRunId=n.Id AND r.ReportType=i.ReportType
                WHERE i.Status='Imported' AND n.Status IN ('Completed','NeedsReview')
                  AND i.ReportType IN ('Return_Items','ShipmentsSummary')
                  AND upper(trim(CASE WHEN i.ReportType='Return_Items' THEN json_extract(r.NormalizedJson,'$.TrackingNumber')
                      ELSE json_extract(r.NormalizedJson,'$.TrackingId') END))=$tracking;
                """,("$tracking",tracking)))using(var r=cmd.ExecuteReader())while(r.Read())
                if(!represented.Contains((r.GetInt64(0),r.GetInt64(1))))requiresSync=true;
            history=ReadHistory(c,tx,tracking,null);tx.Commit();
        }
        var matches=catalog.Match(candidates.SelectMany(x=>x.Profile.Items).SelectMany(x=>x.Rows).Select(x=>x.Get("EAN")));
        var result=candidates.Select(x=>BuildCandidate(x.RegisterId,x.SnapshotId,x.Profile,tracking,matches)).ToArray();
        return new(tracking,result,blg,history,requiresSync);
    }
    private static ReceiptCandidate BuildCandidate(long register,long snapshot,VendorProfile p,string tracking,MaterialMatchSet matches)
    {
        var observations=new List<string>();var variants=new List<(long Import,List<ReceiptExpected> Lines,string Key)>();bool invalid=false;
        foreach(var file in p.Items)
        {
            var rows=file.Rows.Where(r=>Id(r.Get("TrackingNumber"))==tracking).ToArray();if(rows.Length==0)continue;
            var lines=new List<ReceiptExpected>();bool ok=true;
            foreach(var group in rows.GroupBy(r=>(Ean:Id(r.Get("EAN")),PO:Id(r.Get("PurchaseOrder")),Name:r.Get("EAN").Trim().Length==0?r.Get("Product").Trim():"")))
            {
                int total=0;foreach(var r in group){if(!Qty(r.Get("Quantity"),out var n)){ok=false;break;}total=checked(total+n);}
                var first=group.First();var ean=group.Key.Ean;var name=first.Get("Product");var code="";
                if(matches.Matches.TryGetValue(first.Get("EAN").Trim(),out var m)&&m.Candidates.Count==1){name=m.Candidates[0].Name;code=m.Candidates[0].Code;}
                if(string.IsNullOrWhiteSpace(name)){name="Produkt bez nazwy – sprawdź";ok=false;}
                if(ean.Length==0||group.Key.PO.Length==0||total>1000000||group.Select(r=>r.Get("Product")).Distinct(StringComparer.Ordinal).Count()>1)ok=false;
                lines.Add(new(ean,name,code,group.Key.PO,total));
            }
            var key=JsonSerializer.Serialize(lines.OrderBy(l=>l.Ean,StringComparer.Ordinal).ThenBy(l=>l.PO,StringComparer.Ordinal).Select(l=>new{l.Ean,l.PO,l.Quantity}));
            observations.Add($"Import #{file.ImportId}: {lines.Count} pozycji, {lines.Sum(l=>(long)l.Quantity)} szt. przypisanych do listu"+(ok?".":" – niepełna identyfikacja lub ilość."));
            if(rows.Any(r=>r.Validation!="OK"))observations.Add($"Import #{file.ImportId}: co najmniej jeden wiersz wymaga sprawdzenia normalizacji.");
            if(!ok)invalid=true;
            variants.Add((file.ImportId,lines,key));
        }
        var status=variants.Count==0?"Brak produktów przypisanych do listu":invalid||variants.Select(v=>v.Key).Distinct(StringComparer.Ordinal).Count()!=1?"Sprzeczne lub niepełne warianty Items":"Produkty przypisane do listu";
        IReadOnlyList<ReceiptExpected> expected=status=="Produkty przypisane do listu"?variants.OrderByDescending(v=>v.Import).First().Lines:[];
        if(expected.Count==0)
        {
            // Context only: never assign the full VRET quantity to a parcel.
            if(variants.Count>0)
                foreach(var v in variants.Take(10))foreach(var l in v.Lines.Take(30))observations.Add($"Import #{v.Import} · {l.Product} · EAN {l.Ean} · PO {l.PO} · {l.Quantity} szt. (wariant, nie deklaracja)");
            else if(p.Items.Count>0)
            {
                var sample=p.Items.OrderByDescending(x=>x.ImportId).First();
                observations.Add($"Produkty całego zwrotu – import #{sample.ImportId}, wyłącznie informacyjnie:");
                foreach(var r in sample.Rows.Take(30))
                {
                    var name=r.Get("Product");if(matches.Matches.TryGetValue(r.Get("EAN").Trim(),out var m)&&m.Candidates.Count==1)name=m.Candidates[0].Name;
                    observations.Add($"{name} · EAN {r.Get("EAN")} · PO {r.Get("PurchaseOrder")} · {r.Get("Quantity")} szt.");
                }
            }
        }
        if(p.Status!="Powiązany"||p.Quantity?.Status!="Zgodne")observations.Add("Profil Vendor wymaga weryfikacji; zgodność tego przyjęcia nie zatwierdza całego zwrotu.");
        var suggested=expected.Count==0?BuildSuggestions(p,tracking,matches):Array.Empty<ReceiptSuggestion>();
        return new(register,snapshot,p.Vret,p.ReturnId,p.VendorCode,p.Market,status,expected,observations,suggested);
    }
    // Suggestions are not declarations for a parcel. Each source file is a separate observation.
    // If variants disagree, show the products, but do not offer a definite quantity.
    private static ReceiptSuggestion[] BuildSuggestions(VendorProfile p,string tracking,MaterialMatchSet matches)
    {
        var direct=p.Items.Select(f=>f.Rows.Where(r=>Id(r.Get("TrackingNumber"))==tracking).ToArray()).Where(a=>a.Length>0).ToArray();
        var snapshots=direct.Length>0?direct:p.Items.Select(f=>f.Rows.ToArray()).Where(a=>a.Length>0).ToArray();
        var variants=new List<Dictionary<(string Ean,string PO,string Name),ReceiptSuggestion>>();
        foreach(var rows in snapshots)
        {
            var variant=new Dictionary<(string Ean,string PO,string Name),ReceiptSuggestion>();
            foreach(var group in rows.GroupBy(r=>(Ean:Id(r.Get("EAN")),PO:Id(r.Get("PurchaseOrder")),Name:Id(r.Get("EAN")).Length==0?Id(r.Get("Product")):"")))
            {
                var first=group.First();var ean=group.Key.Ean;var name=first.Get("Product").Trim();var code="";
                if(matches.Matches.TryGetValue(first.Get("EAN").Trim(),out var m)&&m.Candidates.Count==1){name=m.Candidates[0].Name;code=m.Candidates[0].Code;}
                if(name.Length==0)continue; // do not suggest unnamed products
                long total=0;bool valid=true;
                foreach(var r in group){if(!Qty(r.Get("Quantity"),out var n)){valid=false;break;}total+=n;}
                if(group.Select(r=>r.Get("Product")).Distinct(StringComparer.Ordinal).Count()>1)valid=false;
                variant[group.Key]=new(ean,name,code,group.Key.PO,valid&&total<=1000000?(int?)total:null);
            }
            variants.Add(variant);
        }
        var result=new List<ReceiptSuggestion>();
        foreach(var key in variants.SelectMany(v=>v.Keys).Distinct())
        {
            var seen=variants.Where(v=>v.ContainsKey(key)).Select(v=>v[key]).ToArray();var first=seen[0];
            int? quantity=seen.Length==variants.Count&&seen.All(x=>x.Quantity==first.Quantity&&x.Product==first.Product&&x.MaterialCode==first.MaterialCode)?first.Quantity:null;
            result.Add(first with {Quantity=quantity});
        }
        return result.OrderBy(x=>x.Product,StringComparer.OrdinalIgnoreCase).ThenBy(x=>x.PO,StringComparer.Ordinal).ToArray();
    }
    public IReadOnlyList<ReceiptHistory> ForRegister(long id)
    {using var c=Open();using var tx=c.BeginTransaction(deferred:true);var h=ReadHistory(c,tx,null,id);tx.Commit();return h;}
    public IReadOnlyList<ReceiptHistory> Recent()
    {using var c=Open();using var tx=c.BeginTransaction(deferred:true);var h=ReadHistory(c,tx,null,null);tx.Commit();return h;}
    private static IReadOnlyList<ReceiptHistory> ReadHistory(SqliteConnection c,SqliteTransaction tx,string? tracking,long? id)
    {
        var heads=new List<(long Id,long? RegisterId,string Tracking,string Vret,string Saved,string Status,string Note)>();
        using(var cmd=Cmd(c,tx,"""
            SELECT Id,RegisterId,Tracking,Vret,SavedUtc,SourceStatus,Note FROM OperationalReceiptVendor
            WHERE ($tracking IS NULL OR Tracking=$tracking) AND ($reg IS NULL OR RegisterId=$reg)
            ORDER BY Id DESC LIMIT 100;
            """,("$tracking",tracking),("$reg",id)))using(var r=cmd.ExecuteReader())while(r.Read())heads.Add((r.GetInt64(0),r.IsDBNull(1)?null:r.GetInt64(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6)));
        var result=new List<ReceiptHistory>();foreach(var h in heads)
        {
            var lines=new List<ReceiptSavedLine>();using(var cmd=Cmd(c,tx,"SELECT Ean,Product,MaterialCode,PurchaseOrder,Expected,Received,Condition FROM OperationalReceiptLineVendor WHERE ReceiptId=$id ORDER BY Id;",("$id",h.Id)))using(var r=cmd.ExecuteReader())while(r.Read())lines.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.IsDBNull(4)?null:r.GetInt32(4),r.GetInt32(5),r.GetString(6)));
            result.Add(new(h.Id,h.RegisterId,h.Tracking,h.Vret,h.Saved,h.Status,h.Note,lines));
        }return result;
    }
    // A product match is a suggestion, never proof that the parcel belongs to a VRET.
    public ReceiptLinkSearch SuggestLinks(string tracking,string? manualVret,IReadOnlyList<ReceiptDraftLine> lines)
    {
        using var c=Open();using var tx=c.BeginTransaction(deferred:true);
        var result=SuggestLinks(c,tx,Id(tracking),Id(manualVret),lines);tx.Commit();return result;
    }
    private static ReceiptLinkSearch SuggestLinks(SqliteConnection c,SqliteTransaction tx,string tracking,string manualVret,IReadOnlyList<ReceiptDraftLine> lines)
    {
        var actual=lines.Where(l=>l.Received>0).ToArray();
        if(actual.Length==0||actual.Any(l=>Id(l.Ean).Length==0||string.IsNullOrWhiteSpace(l.Product)))
            return new(false,"Dodaj produkt z EAN i dodatnią ilością. Bez EAN nie sugerujemy powiązania po samej nazwie.",[]);
        if(actual.Any(l=>l.Received>1000000)||lines.Any(l=>l.Received<0))return new(false,"Sprawdź ilości.",[]);
        long? blgId;using(var cmd=Cmd(c,tx,"SELECT MAX(Id) FROM BlgReturnImports;")){var v=cmd.ExecuteScalar();blgId=v is long n?n:null;}
        if(blgId is null)return new(false,"Najpierw zaimportuj aktualny Excel BLG, aby ustalić, które zwroty są nowe.",[]);
        // Exclude every possible existing BLG link, even when the account/market is incomplete.
        var blgVrets=new HashSet<string>(StringComparer.Ordinal);var blgTracks=new HashSet<string>(StringComparer.Ordinal);
        using(var cmd=Cmd(c,tx,"SELECT Vret,Tracking FROM OperationalBlgVendor WHERE ImportId=$id;",("$id",blgId)))using(var r=cmd.ExecuteReader())while(r.Read())
        {var v=Id(r.GetString(0));var t=Id(r.GetString(1));if(v.Length>0)blgVrets.Add(v);if(t.Length>0)blgTracks.Add(t);}
        if(blgTracks.Contains(tracking))return new(true,"List istnieje już w Excelu BLG. Nie proponujemy przypisania go do nowego zwrotu.",[]);
        // Do not suggest a VRET which already has physical receipts. Partial receipt reconciliation is separate.
        var receivedRegisters=new HashSet<long>();var receivedVrets=new HashSet<string>(StringComparer.Ordinal);var receivedTracks=new HashSet<string>(StringComparer.Ordinal);
        using(var cmd=Cmd(c,tx,"SELECT RegisterId,Vret,Tracking FROM OperationalReceiptVendor;"))using(var r=cmd.ExecuteReader())while(r.Read())
        {if(!r.IsDBNull(0))receivedRegisters.Add(r.GetInt64(0));var v=Id(r.GetString(1));var t=Id(r.GetString(2));if(v.Length>0)receivedVrets.Add(v);if(t.Length>0)receivedTracks.Add(t);}
        if(receivedTracks.Contains(tracking))return new(true,"List ma wcześniejsze przyjęcie. Sprawdź historię; nie sugerujemy nowego VRET.",[]);
        var draftTotals=actual.GroupBy(l=>Id(l.Ean)).ToDictionary(g=>g.Key,g=>g.Sum(l=>(long)l.Received),StringComparer.Ordinal);
        var result=new List<ReceiptProductLink>();
        var profiles=new List<(long Register,long Snapshot,VendorProfile Profile)>();
        using(var cmd=Cmd(c,tx,"""
            SELECT r.Id,s.Id,s.ProfileJson FROM ReturnRegister r
            JOIN RegisterSnapshots s ON s.Id=(SELECT MAX(t.Id) FROM RegisterSnapshots t WHERE t.RegisterId=r.Id)
            WHERE r.LastSeenSyncId=(SELECT MAX(Id) FROM RegisterSyncRuns)
                AND r.WorkStatus<>'Zakończony administracyjnie' AND instr(r.SearchText,$ean)>0
                AND r.QuantityStatus='Zgodne' ORDER BY r.Id;
            """,("$ean",draftTotals.Keys.First())))using(var r=cmd.ExecuteReader())while(r.Read())
        {
            var p=JsonSerializer.Deserialize<VendorProfile>(r.GetString(2))??throw new InvalidDataException("Nieprawidłowy profil.");
            profiles.Add((r.GetInt64(0),r.GetInt64(1),p));
        }
        foreach(var x in profiles)
        {
            var p=x.Profile;var vret=Id(p.Vret);var market=Id(p.Market);
            if(!vret.StartsWith("VRET",StringComparison.Ordinal)||vret.Length<=4||!(market is "DE" or "FR" or "BE" or "SE" or "NL" or "PL" or "UK" or "ES" or "IT")||Id(p.VendorCode).Length==0)continue;
            var vretSet=p.Summaries.Concat(p.Items).SelectMany(f=>f.Rows).Select(r=>Id(r.Get("ShipmentRequestId"))).Where(v=>v.StartsWith("VRET",StringComparison.Ordinal)&&v.Length>4).Distinct(StringComparer.Ordinal).ToArray();
            if(vretSet.Length!=1||vretSet[0]!=vret||(manualVret.Length>0&&manualVret!=vret)||blgVrets.Contains(vret)||receivedRegisters.Contains(x.Register)||receivedVrets.Contains(vret))continue;
            var tracks=p.Tracking.Select(t=>Id(t.TrackingId)).Concat(p.Items.SelectMany(f=>f.Rows).Select(r=>Id(r.Get("TrackingNumber")))).Where(t=>t.Length>0).Distinct(StringComparer.Ordinal).ToArray();
            if(tracks.Any(t=>blgTracks.Contains(t)||receivedTracks.Contains(t)))continue;
            if(p.Quantity?.Status!="Zgodne"||p.Quantity.CandidateImportId is not long import||p.Quantity.Declared is not decimal declared||declared<=0)continue;
            var rows=p.Items.Where(f=>f.ImportId==import).SelectMany(f=>f.Rows).ToArray();
            if(rows.Length==0||rows.Any(r=>Id(r.Get("EAN")).Length==0||!Qty(r.Get("Quantity"),out _)))continue;
            var totals=rows.GroupBy(r=>Id(r.Get("EAN"))).ToDictionary(g=>g.Key,g=>g.Sum(r=>{Qty(r.Get("Quantity"),out var n);return (long)n;}),StringComparer.Ordinal);
            if(totals.Values.Sum()!=declared||draftTotals.Any(k=>!totals.TryGetValue(k.Key,out var q)||k.Value>q))continue;
            // Explicit PO, if supplied, must agree. Do not assign arbitrary PO on an EAN match.
            if(actual.Where(l=>Id(l.PO).Length>0).GroupBy(l=>(Ean:Id(l.Ean),PO:Id(l.PO))).Any(g=>g.Sum(l=>(long)l.Received)>rows.Where(r=>Id(r.Get("EAN"))==g.Key.Ean&&Id(r.Get("PurchaseOrder"))==g.Key.PO).Sum(r=>{Qty(r.Get("Quantity"),out var n);return (long)n;})))continue;
            long parcel=draftTotals.Values.Sum();var full=parcel==declared&&draftTotals.Count==totals.Count;
            var pos=rows.Where(r=>draftTotals.ContainsKey(Id(r.Get("EAN")))).ToArray();
            var date=string.Join(", ",p.Summaries.SelectMany(f=>f.Rows).Select(r=>r.Get("ReturnDate")).Where(d=>d.Length>0).Distinct().Order().Take(3));
            var po=string.Join(", ",pos.Select(r=>r.Get("PurchaseOrder")).Where(t=>t.Length>0).Distinct().Order());
            var names=string.Join("; ",actual.GroupBy(l=>Id(l.Ean)).Select(g=>$"{g.First().Product} – {g.Sum(l=>(long)l.Received)} / {totals[g.Key]} szt."));
            result.Add(new(x.Register,x.Snapshot,vret,p.ReturnId,p.VendorCode,market,date,names,po,declared,parcel,full,tracks.Length>0));
        }
        var sorted=result.OrderByDescending(x=>x.FullMatch).ThenBy(x=>x.HasOtherTracking).ThenByDescending(x=>x.Date,StringComparer.Ordinal).ThenBy(x=>x.Vret,StringComparer.Ordinal).ToArray();
        return new(true,sorted.Length==0?"Brak nowych, nieprzypisanych zwrotów Vendor pasujących do wszystkich produktów i ilości.":$"Znaleziono {sorted.Length} możliwych zwrotów. Wybierz właściwy tylko po sprawdzeniu dokumentów; produkt i ilość nie dowodzą tożsamości zwrotu.",sorted);
    }
    public long Save(Guid request,ReceiptLookup lookup,ReceiptCandidate? candidate,string? manualVret,string? note,IReadOnlyList<ReceiptDraftLine> lines,ReceiptProductLink? productLink=null,bool additionalConfirmed=false)
    {
        if(lines.Count==0||lines.Count>1000||!lines.Any(l=>l.Received>0))throw new ArgumentException("Wprowadź przynajmniej jedną odebraną sztukę.");
        if(lines.Any(l=>l.Received<0||l.Received>1000000||!Conditions.Contains(l.Condition)))throw new ArgumentException("Sprawdź ilości i stan produktów.");
        // Recompute the exact lookup, reject stale source observations before committing.
        var fresh=Lookup(lookup.Tracking);var confirmed=candidate is null?null:fresh.Candidates.SingleOrDefault(x=>x.RegisterId==candidate.RegisterId&&x.SnapshotId==candidate.SnapshotId);
        if(fresh.RequiresSync)throw new InvalidOperationException("List występuje w raporcie poza aktualną ewidencją. Zsynchronizuj Vendor i wyszukaj ponownie.");
        if(candidate is not null&&(confirmed is null||!confirmed.Expected.SequenceEqual(candidate.Expected)||!confirmed.Suggested.SequenceEqual(candidate.Suggested)))throw new InvalidOperationException("Dane Vendor lub kartoteka zmieniły się. Wyszukaj list ponownie.");
        if(candidate is null&&fresh.Candidates.Count>0)throw new InvalidOperationException("Znaleziono profil Vendor. Wyszukaj list ponownie i wybierz zwrot.");
        if(!fresh.History.Select(h=>h.Id).SequenceEqual(lookup.History.Select(h=>h.Id)))throw new InvalidOperationException("Zapisano inne przyjęcie tego listu. Wyszukaj list ponownie i sprawdź wcześniejsze ilości.");
        if(!fresh.Blg.SequenceEqual(lookup.Blg))throw new InvalidOperationException("Ewidencja BLG zmieniła się. Wyszukaj list ponownie.");
        if((fresh.History.Count>0||fresh.Blg.Count>0)&&!additionalConfirmed)throw new InvalidOperationException("Potwierdź, że to nowa, wcześniej niezapisana partia.");
        if(lines.Any(l=>(l.Expected.HasValue||l.IsSuggestion)&&l.Received>0&&!l.VariantConfirmed))throw new ArgumentException("Potwierdź fizyczny wariant każdego odebranego produktu Vendor.");
        var expected=confirmed?.Expected??[];
        var declared=lines.Where(l=>l.Expected.HasValue).ToArray();
        var suggested=confirmed?.Suggested??[];
        var proposed=lines.Where(l=>l.IsSuggestion).ToArray();
        if(proposed.Any(l=>!l.Checked||l.Expected.HasValue)||proposed.Length!=suggested.Count||suggested.Any(e=>proposed.Count(l=>l.Ean==e.Ean&&l.PO==e.PO&&l.SuggestedQuantity==e.Quantity&&l.Product==e.Product&&l.MaterialCode==e.MaterialCode)!=1))throw new InvalidOperationException("Zmieniono pozycje kandydatów Vendor. Wyszukaj list ponownie.");
        if(declared.Any(l=>!l.Checked)||declared.Length!=expected.Count||expected.Any(e=>declared.Count(l=>l.Ean==e.Ean&&l.PO==e.PO&&l.Expected==e.Quantity&&l.Product==e.Product&&l.MaterialCode==e.MaterialCode)!=1))throw new InvalidOperationException("Zmieniono deklarowane pozycje. Wyszukaj list ponownie.");
        foreach(var l in lines){Clean(l.Ean,250,"EAN");Clean(l.PO,250,"PO");Clean(l.MaterialCode,250,"indeks");if(Clean(l.Product,4000,"produkt").Length==0)throw new ArgumentException("Uzupełnij nazwę produktu.");if(l.Expected is null&&!l.IsSuggestion&&l.Received==0)throw new ArgumentException("Usuń dodatkowy produkt z ilością 0.");}
        var vret=confirmed?.Vret??Clean(manualVret,250,"VRET");var comment=(note??"").Trim();if(comment.Length>4000)throw new ArgumentException("Uwaga może mieć najwyżej 4000 znaków.");
        using var c=Open();using var tx=c.BeginTransaction();
        using(var cmd=Cmd(c,tx,"SELECT Id FROM WarehouseReceipts WHERE RequestId=$req;",("$req",request.ToString("N"))))if(cmd.ExecuteScalar() is long old){tx.Commit();return old;}
        var historyNow=ReadHistory(c,tx,fresh.Tracking,null);
        if(!historyNow.Select(h=>h.Id).SequenceEqual(fresh.History.Select(h=>h.Id)))throw new InvalidOperationException("Zapisano inne przyjęcie tego listu. Odśwież formularz.");
        var blgNow=new List<ReceiptBlgRow>();
        using(var check=Cmd(c,tx,"SELECT Vret,Product,PurchaseOrder,Quantity,WorkStatus FROM OperationalBlgVendor WHERE ImportId=(SELECT MAX(Id) FROM BlgReturnImports) AND upper(trim(Tracking))=$tracking ORDER BY RowNumber;",("$tracking",fresh.Tracking)))
        using(var r=check.ExecuteReader())while(r.Read())blgNow.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.GetString(4)));
        if(!blgNow.SequenceEqual(fresh.Blg))throw new InvalidOperationException("Ewidencja BLG zmieniła się. Wyszukaj list ponownie.");
        if(confirmed is not null)
        {using var cmd=Cmd(c,tx,"SELECT MAX(Id) FROM RegisterSnapshots WHERE RegisterId=$id;",("$id",confirmed.RegisterId));if(Convert.ToInt64(cmd.ExecuteScalar())!=confirmed.SnapshotId)throw new InvalidOperationException("Profil zmienił się. Wyszukaj ponownie.");}
        ReceiptProductLink? linked=null;
        if(productLink is not null)
        {
            if(confirmed is not null||fresh.Candidates.Count>0)throw new InvalidOperationException("List ma już przypisanie Vendor. Wyszukaj ponownie.");
            linked=SuggestLinks(c,tx,fresh.Tracking,Id(manualVret),lines).Candidates.SingleOrDefault(x=>x.RegisterId==productLink.RegisterId&&x.SnapshotId==productLink.SnapshotId);
            if(linked is null||linked!=productLink)throw new InvalidOperationException("Podpowiedź nie jest już aktualna. Sprawdź ponownie dopasowania produktu.");
            vret=linked.Vret;
        }
        var status=linked is not null?"Powiązane ręcznie – produkt i ilość, list niepotwierdzony w Vendor":confirmed is null?"Tymczasowe – bez profilu Vendor":expected.Count==0?"Do wyjaśnienia – przyjęto fizycznie, brak pewnej deklaracji listu":"Zapisane – porównaj łączne przyjęcia";
        if(additionalConfirmed&&(fresh.History.Count>0||fresh.Blg.Count>0))status+=" · potwierdzono nową partię";
        using(var cmd=Cmd(c,tx,"INSERT INTO WarehouseReceipts(RequestId,Tracking,RegisterId,SnapshotId,Vret,SavedUtc,SourceStatus,Note) VALUES($req,$tracking,$reg,$snap,$vret,$utc,$status,$note);",("$req",request.ToString("N")),("$tracking",fresh.Tracking),("$reg",confirmed?.RegisterId??linked?.RegisterId),("$snap",confirmed?.SnapshotId??linked?.SnapshotId),("$vret",vret),("$utc",DateTimeOffset.UtcNow.ToString("O",CultureInfo.InvariantCulture)),("$status",status),("$note",comment)))cmd.ExecuteNonQuery();
        long receipt;using(var cmd=Cmd(c,tx,"SELECT last_insert_rowid();"))receipt=Convert.ToInt64(cmd.ExecuteScalar());
        foreach(var l in lines.Where(l=>!l.IsSuggestion||l.Received>0))using(var cmd=Cmd(c,tx,"INSERT INTO WarehouseReceiptLines(ReceiptId,Ean,Product,MaterialCode,PurchaseOrder,Expected,Received,Condition) VALUES($id,$ean,$product,$code,$po,$exp,$received,$condition);",("$id",receipt),("$ean",l.Ean.Trim()),("$product",l.Product.Trim()),("$code",l.MaterialCode.Trim()),("$po",l.PO.Trim()),("$exp",l.Expected),("$received",l.Received),("$condition",confirmed is not null&&!l.Expected.HasValue&&!l.IsSuggestion&&(expected.Any(e=>Id(e.Ean)==Id(l.Ean)&&(Id(e.Product)!=Id(l.Product)||Id(e.MaterialCode)!=Id(l.MaterialCode)))||suggested.Any(e=>Id(e.Ean)==Id(l.Ean)&&(Id(e.Product)!=Id(l.Product)||Id(e.MaterialCode)!=Id(l.MaterialCode))))?"Inny":l.Condition)))cmd.ExecuteNonQuery();
        // Preserve the actual confirmation evidence, including zero-quantity suggestions,
        // without changing historical receipt rows or treating a suggested list as a declaration.
        var evidence=JsonSerializer.Serialize(new{Version="ARC_018",AdditionalConfirmed=additionalConfirmed,
            Lines=lines.Select(l=>new{l.Ean,l.MaterialCode,l.PO,l.Product,l.Expected,l.IsSuggestion,l.SuggestedQuantity,l.Received,l.Checked,l.VariantConfirmed}).ToArray()});
        using(var cmd=Cmd(c,tx,"""
            INSERT INTO OperationalCaseEvents(CaseId,RecordedUtc,EventType,ReceiptId,Detail)
            SELECT CaseId,$utc,'ReceiptVerified',ReceiptId,$detail FROM OperationalReceiptLinks WHERE ReceiptId=$id;
            """,("$utc",DateTimeOffset.UtcNow.ToString("O",CultureInfo.InvariantCulture)),("$id",receipt),("$detail",evidence)))
            if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Brak powiązania przyjęcia ze sprawą operacyjną.");
        tx.Commit();return receipt;
    }
}
