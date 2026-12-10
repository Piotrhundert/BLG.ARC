using System.Globalization;
using BLG.ARC.Web.Persistence;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record ComparisonBlgRow(long RowNumber,string? Date,string Tracking,string Vret,string VendorCode,string Market,
    string VendorRaw,string PO,string Product,decimal? Quantity,string WorkStatus,bool Review,string Warnings);
public sealed record ComparisonVendorItem(long ImportId,long SourceRowId,string PO,string Ean,string Product,decimal? Quantity);
public sealed record ComparisonCandidate(string ReturnId,string Vret,string VendorCode,string Market);
public sealed record ComparisonReceiptLine(string Ean,string Product,string MaterialCode,string PO,int Received,string Condition);
public sealed record ComparisonReceipt(long Id,long? RegisterId,string ReturnId,string VendorCode,string Market,
    string Vret,string Tracking,string SavedUtc,string SourceStatus,string Note,IReadOnlyList<ComparisonReceiptLine> Lines)
{
    public long Quantity => Lines.Sum(x=>(long)x.Received);
}
public sealed record ComparisonEntry(string ReturnId,string Vret,string VendorCode,string Market,string Status,
    decimal? VendorQuantity,decimal? ItemsQuantity,decimal? BlgQuantity,decimal? Difference,
    string Note,IReadOnlyList<ComparisonBlgRow> Rows,IReadOnlyList<ComparisonBlgRow> CandidateRows,
    IReadOnlyList<ComparisonCandidate> Candidates,IReadOnlyList<string> Tracking,IReadOnlyList<string> PurchaseOrders,
    string QuantityStatus,string SourceStatus,IReadOnlyList<ComparisonVendorItem> VendorItems)
{
    public IReadOnlyList<ComparisonReceipt> Receipts { get; init; } = [];
    public decimal? ReceivedQuantity => Receipts.Count==0?null:Receipts.Sum(x=>(decimal)x.Quantity);
    public decimal? ReceivedDifference => VendorQuantity.HasValue&&ReceivedQuantity.HasValue?ReceivedQuantity-VendorQuantity:null;
}
public sealed record VendorComparisonReport(DateTimeOffset CheckedAt,long BlgImportId,string BlgFile,string BlgImportedUtc,
    int BlgTotal,int VendorProfiles,int PendingImports,int UnassignedVendorRows,int MatchedBlgRows,int CandidateBlgRows,
    int HiddenOldBlgRows,int UnmatchedBlgRows,int MissingDates,IReadOnlyList<ComparisonEntry> Entries);

// ARC-014: compare fresh Vendor projection and one active full BLG workbook in a single read transaction.
// No modifications to the register, source rows, work status or physical receipt data.
public sealed class VendorComparisonService(ArcDatabaseService database)
{
    public const string Equal="Zgodna ilość", New="Nowy w Vendor", Missing="Brak w danych Vendor",
        Difference="Różnica ilości", Review="Do weryfikacji",
        Received="Przyjęcie zgodne ilościowo", Partial="Przyjęcie częściowe", ReceiptReview="Przyjęcie do weryfikacji", Temporary="Przyjęcie bez powiązania";
    public static IReadOnlyList<string> Statuses {get;}=Array.AsReadOnly(new[]{Equal,New,Missing,Difference,Review,Received,Partial,ReceiptReview,Temporary});
    private static readonly HashSet<string> Markets=new(StringComparer.Ordinal){"DE","FR","BE","SE","NL","PL","UK","ES","IT"};
    private static string Id(string? x)=>(x??"").Trim().ToUpperInvariant();
    private static bool IsVret(string s)=>s.StartsWith("VRET",StringComparison.Ordinal)&&s.Length>4;
    private static string[] Values(IEnumerable<string> xs)=>xs.Select(Id).Where(x=>x.Length>0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    private static decimal? Quantity(string? x)=>decimal.TryParse(x,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var d)&&d>=0&&d==decimal.Truncate(d)?d:null;
    private static decimal? Total(IEnumerable<ComparisonBlgRow> rows)
    {
        var list=rows.ToArray();if(list.Length==0||list.Any(r=>!r.Quantity.HasValue))return null;
        try{return list.Sum(x=>x.Quantity!.Value);}catch(OverflowException){return null;}
    }
    private sealed record Indexed(VendorProfile Profile,string[] Vrets,string[] Tracking,string[] POs);
    private sealed record Unmatched(ComparisonBlgRow Row,int[] Candidates,string Note);

    public VendorComparisonReport Analyze(int unmatchedDays=30)
    {
        if(unmatchedDays is not (0 or 30 or 90 or 365))throw new ArgumentOutOfRangeException(nameof(unmatchedDays));
        var state=database.Read();if(!state.IsReady)throw new InvalidOperationException($"Baza niedostępna: {state.Error}");
        var builder=new SqliteConnectionStringBuilder(database.GetConnectionString()){Mode=SqliteOpenMode.ReadOnly};
        using var c=new SqliteConnection(builder.ToString());c.Open();using var tx=c.BeginTransaction(deferred:true);
        using(var check=c.CreateCommand())
        {check.Transaction=tx;check.CommandText="PRAGMA user_version;";if(Convert.ToInt32(check.ExecuteScalar())!=ArcSchema.Version)throw new InvalidOperationException("Nieobsługiwana wersja schematu.");}
        long importId=0;string file="Brak aktywnego Excela",imported="";
        using(var cmd=c.CreateCommand())
        {cmd.Transaction=tx;cmd.CommandText="SELECT Id,FileName,ImportedUtc FROM BlgReturnImports ORDER BY Id DESC LIMIT 1;";using var r=cmd.ExecuteReader();if(r.Read()){importId=r.GetInt64(0);file=r.GetString(1);imported=r.GetString(2);}}
        var vendor=VendorProfileService.Analyze(c,tx);
        var blg=new List<ComparisonBlgRow>();
        using(var cmd=c.CreateCommand())
        {
            cmd.Transaction=tx;cmd.CommandText="""
                SELECT RowNumber,ReturnDate,Tracking,Vret,VendorCode,Market,VendorRaw,PurchaseOrder,Product,Quantity,WorkStatus,NeedsReview,WarningsJson
                FROM OperationalBlgVendor WHERE ImportId=$id ORDER BY RowNumber;
                """;cmd.Parameters.AddWithValue("$id",importId);using var r=cmd.ExecuteReader();
            while(r.Read())blg.Add(new(r.GetInt64(0),r.IsDBNull(1)?null:r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7),r.GetString(8),Quantity(r.IsDBNull(9)?null:r.GetString(9)),r.GetString(10),r.GetInt32(11)!=0,r.GetString(12)));
        }
        var receipts=ReadReceipts(c,tx);
        tx.Commit();
        var report=Compare(vendor,blg,importId,file,imported,unmatchedDays,DateOnly.FromDateTime(DateTime.Today));
        return WithReceipts(report,receipts);
    }

    // Physical receipts and Excel are independent evidence. Never add their quantities together.
    private static IReadOnlyList<ComparisonReceipt> ReadReceipts(SqliteConnection c,SqliteTransaction tx)
    {
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT w.Id,w.RegisterId,coalesce(r.ReturnId,''),coalesce(r.VendorCode,''),coalesce(r.Market,''),
                   w.Vret,w.Tracking,w.SavedUtc,w.SourceStatus,w.Note,
                   l.Ean,l.Product,l.MaterialCode,l.PurchaseOrder,l.Received,l.Condition
            FROM OperationalReceiptVendor w LEFT JOIN ReturnRegister r ON r.Id=w.RegisterId
            JOIN OperationalReceiptLineVendor l ON l.ReceiptId=w.Id ORDER BY w.Id,l.Id;
            """;
        using var reader=cmd.ExecuteReader();
        var result=new List<ComparisonReceipt>();
        var lines=new List<ComparisonReceiptLine>();
        ComparisonReceipt? current=null;
        while(reader.Read())
        {
            var id=reader.GetInt64(0);
            if(current?.Id!=id)
            {
                if(current is not null)result.Add(current with {Lines=lines.ToArray()});
                lines=[];
                current=new(id,reader.IsDBNull(1)?null:reader.GetInt64(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),
                    reader.GetString(5),reader.GetString(6),reader.GetString(7),reader.GetString(8),reader.GetString(9),[]);
            }
            lines.Add(new(reader.GetString(10),reader.GetString(11),reader.GetString(12),reader.GetString(13),reader.GetInt32(14),reader.GetString(15)));
        }
        if(current is not null)result.Add(current with {Lines=lines.ToArray()});
        return result;
    }

    internal static VendorComparisonReport WithReceipts(VendorComparisonReport report,IReadOnlyList<ComparisonReceipt> receipts)
    {
        var groups=receipts.Where(r=>r.RegisterId.HasValue).GroupBy(r=>(Id(r.VendorCode),Id(r.ReturnId)))
            .ToDictionary(g=>g.Key,g=>g.ToArray());
        var used=new HashSet<long>();var entries=new List<ComparisonEntry>();
        // If a normalized key is ambiguous, don't allocate its receipts to either profile.
        var unique=report.Entries.Where(e=>e.ReturnId.Length>0).GroupBy(e=>(Id(e.VendorCode),Id(e.ReturnId)))
            .Where(g=>g.Count()==1).Select(g=>g.Key).ToHashSet();
        foreach(var e in report.Entries)
        {
            var key=(Id(e.VendorCode),Id(e.ReturnId));
            if(e.ReturnId.Length==0||!unique.Contains(key)||!groups.TryGetValue(key,out var linked)) {entries.Add(e);continue;}
            foreach(var r in linked)used.Add(r.Id);
            var actual=linked.SelectMany(r=>r.Lines).Where(l=>l.Received>0).ToArray();
            var quantity=actual.Sum(l=>(decimal)l.Received);
            var notes=new List<string>{e.Note,$"Zapisano {linked.Length} przyjęć ARC, razem {quantity} szt. Nie doliczono ich do Excela."};
            bool idsOk=linked.All(r=>Id(r.Vret)==Id(e.Vret)&&IsVret(Id(e.Vret)))&&Markets.Contains(Id(e.Market));
            bool validItems=e.QuantityStatus=="Zgodne"&&e.VendorQuantity.HasValue&&e.VendorItems.Count>0&&
                e.VendorItems.All(x=>Id(x.Ean).Length>0&&x.Quantity.HasValue)&&actual.All(x=>Id(x.Ean).Length>0);
            var status=ReceiptReview;
            if(validItems&&idsOk)
            {
                var expected=e.VendorItems.GroupBy(x=>Id(x.Ean)).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.Quantity!.Value));
                var observed=actual.GroupBy(x=>Id(x.Ean)).ToDictionary(g=>g.Key,g=>g.Sum(x=>(decimal)x.Received));
                bool fits=observed.All(k=>expected.TryGetValue(k.Key,out var q)&&k.Value<=q);
                bool poFits=actual.Where(x=>Id(x.PO).Length>0).GroupBy(x=>(Id(x.Ean),Id(x.PO))).All(g=>
                    g.Sum(x=>(decimal)x.Received)<=e.VendorItems.Where(x=>Id(x.Ean)==g.Key.Item1&&Id(x.PO)==g.Key.Item2).Sum(x=>x.Quantity!.Value));
                if(fits&&poFits&&quantity<=e.VendorQuantity!.Value&&expected.Values.Sum()==e.VendorQuantity.Value)
                    status=quantity==e.VendorQuantity.Value?Received:Partial;
                else notes.Add("Różnica ilości lub produktów EAN/PO względem Vendor.");
            }
            else notes.Add("Brak pewnej deklaracji produktowej albo zmieniony identyfikator VRET.");
            if(e.Rows.Count>0||e.CandidateRows.Count>0)
            {status=ReceiptReview;notes.Add("Istnieją też wiersze Excel; wymagają uzgodnienia z przyjęciami ARC. Nie sumujemy źródeł.");}
            if(linked.Any(r=>r.SourceStatus.Contains("ręcznie",StringComparison.OrdinalIgnoreCase)||r.SourceStatus.Contains("brak pewnej",StringComparison.OrdinalIgnoreCase)))
                notes.Add("Powiązanie lub deklaracja listu niepotwierdzona w Vendor; zgodność ilości nie jest potwierdzeniem tożsamości paczki.");
            if(actual.Any(l=>l.Condition is "Uszkodzony" or "Niekompletny" or "Inny"))
            {status=ReceiptReview;notes.Add("Co najmniej jeden produkt ma zastrzeżenia dotyczące stanu.");}
            entries.Add(e with {Status=status,Note=string.Join(" ",notes),Receipts=linked,Tracking=Values(e.Tracking.Concat(linked.Select(r=>r.Tracking)))});
        }
        // Never auto-assign a temporary receipt solely because a manual VRET or product agrees.
        foreach(var r in receipts.Where(r=>!used.Contains(r.Id)))
        {
            bool temporary=!r.RegisterId.HasValue;
            entries.Add(new ComparisonEntry(r.ReturnId,r.Vret,r.VendorCode,r.Market,temporary?Temporary:ReceiptReview,
                null,null,null,null,temporary?"Zapisano fizyczne przyjęcie. Oczekuje na potwierdzenie powiązania z Vendor.":"Zapisane powiązanie nie ma jednoznacznego profilu w aktualnym odczycie Vendor.",
                [],[],[],Values(new[]{r.Tracking}),Values(r.Lines.Select(x=>x.PO)),"—","—",[]) {Receipts=new[]{r}});
        }
        return report with {Entries=entries.OrderBy(e=>e.Status==ReceiptReview||e.Status==Temporary||e.Status==Review?0:e.Status==New?1:2)
            .ThenBy(e=>e.Vret,StringComparer.Ordinal).ThenBy(e=>e.ReturnId,StringComparer.Ordinal).ToArray()};
    }

    internal static VendorComparisonReport Compare(VendorProfileReport vendor,IReadOnlyList<ComparisonBlgRow> blg,long importId,string file,string imported,int days,DateOnly today)
    {
        // Profile may carry multiple VRETs; index them separately but never pick one silently.
        var indexed=vendor.Profiles.Select(p=>new Indexed(p,
            Values(p.Summaries.Concat(p.Items).SelectMany(s=>s.Rows).Select(r=>r.Get("ShipmentRequestId"))).Where(IsVret).ToArray(),
            Values(p.Tracking.Select(t=>t.TrackingId).Concat(p.Items.SelectMany(s=>s.Rows).Select(r=>r.Get("TrackingNumber")))),
            Values(p.Items.SelectMany(s=>s.Rows).Select(r=>r.Get("PurchaseOrder"))))).ToArray();
        var byVret=new Dictionary<string,List<int>>(StringComparer.Ordinal);var byTracking=new Dictionary<string,List<int>>(StringComparer.Ordinal);
        void Add(Dictionary<string,List<int>> index,string key,int i){if(!index.TryGetValue(key,out var list))index[key]=list=[];list.Add(i);}
        for(int i=0;i<indexed.Length;i++) {foreach(var v in indexed[i].Vrets)Add(byVret,v,i);foreach(var t in indexed[i].Tracking)Add(byTracking,t,i);}
        var matched=indexed.Select(_=>new List<ComparisonBlgRow>()).ToArray();var candidates=indexed.Select(_=>new List<ComparisonBlgRow>()).ToArray();
        var unmatched=new List<Unmatched>();int matchedCount=0,candidateCount=0,hidden=0,missingDates=0,unmatchedCount=0;
        foreach(var row in blg)
        {
            var vret=Id(row.Vret);var tracking=Id(row.Tracking);var account=Id(row.VendorCode);var market=Id(row.Market);
            int[] vs=IsVret(vret)&&byVret.TryGetValue(vret,out var vl)?vl.ToArray():[];
            int[] ts=tracking.Length>0&&byTracking.TryGetValue(tracking,out var tl)?tl.ToArray():[];
            var possible=vs.Concat(ts).Distinct().Order().ToArray();
            // Market and account must be explicit and consistent; exact VRET required for auto matching.
            var exact=vs.Where(i=>Id(indexed[i].Profile.VendorCode)==account&&account.Length>0&&Markets.Contains(market)&&Id(indexed[i].Profile.Market)==market&&indexed[i].Vrets.Length==1).ToArray();
            if(exact.Length==1&&(ts.Length==0||ts.Contains(exact[0])))
            {
                // A shared tracking that points to multiple profiles is not used to allocate extra quantity.
                // The exact scoped VRET remains authoritative if tracking also occurs on that profile.
                matched[exact[0]].Add(row);matchedCount++;continue;
            }
            if(possible.Length>0)
            {
                candidateCount++;
                foreach(var i in possible)candidates[i].Add(row);
                var note=vs.Length==0?"Dopasowanie wyłącznie po numerze listu; wymagana weryfikacja VRET i konta.":
                    exact.Length==1?"VRET i numer listu wskazują różne profile.":"Brak jednoznacznego VRET + konta + rynku lub sprzeczne identyfikatory.";
                unmatched.Add(new(row,possible,note));continue;
            }
            bool hasDate=DateOnly.TryParseExact(row.Date,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date);
            if(!hasDate)missingDates++;
            if(days>0&&hasDate&&date<today.AddDays(1-days)){hidden++;continue;}
            unmatchedCount++;
            unmatched.Add(new(row,[],"Nie znaleziono dokładnego VRET ani numeru listu w dostępnych raportach. Nie oznacza to braku zwrotu w Amazonie."));
        }
        var entries=new List<ComparisonEntry>();
        for(int i=0;i<indexed.Length;i++)
        {
            var x=indexed[i];var p=x.Profile;var rows=matched[i];var possible=candidates[i];var q=p.Quantity;var declared=q?.Declared;var items=q?.Items;var qty=Total(rows);decimal? diff=declared.HasValue&&qty.HasValue?qty-declared:null;
            var notes=new List<string>();string status;
            // Preview only the single Items variant selected by ARC-009. Never combine different exports.
            var vendorItems=q?.CandidateImportId is long candidateId?p.Items.Where(s=>s.ImportId==candidateId).SelectMany(s=>s.Rows)
                .Select(r=>new ComparisonVendorItem(r.ImportId,r.SourceRowId,r.Get("PurchaseOrder"),r.Get("EAN"),r.Get("Product"),Quantity(r.Get("Quantity")))).ToArray():Array.Empty<ComparisonVendorItem>();
            string? poNote=null;bool poDiff=false;
            if(rows.Count>0&&vendorItems.Length>0)
            {
                if(rows.Any(r=>Id(r.PO).Length==0||r.Quantity is null)||vendorItems.Any(r=>Id(r.PO).Length==0||r.Quantity is null))
                    poNote="Nie można porównać ilości według PO: brakuje PO lub ilości w co najmniej jednej pozycji.";
                else
                {
                    var a=vendorItems.GroupBy(r=>Id(r.PO)).ToDictionary(g=>g.Key,g=>g.Sum(r=>r.Quantity!.Value),StringComparer.Ordinal);
                    var b=rows.GroupBy(r=>Id(r.PO)).ToDictionary(g=>g.Key,g=>g.Sum(r=>r.Quantity!.Value),StringComparer.Ordinal);
                    poDiff=a.Count!=b.Count||a.Any(k=>!b.TryGetValue(k.Key,out var value)||value!=k.Value);
                    poNote=poDiff?"Różne zestawy PO lub ilości według PO (porównanie dokładnych numerów).":"Ilości według dokładnych numerów PO są zgodne; produkty nie zostały automatycznie uzgodnione.";
                }
            }
            if(x.Vrets.Length!=1||!Markets.Contains(Id(p.Market)))notes.Add("Profil Vendor nie ma jednego potwierdzonego VRET i rynku.");
            if(possible.Count>0)notes.Add($"{possible.Count} wierszy BLG to tylko kandydaci; ich ilości nie doliczono.");
            if(declared is null)notes.Add("Brak jednej deklarowanej ilości Return_Summary.");
            if(q?.Status!="Zgodne")notes.Add($"Kontrola Summary / Items: {q?.Status??"brak danych"}.");
            if(rows.Any(r=>r.Review))notes.Add("Wiersze Excel mają ostrzeżenia importu; sprawdź szczegóły.");
            if(rows.Count>0&&qty is null)notes.Add("Brak poprawnej ilości w co najmniej jednym wierszu BLG.");
            if(rows.GroupBy(r=>(Id(r.Tracking),Id(r.Vret),Id(r.PO),Id(r.Product),r.Quantity)).Any(g=>g.Count()>1))notes.Add("Identyczne pozycje BLG mogą być osobnymi przyjęciami albo powtórzeniami; nie usuwano ich.");
            if(importId>0&&rows.Count==0&&possible.Count==0&&x.Vrets.Length==1&&Markets.Contains(Id(p.Market))&&declared.HasValue)
            {status=New;notes.Add("Brak dopasowania w aktywnym Excelu (wszystkie lata). Nie jest to potwierdzenie dostawy.");}
            else if(notes.Count>0||importId==0)status=Review;
            else if(diff==0)status=poDiff?Review:Equal;
            else if(diff.HasValue)status=Difference;
            else status=Review;
            if(poNote is not null)notes.Add(poNote);
            if(status==Equal)notes.Add("Zgodność ilości deklarowanej i zapisanej w BLG; nie potwierdza zgodności produktów ani przyjęcia fizycznego.");
            if(status==Difference)notes.Add("Różnica = ilość BLG minus deklaracja Summary.");
            entries.Add(new(p.ReturnId,p.Vret,p.VendorCode,p.Market,status,declared,items,qty,diff,string.Join(" ",notes),rows,possible,[],x.Tracking,x.POs,q?.Status??"Brak danych",p.Status,vendorItems));
        }
        // Unmatched candidates have their own rows. Never aggregate them into a Vendor profile.
        // Group by exact workbook identifiers (not by product name or PO). Unknown IDs stay separate.
        foreach(var g in unmatched.GroupBy(u=>{
            var r=u.Row;var v=Id(r.Vret);var t=Id(r.Tracking);return (Vret:v,Tracking:IsVret(v)?"":t,Vendor:Id(r.VendorCode),Market:Id(r.Market),CandidateSet:string.Join(",",u.Candidates),Separate:v.Length==0&&t.Length==0?r.RowNumber:0L);
        }))
        {
            var rs=g.Select(u=>u.Row).ToArray();var ids=g.SelectMany(u=>u.Candidates).Distinct().Order().ToArray();
            var links=ids.Select(i=>indexed[i].Profile).Select(p=>new ComparisonCandidate(p.ReturnId,p.Vret,p.VendorCode,p.Market)).ToArray();
            var key=g.Key;var status=ids.Length>0||vendor.Profiles.Count==0||!Markets.Contains(key.Market)||key.Vendor.Length==0||(!IsVret(key.Vret)&&key.Tracking.Length==0)||rs.Any(r=>r.Review)||Total(rs) is null?Review:Missing;
            var note=string.Join(" ",g.Select(u=>u.Note).Distinct());
            if(vendor.Profiles.Count==0)note+=" Brak profili Vendor; najpierw zaimportuj i znormalizuj raporty.";
            if(rs.Any(r=>r.Review))note+=" Wiersze BLG mają ostrzeżenia importu.";
            entries.Add(new("",key.Vret,key.Vendor,key.Market,status,null,null,Total(rs),null,note,rs,[],links,Values(rs.Select(r=>r.Tracking)),Values(rs.Select(r=>r.PO)),"—","—",[]));
        }
        return new(DateTimeOffset.Now,importId,file,imported,blg.Count,vendor.Profiles.Count,vendor.PendingImports,vendor.UnassignedRows,matchedCount,candidateCount,hidden,unmatchedCount,missingDates,
            entries.OrderBy(e=>e.Status==Review?0:e.Status==Difference?1:e.Status==New?2:e.Status==Missing?3:4).ThenBy(e=>e.Vret,StringComparer.Ordinal).ThenBy(e=>e.VendorCode,StringComparer.Ordinal).ThenBy(e=>e.ReturnId,StringComparer.Ordinal).ToArray());
    }
}
