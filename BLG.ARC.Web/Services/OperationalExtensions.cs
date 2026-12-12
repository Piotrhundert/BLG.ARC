using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace BLG.ARC.Web.Services;
public sealed record StockLine(long Id,long ReceiptId,long CaseId,string Tracking,string Vret,string Market,string Ean,string Code,string Product,string ReceivedUtc,long Quantity,string Stage,bool NeedsReview)
{
    public int? Age => DateTimeOffset.TryParse(ReceivedUtc,CultureInfo.InvariantCulture,DateTimeStyles.None,out var d)&&d.ToLocalTime().Date<=DateTime.Today?(DateTime.Today-d.ToLocalTime().Date).Days:null;
    public string Bucket=>Age switch{null=>"Brak potwierdzonej daty",<=7=>"0–7 dni",<=14=>"8–14 dni",<=30=>"15–30 dni",<=60=>"31–60 dni",_=>"Powyżej 60 dni"};
}
public sealed record StockRead(IReadOnlyList<StockLine> Lines,long CorrectedUnits,long ReviewUnits,string Token);
public sealed record DeliveryCheck(long Id,string Saved,string Status,string? FollowUp,string Pod,string Note);
public sealed record DeliveryRow(long CaseId,long SnapshotId,string ShipmentId,string Tracking,string Vret,string Market,string Carrier,string VendorStatus,string? Dispatch,long? Expected,long Received,bool Uncertain,IReadOnlyList<DeliveryCheck> History)
{
    public int? Age=>DateOnly.TryParseExact(Dispatch,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var d)&&d<=DateOnly.FromDateTime(DateTime.Today)?DateOnly.FromDateTime(DateTime.Today).DayNumber-d.DayNumber:null;
    public bool Complete=>!Uncertain&&Expected is >0&&Expected==Received;
}
public sealed record SearchHit(string Source,string Key,string Market,string Text,string Target);
public sealed record AuditRow(string Source,long Id,long CaseOrRegister,string Date,string Type,string Detail,string Before,string After);
public sealed record InventoryCount(long LineId,long? Counted,string Note);
public sealed record InventoryHistory(long Id,string Date,long Lines,long Differences,string Note);
public sealed record FinanceEntry(long Id,long CaseId,string Kind,string Currency,long Minor,string Document,string Date,string Evidence)
{ public decimal Amount=>Minor/100m; }
public sealed record MonthlyActivity(string Date,string Market,long Receipts,long Units,long Corrections,long Disputes);
public sealed partial class OperationalWorkflowService
{
    public StockRead Stock(){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);var result=Stock(c,tx);tx.Commit();return result;}
    private static StockRead Stock(SqliteConnection c,SqliteTransaction tx){
        // Full correction model of v0.27. A later receipt never disappears just because a case was settled.
        // Historical correction evidence must agree with the original receipt group, otherwise flag all affected units.
        var lines=new List<StockLine>();long corrected=0,review=0;
        using var cmd=Cmd(c,tx,"""
            WITH receipt_data AS MATERIALIZED (
                SELECT p.Id,p.ReceiptId,l.CaseId,w.Tracking,coalesce(nullif(v.Vret,''),w.Vret,'') Vret,coalesce(v.Market,'') Market,
                    p.Ean,p.MaterialCode,p.Product,w.SavedUtc,p.Received,coalesce(q.EffectiveStage,'Review') Stage,
                    k.Number,k.LastReceipt,k.IssuedUtc,k.Evidence,l.LinkedUtc,p.PurchaseOrder
                FROM OperationalReceiptLineVendor p JOIN WarehouseReceipts w ON w.Id=p.ReceiptId
                JOIN OperationalReceiptLinks l ON l.ReceiptId=w.Id JOIN OperationalCases o ON o.Id=l.CaseId
                LEFT JOIN ReturnRegister v ON v.Id=o.RegisterId LEFT JOIN OperationalQueue q ON q.CaseId=l.CaseId
                LEFT JOIN OperationalCorrections k ON k.CaseId=l.CaseId AND k.Number IS NOT NULL
                WHERE p.Received>0
            ), eligible AS MATERIALIZED (
                SELECT * FROM receipt_data WHERE Number IS NOT NULL AND ReceiptId<=LastReceipt
                AND julianday(LinkedUtc)<=julianday(IssuedUtc) AND julianday(SavedUtc)<=julianday(IssuedUtc)
            ), matched AS (
                SELECT e.CaseId FROM eligible e GROUP BY e.CaseId
                HAVING sum(e.Received)=(SELECT sum(CAST(json_extract(j.value,'$.Quantity') AS INTEGER)) FROM json_each(e.Evidence,'$.ActualLines') j)
                AND NOT EXISTS(SELECT 1 FROM eligible x WHERE x.CaseId=e.CaseId GROUP BY upper(trim(x.Tracking)),upper(trim(x.Ean)),upper(trim(x.PurchaseOrder)),x.Product
                    HAVING sum(x.Received)<>coalesce((SELECT sum(CAST(json_extract(j.value,'$.Quantity') AS INTEGER)) FROM json_each(e.Evidence,'$.ActualLines') j
                      WHERE upper(trim(json_extract(j.value,'$.Tracking')))=upper(trim(x.Tracking)) AND upper(trim(json_extract(j.value,'$.Ean')))=upper(trim(x.Ean)) AND upper(trim(json_extract(j.value,'$.PO')))=upper(trim(x.PurchaseOrder)) AND json_extract(j.value,'$.Product')=x.Product),-1))
                AND NOT EXISTS(SELECT 1 FROM json_each(e.Evidence,'$.ActualLines') j WHERE json_extract(j.value,'$.Quantity')>0 AND NOT EXISTS(
                    SELECT 1 FROM eligible x WHERE x.CaseId=e.CaseId AND upper(trim(json_extract(j.value,'$.Tracking')))=upper(trim(x.Tracking)) AND upper(trim(json_extract(j.value,'$.Ean')))=upper(trim(x.Ean))))
            ) SELECT d.Id,d.ReceiptId,d.CaseId,d.Tracking,d.Vret,d.Market,d.Ean,d.MaterialCode,d.Product,d.SavedUtc,d.Received,d.Stage,
                CASE WHEN EXISTS(SELECT 1 FROM eligible e JOIN matched m ON m.CaseId=e.CaseId WHERE e.Id=d.Id) THEN 1 ELSE 0 END,
                CASE WHEN d.Number IS NOT NULL THEN 1 ELSE 0 END
            FROM receipt_data d ORDER BY d.SavedUtc,d.Id;
            """);using var r=cmd.ExecuteReader();while(r.Read()){
            var qty=r.GetInt64(10);if(r.GetInt64(12)!=0){corrected+=qty;continue;}
            var uncertain=r.GetInt64(13)!=0;if(uncertain)review+=qty;
            lines.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7),r.GetString(8),r.GetString(9),qty,r.GetString(11),uncertain));
        }
        var token=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(lines.Select(x=>new{x.Id,x.CaseId,x.Quantity,x.NeedsReview,x.Product,x.Ean,x.Code,x.Tracking})))));
        return new(lines,corrected,review,token);
    }
    public (int Warning,int Urgent) DeliveryThresholds(){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);using var cmd=Cmd(c,tx,"SELECT WarningDays,UrgentDays FROM ArcLocalPreferences WHERE Id=1;");using var r=cmd.ExecuteReader();r.Read();return(r.GetInt32(0),r.GetInt32(1));}
    public void SaveDeliveryThresholds(int warning,int urgent){if(warning<1||urgent<warning||urgent>365)throw new ArgumentException("Wymagane 1 ≤ próg ostrzegawczy ≤ pilny ≤ 365.");using var c=Open();using var tx=c.BeginTransaction();using var cmd=Cmd(c,tx,"UPDATE ArcLocalPreferences SET WarningDays=$w,UrgentDays=$u WHERE Id=1;",("$w",warning),("$u",urgent));cmd.ExecuteNonQuery();tx.Commit();}
    public IReadOnlyList<DeliveryRow> Deliveries(){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);var a=Deliveries(c,tx);tx.Commit();return a;}
    private static IReadOnlyList<DeliveryRow> Deliveries(SqliteConnection c,SqliteTransaction tx){
        var checks=new Dictionary<(long,string,string),List<DeliveryCheck>>();using(var cmd=Cmd(c,tx,"SELECT Id,CaseId,ShipmentId,Tracking,CheckedUtc,Status,FollowUp,PodReference,Note FROM ArcDeliveryChecks ORDER BY Id DESC;"))using(var r=cmd.ExecuteReader())while(r.Read()){
            var k=(r.GetInt64(1),r.GetString(2),r.GetString(3));if(!checks.TryGetValue(k,out var history))checks[k]=history=[];history.Add(new(r.GetInt64(0),r.GetString(4),r.GetString(5),r.IsDBNull(6)?null:r.GetString(6),r.GetString(7),r.GetString(8)));
        }
        var profiles=new List<(long Id,long Snap,VendorProfile Profile)>();using(var cmd=Cmd(c,tx,"SELECT CaseId,SnapshotId,ProfileJson FROM OperationalLatestProfiles;"))using(var r=cmd.ExecuteReader())while(r.Read()){
            var p=JsonSerializer.Deserialize<VendorProfile>(r.GetString(2));if(p is not null)profiles.Add((r.GetInt64(0),r.GetInt64(1),p));}
        var received=new Dictionary<(long,string),long>();using(var cmd=Cmd(c,tx,"SELECT l.CaseId,upper(trim(w.Tracking)),sum(p.Received) FROM OperationalReceiptLinks l JOIN WarehouseReceipts w ON w.Id=l.ReceiptId JOIN WarehouseReceiptLines p ON p.ReceiptId=w.Id GROUP BY l.CaseId,upper(trim(w.Tracking));"))using(var r=cmd.ExecuteReader())while(r.Read())received[(r.GetInt64(0),r.GetString(1))]=r.GetInt64(2);
        var trackOwners=profiles.SelectMany(x=>x.Profile.Tracking.Select(t=>Key(t.TrackingId)).Concat(SelectedItems(x.Profile).Select(t=>Key(t.Get("TrackingNumber")))).Where(t=>t!="").Distinct().Select(t=>(t,x.Id))).GroupBy(x=>x.t).ToDictionary(g=>g.Key,g=>g.Count());
        var receivedLines=new Dictionary<(long,string),List<(string Ean,string PO,long Qty)>>();
        using(var cmd=Cmd(c,tx,"SELECT l.CaseId,upper(trim(w.Tracking)),upper(trim(p.Ean)),upper(trim(p.PurchaseOrder)),p.Received FROM OperationalReceiptLinks l JOIN WarehouseReceipts w ON w.Id=l.ReceiptId JOIN OperationalReceiptLineVendor p ON p.ReceiptId=w.Id WHERE p.Received>0;"))using(var r=cmd.ExecuteReader())while(r.Read()){var key=(r.GetInt64(0),r.GetString(1));if(!receivedLines.TryGetValue(key,out var list))receivedLines[key]=list=[];list.Add((r.GetString(2),r.GetString(3),r.GetInt64(4)));}
        var result=new List<DeliveryRow>();foreach(var (id,snap,p) in profiles){
            var items=SelectedItems(p);var tracks=p.Tracking.Select(t=>(Shipment:Key(t.ShipmentId),Tracking:Key(t.TrackingId),T:(VendorTracking?)t)).Where(t=>t.Tracking!="").ToList();
            foreach(var t in items.Select(x=>Key(x.Get("TrackingNumber"))).Where(x=>x!="").Distinct())if(!tracks.Any(x=>x.Tracking==t))tracks.Add(("",t,null));
            foreach(var t in tracks){var obs=t.T?.Observations??[];string[] Values(string field)=>obs.Select(x=>x.Get(field)).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().ToArray();var dates=Values("DispatchDate");var lines=items.Where(x=>Key(x.Get("TrackingNumber"))==t.Tracking).ToArray();var qty=lines.Select(x=>Quantity(x.Get("Quantity"))).ToArray();
                var ambiguous=tracks.Count(x=>x.Tracking==t.Tracking)!=1||t.T?.NeedsReview==true||trackOwners.GetValueOrDefault(t.Tracking)!=1;
                var expected=!ambiguous&&p.Quantity?.Status=="Zgodne"&&p.Status=="Powiązany"&&qty.Length>0&&qty.All(x=>x.HasValue)&&lines.All(x=>x.Validation=="OK")&&qty.Sum(x=>x??0)<=long.MaxValue?(long?)qty.Sum(x=>x!.Value):null;
                var expectedGroups=lines.GroupBy(x=>(Ean:Key(x.Get("EAN")),PO:Key(x.Get("PurchaseOrder")))).ToDictionary(g=>g.Key,g=>g.Sum(x=>Quantity(x.Get("Quantity"))??0));
                var actualGroups=(receivedLines.GetValueOrDefault((id,t.Tracking))??[]).GroupBy(x=>(x.Ean,x.PO)).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.Qty));
                var identities=expectedGroups.Keys.All(x=>x.Ean!=""&&x.PO!="")&&actualGroups.Keys.All(x=>x.Ean!=""&&x.PO!=""&&expectedGroups.ContainsKey(x));
                var sameGroups=expectedGroups.Count==actualGroups.Count&&expectedGroups.All(x=>actualGroups.TryGetValue(x.Key,out var a)&&a==x.Value);
                var actual=received.GetValueOrDefault((id,t.Tracking));
                result.Add(new(id,snap,t.Shipment,t.Tracking,p.Vret,p.Market,string.Join(" / ",Values("Carrier")),string.Join(" / ",Values("Status")),dates.Length==1?dates[0]:null,expected,actual,ambiguous||expected is null||!identities||(actual==expected&&!sameGroups),checks.TryGetValue((id,t.Shipment,t.Tracking),out var h)?h:[]));
            }
        }return result;
    }
    public void SaveDeliveryCheck(DeliveryRow shown,string status,DateTime? follow,string? pod,string? note){
        if(!new[]{"Do kontroli","W drodze","Doręczono wg przewoźnika","Nie doręczono wg przewoźnika","Brak danych"}.Contains(status))throw new ArgumentException("Nieprawidłowy status.");
        pod=(pod??"").Trim();note=(note??"").Trim();if(pod.Length>500||note.Length>4000)throw new ArgumentException("Zbyt długi opis.");
        using var c=Open();using var tx=c.BeginTransaction();var row=Deliveries(c,tx).SingleOrDefault(x=>x.CaseId==shown.CaseId&&x.ShipmentId==shown.ShipmentId&&x.Tracking==shown.Tracking);if(row is null||row.SnapshotId!=shown.SnapshotId||row.History.FirstOrDefault()?.Id!=shown.History.FirstOrDefault()?.Id)throw new InvalidOperationException("Dane zmieniły się, odśwież list.");
        using var cmd=Cmd(c,tx,"INSERT INTO ArcDeliveryChecks(CaseId,ShipmentId,Tracking,SnapshotId,CheckedUtc,Status,FollowUp,PodReference,Note) VALUES($id,$s,$t,$snap,$now,$status,$follow,$pod,$note);",("$id",row.CaseId),("$s",row.ShipmentId),("$t",row.Tracking),("$snap",row.SnapshotId),("$now",Now()),("$status",status),("$follow",follow?.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)),("$pod",pod),("$note",note));cmd.ExecuteNonQuery();Event(c,tx,row.CaseId,"DeliveryChecked",JsonSerializer.Serialize(new{row.Tracking,row.ShipmentId,Previous=row.History.FirstOrDefault(),Status=status,FollowUp=follow,Pod=pod,Note=note}));tx.Commit();
    }
    public IReadOnlyList<SearchHit> GlobalSearch(string search,int offset){var q=Key(search);if(q.Length<2||q.Length>250)throw new ArgumentException("Wpisz 2–250 znaków.");if(offset<0)throw new ArgumentException("Nieprawidłowa strona.");using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);var hits=new List<SearchHit>();using var cmd=Cmd(c,tx,"""
        WITH hits AS (
        SELECT 'Sprawa' Source,CAST(CaseId AS TEXT) Key,Market,coalesce(Vret,'')||' · '||coalesce(Tracking,'')||' · '||coalesce(Products,'') Text,'softlab?case='||CaseId Target,coalesce(SearchText,'')||' '||coalesce(ReturnId,'')||' '||coalesce(Vret,'')||' '||coalesce(Tracking,'')||' '||coalesce(Products,'') Search FROM OperationalQueue
        UNION ALL SELECT 'Excel BLG',CAST(Id AS TEXT),Market,Vret||' · '||Tracking||' · '||Product,'blg-returns',SearchText||' '||RawJson FROM BlgReturnRows WHERE ImportId=(SELECT max(Id) FROM BlgReturnImports)
        UNION ALL SELECT 'Kartoteka',CAST(Id AS TEXT),'',MaterialCode||' · '||MaterialName||' · '||coalesce(Barcode,''),'material-catalog',SearchText||' '||coalesce(Barcode,'') FROM MaterialCatalogRows WHERE ImportId=(SELECT max(Id) FROM MaterialCatalogImports)
        UNION ALL SELECT 'Korekta',CAST(CaseId AS TEXT),Market,Number,'softlab?case='||CaseId,Number FROM OperationalCorrections WHERE Number IS NOT NULL
        UNION ALL SELECT 'DISPUTE',CAST(Id AS TEXT),Market,coalesce(Number,'')||' · '||Note,'disputes?case='||CaseId,coalesce(Number,'')||' '||Note FROM OperationalDisputes
        UNION ALL SELECT 'Faktura Vendor',CAST(p.CaseId AS TEXT),p.Market,coalesce(json_extract(j.value,'$.Fields.InvoiceNumber'),'')||' · '||p.Vret,'softlab?case='||p.CaseId,coalesce(json_extract(j.value,'$.Fields.InvoiceNumber'),'') FROM OperationalLatestProfiles p,json_each(p.ProfileJson,'$.Summaries') f,json_each(f.value,'$.Rows') j WHERE trim(coalesce(json_extract(j.value,'$.Fields.InvoiceNumber'),''))<>''
        UNION ALL SELECT 'Przyjęcie',CAST(w.Id AS TEXT),coalesce(v.Market,''),w.Tracking||' · '||p.Product||' · '||p.Ean,'blg-returns',w.Tracking||' '||w.Vret||' '||p.Product||' '||p.Ean||' '||p.PurchaseOrder||' '||p.MaterialCode FROM WarehouseReceipts w JOIN WarehouseReceiptLines p ON p.ReceiptId=w.Id LEFT JOIN OperationalReceiptLinks l ON l.ReceiptId=w.Id LEFT JOIN OperationalCases o ON o.Id=l.CaseId LEFT JOIN ReturnRegister v ON v.Id=o.RegisterId
        UNION ALL SELECT 'Dokument',CAST(d.Id AS TEXT),coalesce(o.Market,''),d.Kind||' · '||d.Reference,'documents?case='||d.CaseId,d.Reference||' '||d.Note FROM ArcDocumentReferences d LEFT JOIN OperationalQueue o ON o.CaseId=d.CaseId
        UNION ALL SELECT 'Finanse',CAST(f.Id AS TEXT),coalesce(o.Market,''),f.Document||' · '||f.Currency,'finance',f.Document||' '||f.Evidence FROM ArcFinanceEntries f LEFT JOIN OperationalQueue o ON o.CaseId=f.CaseId
        ) SELECT DISTINCT Source,Key,Market,Text,Target FROM hits WHERE instr(upper(Search),$q)>0 ORDER BY Source,Key,Text LIMIT 51 OFFSET $offset;
        """,("$q",q),("$offset",offset));using var r=cmd.ExecuteReader();while(r.Read())hits.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4)));return hits;}
    public void SaveInventory(string token,IReadOnlyList<InventoryCount> counts,string? note){using var c=Open();using var tx=c.BeginTransaction();var current=Stock(c,tx);if(current.Token!=token)throw new InvalidOperationException("Stan zmienił się. Rozpocznij nową kontrolę.");if(current.Lines.Count==0||counts.Count!=current.Lines.Count||counts.Select(x=>x.LineId).Distinct().Count()!=counts.Count)throw new ArgumentException("Sprawdź każdą pozycję migawki.");var map=counts.ToDictionary(x=>x.LineId);foreach(var l in current.Lines){if(!map.TryGetValue(l.Id,out var n)||n.Counted is null or <0 or >1000000||n.Note.Length>2000||(n.Counted!=l.Quantity&&string.IsNullOrWhiteSpace(n.Note)))throw new ArgumentException("Wymagany wynik każdej pozycji i uzasadnienie różnic.");}note=(note??"").Trim();if(note.Length>2000)throw new ArgumentException("Zbyt długa uwaga.");using var head=Cmd(c,tx,"INSERT INTO ArcInventoryRuns(SavedUtc,Note) VALUES($now,$note) RETURNING Id;",("$now",Now()),("$note",note));var id=Convert.ToInt64(head.ExecuteScalar());foreach(var l in current.Lines){var n=map[l.Id];using var cmd=Cmd(c,tx,"INSERT INTO ArcInventoryLines VALUES($run,$line,$case,$prod,$ean,$code,$track,$expected,$counted,$note);",("$run",id),("$line",l.Id),("$case",l.CaseId),("$prod",l.Product),("$ean",l.Ean),("$code",l.Code),("$track",l.Tracking),("$expected",l.Quantity),("$counted",n.Counted),("$note",n.Note));cmd.ExecuteNonQuery();}tx.Commit();}
    public IReadOnlyList<InventoryHistory> InventoryHistory(){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);using var cmd=Cmd(c,tx,"SELECT r.Id,r.SavedUtc,count(l.LineId),sum(CASE WHEN l.Expected<>l.Counted THEN 1 ELSE 0 END),r.Note FROM ArcInventoryRuns r JOIN ArcInventoryLines l ON l.RunId=r.Id GROUP BY r.Id ORDER BY r.Id DESC LIMIT 100;");using var r=cmd.ExecuteReader();var list=new List<InventoryHistory>();while(r.Read())list.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.GetString(4)));return list;}
    public IReadOnlyList<AuditRow> Audit(string? search,int offset){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);using var cmd=Cmd(c,tx,"""
        WITH a AS (SELECT 'Operacje' Source,Id,CaseId Ref,RecordedUtc Date,EventType Type,Detail,'' Old,'' New FROM OperationalCaseEvents
        UNION ALL SELECT 'Status pracy',Id,RegisterId,SavedUtc,'Status pracy',coalesce(Note,''),OldStatus,NewStatus FROM RegisterWorkEvents
        UNION ALL SELECT 'Import',Id,0,coalesce(CompletedUtc,StartedUtc),ReportType,FileName||' · '||coalesce(ErrorMessage,''),'',Status FROM ImportRuns
        UNION ALL SELECT 'Inwentaryzacja',Id,0,SavedUtc,'Zapis migawki',Note,'','' FROM ArcInventoryRuns
        UNION ALL SELECT 'Finanse',Id,CaseId,SavedUtc,Kind,Document,'',Currency||' '||AmountMinor FROM ArcFinanceEntries)
        SELECT * FROM a WHERE instr(upper(Source||' '||Type||' '||Ref||' '||Detail),$q)>0 ORDER BY Date DESC,Source,Id DESC LIMIT 51 OFFSET $offset;
        """,("$q",Key(search)),("$offset",Math.Max(0,offset)));using var r=cmd.ExecuteReader();var list=new List<AuditRow>();while(r.Read())list.Add(new(r.GetString(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7)));return list;}
    public IReadOnlyList<FinanceEntry> Finance(){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);using var cmd=Cmd(c,tx,"SELECT Id,CaseId,Kind,Currency,AmountMinor,Document,DocumentDate,Evidence FROM ArcFinanceEntries ORDER BY DocumentDate DESC,Id DESC;");using var r=cmd.ExecuteReader();var list=new List<FinanceEntry>();while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.GetString(3),r.GetInt64(4),r.GetString(5),r.GetString(6),r.GetString(7)));return list;}
    public void AddFinance(long id,string kind,string currency,decimal amount,string? document,DateTime date,string? evidence){
        currency=Key(currency);document=Key(document);evidence=(evidence??"").Trim();if(!new[]{"Source","Planned","Issued","Claim","Recovered"}.Contains(kind)||!new[]{"PLN","EUR","GBP","SEK"}.Contains(currency)||amount<0||amount>1000000000||amount*100!=decimal.Truncate(amount*100)||document.Length is 0 or >250||evidence.Length is 0 or >2000||date.Date>DateTime.Today)throw new ArgumentException("Sprawdź kwotę, walutę, dokument, datę i dowód.");
        using var c=Open();using var tx=c.BeginTransaction();var row=Row(c,tx,id);
        if(kind=="Issued"&&Count(c,tx,"SELECT count(*) FROM OperationalCorrections WHERE CaseId=$id AND upper(trim(Number))=$n;",("$id",id),("$n",document))!=1)throw new InvalidOperationException("Kwota korekty wymaga zarejestrowanego dokumentu SOFTLAB.");
        if((kind is "Claim" or "Recovered") && Count(c,tx,"SELECT count(*) FROM OperationalDisputes WHERE CaseId=$id AND Number IS NOT NULL;",("$id",id))==0)throw new InvalidOperationException("Wymagane zgłoszenie z numerem DISPUTE.");
        // Document amount is entered once per case; a shared document must first have agreed allocation rules.
        if(Count(c,tx,"SELECT count(*) FROM ArcFinanceEntries WHERE Kind=$k AND Currency=$c AND Document=$d;",("$k",kind),("$c",currency),("$d",document))>0)throw new InvalidOperationException("Dokument tego typu i waluty jest już zarejestrowany. Nie powielaj wartości.");
        using var cmd=Cmd(c,tx,"INSERT INTO ArcFinanceEntries(CaseId,Kind,Currency,AmountMinor,Document,DocumentDate,Evidence,SavedUtc) VALUES($id,$k,$c,$a,$d,$date,$e,$now);",("$id",id),("$k",kind),("$c",currency),("$a",(long)(amount*100)),("$d",document),("$date",date.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)),("$e",evidence),("$now",Now()));cmd.ExecuteNonQuery();Event(c,tx,id,"FinanceDocumentRecorded",JsonSerializer.Serialize(new{Kind=kind,Currency=currency,Amount=amount,Document=document,Date=date,Evidence=evidence}));tx.Commit();
    }
    public IReadOnlyList<MonthlyActivity> Month(DateTime month){var start=new DateTime(month.Year,month.Month,1);var end=start.AddMonths(1);using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);using var cmd=Cmd(c,tx,"""
        WITH a AS (
        SELECT date(w.SavedUtc,'localtime') Day,coalesce(r.Market,'') Market,1 Receipts,coalesce(sum(p.Received),0) Units,0 Corrections,0 Disputes FROM WarehouseReceipts w JOIN OperationalReceiptLinks l ON l.ReceiptId=w.Id JOIN OperationalCases o ON o.Id=l.CaseId LEFT JOIN ReturnRegister r ON r.Id=o.RegisterId JOIN WarehouseReceiptLines p ON p.ReceiptId=w.Id GROUP BY w.Id,r.Market
        UNION ALL SELECT date(IssuedUtc,'localtime'),Market,0,0,1,0 FROM OperationalCorrections WHERE Number IS NOT NULL
        UNION ALL SELECT date(CreatedUtc,'localtime'),Market,0,0,0,1 FROM OperationalDisputes
        ) SELECT Day,Market,sum(Receipts),sum(Units),sum(Corrections),sum(Disputes) FROM a WHERE Day>=$start AND Day<$end GROUP BY Day,Market ORDER BY Day,Market;
        """,("$start",start.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)),("$end",end.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)));using var r=cmd.ExecuteReader();var list=new List<MonthlyActivity>();while(r.Read())list.Add(new(r.GetString(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4),r.GetInt64(5)));return list;}
}
