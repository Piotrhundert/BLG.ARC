using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
namespace BLG.ARC.Web.Services;

public sealed record WorkflowLine(string Tracking,string Ean,string PO,string Product,decimal? Quantity,string Condition);
public sealed record WorkflowDifference(string Tracking,string Ean,string PO,string Product,decimal Expected,decimal Received){public decimal Delta=>Received-Expected;}
public sealed record WorkflowAssessment(WorkflowRow Row,long Revision,long ExcelImportId,long LastReceipt,string Fingerprint,bool Fresh,bool ReportsAgree,bool CanVerify,bool CanDispute,
    IReadOnlyList<WorkflowLine> VendorLines,IReadOnlyList<WorkflowLine> ActualLines,IReadOnlyList<WorkflowDifference> Differences,IReadOnlyList<string> Blockers,IReadOnlyList<WorkflowLine> ExcelLines)
{public bool CanReconcileExcel{get;init;} public bool ExcelReconciled{get;init;}}
public sealed record WorkflowDispute(long Id,long CaseId,string Market,string Vendor,string Status,string? Number,string CreatedUtc,string UpdatedUtc,string Note,string? Resolution,string Evidence);
public sealed partial class OperationalWorkflowService
{
    public WorkflowAssessment Assess(long id){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);var a=Assess(c,tx,id);tx.Commit();return a;}
    private static WorkflowAssessment Assess(SqliteConnection c,SqliteTransaction tx,long id)
    {
        var row=Row(c,tx,id);var problems=new List<string>();var vendor=new List<WorkflowLine>();var actual=new List<WorkflowLine>();var excel=new List<WorkflowLine>();
        var fresh=Fresh(c,tx);if(!fresh)problems.Add("Wymagana aktualna synchronizacja Vendor (brak oczekujących importów). ");
        var revision=Count(c,tx,"SELECT Revision FROM OperationalCases WHERE Id=$id;",("$id",id));
        var excelId=Count(c,tx,"SELECT coalesce(max(Id),0) FROM BlgReturnImports;");
        var last=Count(c,tx,"SELECT coalesce(max(ReceiptId),0) FROM OperationalReceiptLinks WHERE CaseId=$id;",("$id",id));
        bool agree=Quantity(row.Summary) is decimal q&&q>0&&Quantity(row.Items)==q&&row.QuantityStatus=="Zgodne";
        if(!agree)problems.Add("Raporty Summary / Items nie są jednoznacznie zgodne. To nie jest potwierdzony brak magazynowy.");
        if(row.RegisterId is null||row.SnapshotId is null||!Markets.Contains(row.Market)||!row.Vret.StartsWith("VRET",StringComparison.Ordinal)||row.SourceStatus!="Powiązany"||row.Vret.Contains(','))problems.Add("Brak pewnych identyfikatorów Vendor / rynku albo profil wymaga weryfikacji.");
        if(row.Stage is "CorrectionIssued" or "PostCorrectionReview")problems.Add("Korekta została już zarejestrowana; nowe dane wymagają odrębnego uzgodnienia.");
        if(row.CandidateReceipts>0)problems.Add("Istnieją inne możliwe przyjęcia dla tego zwrotu. Uzgodnij powiązania.");
        if(row.ReceiptCount==0)problems.Add("Brak fizycznego przyjęcia ARC; wpis Excel nie jest sam w sobie potwierdzeniem odbioru.");
        if(row.SnapshotId is long snap){var profile=Profile(c,tx,snap);var items=SelectedItems(profile);if(items.Count==0)problems.Add("Brak jednoznacznej migawki Items.");
            foreach(var i in items){var n=Quantity(i.Get("Quantity"));var l=new WorkflowLine(Key(i.Get("TrackingNumber")),Key(i.Get("EAN")),Key(i.Get("PurchaseOrder")),i.Get("Product"),n,"");vendor.Add(l);if(l.Tracking==""||l.Ean==""||l.PO==""||n is null||i.Validation!="OK")problems.Add("Brak pewnego listu, EAN, PO lub ilości w wybranym Items.");}
            if(vendor.Count==0||vendor.Any(x=>x.Quantity is null)||vendor.Sum(x=>x.Quantity??0)!=Quantity(row.Summary))problems.Add("Ilość wybranego Items nie odpowiada Summary.");
            if(vendor.GroupBy(x=>(x.Tracking,x.Ean,x.PO)).Any(g=>g.Select(x=>Key(x.Product)).Distinct().Count()!=1))problems.Add("Sprzeczne nazwy produktu dla EAN / PO / listu.");
            var tracks=vendor.Select(x=>x.Tracking).Where(x=>x!="").Distinct().ToArray();
            if(profile.Tracking.Any(t=>t.NeedsReview||Key(t.TrackingId)==""||!tracks.Contains(Key(t.TrackingId))))problems.Add("Nie wszystkie obserwacje logistyczne są przypisane do pozycji Items.");
            if(tracks.Any(t=>Count(c,tx,"SELECT count(*) FROM OperationalProfileTracks WHERE Tracking=$t;",("$t",t))!=1))problems.Add("List występuje w kilku profilach Vendor.");
        }
        using(var cmd=Cmd(c,tx,"""
            SELECT w.Tracking,p.Ean,p.PurchaseOrder,p.Product,p.Received,p.Condition FROM OperationalReceiptLinks l JOIN WarehouseReceipts w ON w.Id=l.ReceiptId JOIN OperationalReceiptLineVendor p ON p.ReceiptId=w.Id WHERE l.CaseId=$id ORDER BY w.Id,p.Id;
            """,("$id",id)))using(var r=cmd.ExecuteReader())while(r.Read())actual.Add(new(Key(r.GetString(0)),Key(r.GetString(1)),Key(r.GetString(2)),r.GetString(3),r.GetInt64(4),r.GetString(5)));
        using(var cmd=Cmd(c,tx,"""
            SELECT e.Tracking,e.PurchaseOrder,e.Product,e.Quantity FROM OperationalBlgVendor e WHERE e.ImportId=$import AND (EXISTS(SELECT 1 FROM OperationalBlgLinks l WHERE l.BlgRowId=e.Id AND l.CaseId=$id) OR (trim($vret)<>'' AND e.Vret=$vret AND (e.VendorCode=$vendor OR trim(e.VendorCode)='')) OR EXISTS(SELECT 1 FROM OperationalProfileTracks t WHERE t.CaseId=$id AND t.Tracking=upper(trim(e.Tracking))) OR EXISTS(SELECT 1 FROM OperationalReceiptLinks l JOIN WarehouseReceipts w ON w.Id=l.ReceiptId WHERE l.CaseId=$id AND upper(trim(w.Tracking))=upper(trim(e.Tracking)))) ORDER BY e.Id;
            """,("$import",excelId),("$id",id),("$vret",row.Vret),("$vendor",row.Vendor)))using(var r=cmd.ExecuteReader())while(r.Read())excel.Add(new(Key(r.GetString(0)),"",Key(r.GetString(1)),r.GetString(2),Quantity(r.IsDBNull(3)?null:r.GetString(3)),"Excel"));
        bool excelReconciled=false,canReconcileExcel=false;
        if(excel.Count>0||row.ExcelCount>0){
            // Every Excel line must map to exactly one physical list / BLG product / PO group.
            // Different accounts, incomplete pending links or mismatching quantities are not automatically reconciled.
            var physical=actual.Where(x=>x.Quantity>0).GroupBy(x=>(x.Tracking,Product:Key(x.Product),x.PO)).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.Quantity??0));
            var excelTotals=new Dictionary<(string Tracking,string Product,string PO),decimal>();
            bool matched=excel.Count>0&&row.ExcelCount==excel.Count&&fresh&&row.RegisterId.HasValue&&row.SnapshotId.HasValue&&row.SourceStatus=="Powiązany";
            foreach(var e in excel){var candidates=physical.Keys.Where(k=>e.Tracking!=""&&k.Tracking==e.Tracking&&k.Product==Key(e.Product)&&(e.PO==""||k.PO==e.PO)).ToArray();if(candidates.Length!=1||e.Quantity is null||e.Quantity<=0){matched=false;continue;}var k=candidates[0];excelTotals[k]=excelTotals.GetValueOrDefault(k)+e.Quantity.Value;}
            if(excelTotals.Any(k=>physical[k.Key]!=k.Value))matched=false;
            if(Count(c,tx,"SELECT count(*) FROM OperationalPendingVendorLinks WHERE Source='Excel' AND CandidateCaseId=$id;",("$id",id))>0)matched=false;
            if(Count(c,tx,"""
                SELECT count(*) FROM OperationalBlgVendor e WHERE e.ImportId=$import AND
                (e.Vret=$vret OR EXISTS(SELECT 1 FROM OperationalProfileTracks t WHERE t.CaseId=$id AND t.Tracking=upper(trim(e.Tracking))))
                AND ((trim(e.Vret)<>'' AND e.Vret<>$vret) OR (trim(e.VendorCode)<>'' AND e.VendorCode<>$vendor) OR (trim(e.Market)<>'' AND e.Market<>$market));
                """,("$import",excelId),("$vret",row.Vret),("$id",id),("$vendor",row.Vendor),("$market",row.Market))>0)matched=false;
            canReconcileExcel=matched&&row.Stage is not ("CorrectionIssued" or "PostCorrectionReview");
            excelReconciled=matched&&Count(c,tx,"SELECT count(*) FROM OperationalExcelReconciliations WHERE CaseId=$id AND SnapshotId=$s AND LastReceipt=$r AND ExcelImportId=$e AND ExcelCount=$n;",("$id",id),("$s",row.SnapshotId),("$r",last),("$e",excelId),("$n",row.ExcelCount))==1;
            if(!excelReconciled)problems.Add("Możliwe pokrycie Excel i ARC. Rozliczenie zablokowane do potwierdzenia źródeł; ilości nie są sumowane.");
        }
        if(actual.Any(a=>a.Quantity>0&&(a.Ean==""||a.Tracking=="")))problems.Add("Brak fizycznego EAN lub listu.");
        var knownTracks=vendor.Select(x=>x.Tracking).Where(x=>x!="").ToHashSet(StringComparer.Ordinal);
        if(actual.Any(a=>a.Quantity>0&&!knownTracks.Contains(a.Tracking)))problems.Add("Odebrany list nie ma pewnego przypisania w Items.");
        // Missing PO can be resolved only by one exact list/EAN pair; never by name alone.
        var expected=vendor.GroupBy(x=>(x.Tracking,x.Ean,x.PO)).ToDictionary(g=>g.Key,g=>(Name:g.First().Product,Qty:g.Sum(x=>x.Quantity??0)));
        var received=new Dictionary<(string Tracking,string Ean,string PO),(string Name,decimal Qty)>();
        foreach(var a in actual.Where(a=>a.Quantity>0)){
            var keys=expected.Keys.Where(k=>k.Tracking==a.Tracking&&k.Ean==a.Ean&&(a.PO==""||k.PO==a.PO)).ToArray();
            if(keys.Length>1){problems.Add("Niejednoznaczne PO dla fizycznego produktu.");continue;}
            var k=keys.Length==1?keys[0]:(a.Tracking,a.Ean,a.PO);var prev=received.GetValueOrDefault(k);received[k]=(a.Product,prev.Qty+(a.Quantity??0));
        }
        var diff=expected.Keys.Union(received.Keys).OrderBy(k=>k.Tracking).ThenBy(k=>k.Ean).ThenBy(k=>k.PO).Select(k=>new WorkflowDifference(k.Tracking,k.Ean,k.PO,expected.TryGetValue(k,out var e)?e.Name:received[k].Name,expected.GetValueOrDefault(k).Qty,received.GetValueOrDefault(k).Qty)).ToArray();
        // A missing expected parcel is not sufficient for a claim or correction. Explicit final check for each dispute.
        var noReceiptTracks=knownTracks.Except(actual.Select(a=>a.Tracking)).ToArray();
        if(noReceiptTracks.Length>0)problems.Add("Brak zarejestrowanego przyjęcia dla listów: "+string.Join(", ",noReceiptTracks));
        bool hasDiff=diff.Any(d=>d.Delta!=0);bool badCondition=actual.Any(a=>a.Quantity>0&&a.Condition is not ("Kompletny" or "Nie oceniono"));
        bool closed=Count(c,tx,"SELECT count(*) FROM OperationalDisputes WHERE CaseId=$id AND Status<>'Closed';",("$id",id))>0;
        if(closed)problems.Add("Sprawa ma otwarte zgłoszenie DISPUTE.");
        bool canDispute=problems.Count==0&&(hasDiff||badCondition);
        bool canVerify=problems.Count==0&&!hasDiff&&!badCondition&&diff.Length>0;
        if(hasDiff)problems.Add("Różnice ilości / produktu na poziomie list + EAN + PO; BLG minus Vendor.");
        if(badCondition)problems.Add("Stan odebranych produktów wymaga wyjaśnienia.");
        string fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{row.CaseId,row.SnapshotId,ExcelId=excelId,LastReceipt=last,Vendor=vendor,Actual=actual,Excel=excel,Fresh=fresh,Diff=diff,CanVerify=canVerify,CanDispute=canDispute}))));
        return new(row,revision,excelId,last,fingerprint,fresh,agree,canVerify,canDispute,vendor,actual,diff,problems.Distinct().ToArray(),excel){CanReconcileExcel=canReconcileExcel,ExcelReconciled=excelReconciled};
    }
    private static WorkflowAssessment Recheck(SqliteConnection c,SqliteTransaction tx,WorkflowAssessment shown){var a=Assess(c,tx,shown.Row.CaseId);if(a.Fingerprint!=shown.Fingerprint||a.Revision!=shown.Revision)throw new InvalidOperationException("Dane sprawy zmieniły się. Otwórz szczegóły ponownie.");return a;}
    public IReadOnlyList<WorkflowDispute> Disputes(){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);var r=Disputes(c,tx);tx.Commit();return r;}
    private static IReadOnlyList<WorkflowDispute> Disputes(SqliteConnection c,SqliteTransaction tx){using var cmd=Cmd(c,tx,"SELECT Id,CaseId,Market,VendorCode,Status,Number,CreatedUtc,UpdatedUtc,Note,Resolution,Evidence FROM OperationalDisputes ORDER BY Id DESC;");using var r=cmd.ExecuteReader();var list=new List<WorkflowDispute>();while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.GetString(3),r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.GetString(6),r.GetString(7),r.GetString(8),r.IsDBNull(9)?null:r.GetString(9),r.GetString(10)));return list;}
    private static string Required(string? text,int max){var x=(text??"").Trim();if(x.Length==0||x.Length>max)throw new ArgumentException($"Wymagany tekst (1–{max} znaków).");return x;}
    public void CreateDispute(WorkflowAssessment shown,bool complete,string? note){if(!complete)throw new ArgumentException("Potwierdź zakończenie dostaw i rozbieżność.");var text=Required(note,4000);using var c=Open();using var tx=c.BeginTransaction();var a=Recheck(c,tx,shown);if(!a.CanDispute||a.Row.Stage is "CorrectionReady" or "CorrectionIssued" or "PostCorrectionReview")throw new InvalidOperationException("Sprawa nie kwalifikuje się do DISPUTE. Sprawdź blokady.");var evidence=JsonSerializer.Serialize(a);using(var cmd=Cmd(c,tx,"INSERT INTO OperationalDisputes(CaseId,SnapshotId,Market,VendorCode,CreatedUtc,Evidence,Note,UpdatedUtc) VALUES($id,$s,$m,$v,$now,$e,$n,$now);",("$id",a.Row.CaseId),("$s",a.Row.SnapshotId),("$m",a.Row.Market),("$v",a.Row.Vendor),("$now",Now()),("$e",evidence),("$n",text)))cmd.ExecuteNonQuery();SetStage(c,tx,a.Row.CaseId,"DisputePending");Event(c,tx,a.Row.CaseId,"DisputePrepared",evidence);tx.Commit();}
    public void MarkDisputeSent(long id,string? number){var n=Required(number,250);using var c=Open();using var tx=c.BeginTransaction();var d=Disputes(c,tx).SingleOrDefault(x=>x.Id==id&&x.Status=="Pending")??throw new InvalidOperationException("Zgłoszenie nie oczekuje na numer.");using(var cmd=Cmd(c,tx,"UPDATE OperationalDisputes SET Status='Sent',Number=$n,UpdatedUtc=$now WHERE Id=$id AND Status='Pending';",("$n",n),("$now",Now()),("$id",id)))if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Zgłoszenie zmieniło się.");SetStage(c,tx,d.CaseId,"DisputeSent");Event(c,tx,d.CaseId,"DisputeSent",n);tx.Commit();}
    public void CloseDispute(long id,string? resolution){var n=Required(resolution,4000);using var c=Open();using var tx=c.BeginTransaction();var d=Disputes(c,tx).SingleOrDefault(x=>x.Id==id&&x.Status=="Sent")??throw new InvalidOperationException("Zgłoszenie nie jest wysłane.");using(var cmd=Cmd(c,tx,"UPDATE OperationalDisputes SET Status='Closed',Resolution=$n,UpdatedUtc=$now WHERE Id=$id AND Status='Sent';",("$n",n),("$now",Now()),("$id",id)))if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Zgłoszenie zmieniło się.");SetStage(c,tx,d.CaseId,"Review");Event(c,tx,d.CaseId,"DisputeClosed",n);tx.Commit();}
}
