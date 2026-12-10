using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record VendorLinkLine(long Id,string Product,string Ean,string PO,decimal? Quantity,string Condition);
public sealed record VendorLinkMatch(long Id,string PO,decimal? DeclaredQuantity,string Ean);
public sealed record VendorLinkProposal(string Source,long SourceId,long CaseId,long SnapshotId,long Revision,string Tracking,string OldVret,
    string Vret,string ReturnId,string Vendor,string Market,string? Summary,string? Items,string QuantityStatus,
    IReadOnlyList<VendorLinkLine> Actual,IReadOnlyList<VendorLinkLine> Declared,IReadOnlyList<VendorLinkMatch> LineMatches,
    bool Direct,bool Consistent,bool Complete,string? Warning);

// A fresh proposal is rebuilt inside the same write transaction as confirmation.
// A source row/receipt is linked once; raw imports and the original physical observations are untouched.
public sealed class OperationalVendorLinkService(ArcDatabaseService database)
{
    private static string Id(string? x)=>(x??"").Trim().ToUpperInvariant();
    private static decimal? Qty(string? x)=>decimal.TryParse(x,NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var n)&&n>=0?n:null;
    private static SqliteCommand Cmd(SqliteConnection c,SqliteTransaction tx,string sql,params (string Name,object? Value)[] ps)
    {var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;foreach(var p in ps)cmd.Parameters.AddWithValue(p.Name,p.Value??DBNull.Value);return cmd;}
    private SqliteConnection Open(bool readOnly=false){var status=database.Read();if(!status.IsReady)throw new InvalidOperationException("Baza niedostępna: "+status.Error);var cs=new SqliteConnectionStringBuilder(database.GetConnectionString());if(readOnly)cs.Mode=SqliteOpenMode.ReadOnly;var c=new SqliteConnection(cs.ToString());try{c.Open();return c;}catch{c.Dispose();throw;}}
    public VendorLinkProposal Read(string source,long id){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);var p=Build(c,tx,source,id);tx.Commit();return p;}
    private static VendorLinkProposal Build(SqliteConnection c,SqliteTransaction tx,string source,long id)
    {
        if(source is not ("ARC" or "Excel")||id<=0)throw new ArgumentException("Nieprawidłowy wpis.");
        long caseId,snapshot,rev;string vret,ret,vendor,market,qtyStatus,json;string? summary,items;
        using(var cmd=Cmd(c,tx,"""
            SELECT o.Id,s.Id,o.Revision,r.Vret,r.ReturnId,r.VendorCode,r.Market,r.Declared,r.Items,r.QuantityStatus,s.ProfileJson
            FROM OperationalPendingVendorLinks p JOIN OperationalCases o ON o.Id=p.CandidateCaseId
            JOIN ReturnRegister r ON r.Id=o.RegisterId JOIN RegisterSnapshots s ON s.Id=(SELECT max(Id) FROM RegisterSnapshots WHERE RegisterId=r.Id)
            WHERE p.Source=$source AND p.SourceId=$id;
            """,("$source",source),("$id",id)))using(var r=cmd.ExecuteReader()){
            if(!r.Read())throw new InvalidOperationException("Brak jednoznacznego kandydata. Odśwież ewidencję; sprawdź list, VRET, konto i rynek.");
            caseId=r.GetInt64(0);snapshot=r.GetInt64(1);rev=r.GetInt64(2);vret=r.GetString(3);ret=r.GetString(4);vendor=r.GetString(5);market=r.GetString(6);summary=r.IsDBNull(7)?null:r.GetString(7);items=r.IsDBNull(8)?null:r.GetString(8);qtyStatus=r.GetString(9);json=r.GetString(10);
        }
        string tracking,oldVret;var actual=new List<VendorLinkLine>();
        using(var cmd=Cmd(c,tx,source=="ARC"?"SELECT Tracking,Vret FROM WarehouseReceipts WHERE Id=$id;":"SELECT Tracking,Vret FROM BlgReturnRows WHERE Id=$id;",("$id",id)))using(var r=cmd.ExecuteReader()){if(!r.Read())throw new InvalidOperationException("Wpis nie istnieje.");tracking=r.GetString(0);oldVret=r.GetString(1);}
        using(var cmd=Cmd(c,tx,source=="ARC"?"SELECT Id,Product,Ean,PurchaseOrder,CAST(Received AS TEXT),Condition FROM WarehouseReceiptLines WHERE ReceiptId=$id ORDER BY Id;":"SELECT Id,Product,'',PurchaseOrder,Quantity,'' FROM BlgReturnRows WHERE Id=$id;",("$id",id)))using(var r=cmd.ExecuteReader())while(r.Read())actual.Add(new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),Qty(r.IsDBNull(4)?null:r.GetString(4)),r.GetString(5)));
        var profile=JsonSerializer.Deserialize<VendorProfile>(json)??throw new InvalidDataException("Nieprawidłowy profil Vendor.");
        var vretSet=profile.Items.Concat(profile.Summaries).SelectMany(f=>f.Rows).Select(r=>Id(r.Get("ShipmentRequestId"))).Where(v=>v.StartsWith("VRET",StringComparison.Ordinal)).Distinct().ToArray();
        if(vretSet.Length!=1||vretSet[0]!=vret)throw new InvalidOperationException("Profil zawiera niejednoznaczny VRET. Najpierw wyjaśnij raporty.");
        // Never add quantities across different files. A selected Items variant is authoritative only when control is clean.
        var selected=profile.Items.SingleOrDefault(f=>f.ImportId==profile.Quantity?.CandidateImportId);
        var authoritative=selected is not null&&qtyStatus=="Zgodne";
        selected??=profile.Items.OrderByDescending(f=>f.ImportId).FirstOrDefault();
        var rows=selected?.Rows??[];var directRows=rows.Where(r=>Id(r.Get("TrackingNumber"))==Id(tracking)).ToArray();
        bool direct=authoritative&&directRows.Length>0&&directRows.All(r=>r.Validation=="OK"&&Qty(r.Get("Quantity")) is not null&&Id(r.Get("EAN"))!=""&&Id(r.Get("PurchaseOrder"))!="")&&directRows.GroupBy(r=>(Id(r.Get("EAN")),Id(r.Get("PurchaseOrder")))).All(g=>g.Select(r=>Id(r.Get("Product"))).Distinct().Count()==1);
        var context=directRows.Length>0?directRows:rows.ToArray();
        var declared=context.GroupBy(r=>(Ean:Id(r.Get("EAN")),PO:Id(r.Get("PurchaseOrder")),Name:Id(r.Get("EAN"))==""?Id(r.Get("Product")):"")).Select(g=>new VendorLinkLine(0,g.First().Get("Product"),g.Key.Ean,g.Key.PO,g.All(r=>Qty(r.Get("Quantity")) is not null)?g.Sum(r=>Qty(r.Get("Quantity"))!.Value):null,"")).ToArray();
        var lineMatches=new List<VendorLinkMatch>();bool sameProducts=actual.Count>0&&declared.Length>0;
        var totals=new Dictionary<(string Ean,string PO),decimal>();
        foreach(var a in actual){
            var matches=declared.Where(d=>(Id(a.Ean)!=""?Id(a.Ean)==Id(d.Ean):Id(a.Product)!=""&&Id(a.Product)==Id(d.Product))&&(Id(a.PO)==""||Id(a.PO)==Id(d.PO))).ToArray();
            if(matches.Length!=1||Id(matches[0].Ean)==""||Id(matches[0].PO)==""||a.Quantity is null){sameProducts=false;continue;}
            var d=matches[0];if(direct)lineMatches.Add(new(a.Id,d.PO,actual.Count(x=>(Id(x.Ean)!=""?Id(x.Ean)==Id(d.Ean):Id(x.Product)==Id(d.Product))&&(Id(x.PO)==""||Id(x.PO)==Id(d.PO)))==1?d.Quantity:null,d.Ean));var key=(d.Ean,d.PO);totals[key]=totals.GetValueOrDefault(key)+a.Quantity.Value;
        }
        bool consistent=direct&&sameProducts&&declared.All(d=>d.Quantity is not null&&totals.TryGetValue((d.Ean,d.PO),out var n)&&n==d.Quantity.Value)&&actual.All(a=>a.Condition is "" or "Kompletny" or "Nie oceniono");
        // A single parcel does not establish completeness of a multi-parcel return. Excel is not new physical evidence.
        bool complete=source=="ARC"&&consistent&&profile.Status=="Powiązany"&&actual.All(a=>Id(a.Ean)!="")&&Qty(summary) is decimal q&&declared.Sum(d=>d.Quantity??0)==q&&profile.Tracking.Select(t=>Id(t.TrackingId)).Concat(rows.Select(r=>Id(r.Get("TrackingNumber")))).Where(t=>t!="").Distinct().Count()==1;
        using(var cmd=Cmd(c,tx,"SELECT count(*) FROM OperationalReceiptLinks WHERE CaseId=$case;",("$case",caseId)))if(Convert.ToInt64(cmd.ExecuteScalar())>0)complete=false;
        using(var cmd=Cmd(c,tx,"""
            SELECT count(*) FROM BlgReturnRows WHERE ImportId=(SELECT max(Id) FROM BlgReturnImports)
            AND (upper(trim(Tracking))=$tracking OR (Vret=$vret AND VendorCode=$vendor));
            """,("$tracking",Id(tracking)),("$vret",vret),("$vendor",vendor)))if(source=="ARC"&&Convert.ToInt64(cmd.ExecuteScalar())>0)complete=false;
        using(var cmd=Cmd(c,tx,"SELECT count(*) FROM WarehouseReceipts WHERE upper(trim(Tracking))=$tracking AND Id<>$id;",("$tracking",Id(tracking)),("$id",id)))if(source=="ARC"&&Convert.ToInt64(cmd.ExecuteScalar())>0)complete=false;
        // Block confirmation if report processing is newer than the last register synchronization.
        string? warning=null;
        using(var cmd=Cmd(c,tx,"""
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM RegisterSyncRuns) OR
                EXISTS(SELECT 1 FROM RegisterSyncRuns WHERE Id=(SELECT max(Id) FROM RegisterSyncRuns) AND PendingImports>0) OR
                EXISTS(SELECT 1 FROM NormalizationRuns WHERE julianday(CompletedUtc)>julianday((SELECT SourceCheckedAt FROM RegisterSyncRuns ORDER BY Id DESC LIMIT 1))) OR
                EXISTS(SELECT 1 FROM ImportRuns WHERE Status='Imported' AND julianday(CompletedUtc)>julianday((SELECT SourceCheckedAt FROM RegisterSyncRuns ORDER BY Id DESC LIMIT 1)))
                THEN 1 ELSE 0 END;
            """))if(Convert.ToInt64(cmd.ExecuteScalar())!=0)warning="Raporty wymagają synchronizacji. Najpierw wykonaj synchronizację w Centrum importu.";
        return new(source,id,caseId,snapshot,rev,tracking,oldVret,vret,ret,vendor,market,summary,items,qtyStatus,actual,declared,lineMatches,direct,consistent,complete,warning);
    }
    public void Confirm(VendorLinkProposal shown)
    {
        using var c=Open();using var tx=c.BeginTransaction();
        var p=Build(c,tx,shown.Source,shown.SourceId);
        if(JsonSerializer.Serialize(p)!=JsonSerializer.Serialize(shown))throw new InvalidOperationException("Dane zmieniły się od otwarcia szczegółów. Otwórz ponownie.");
        if(p.Warning is not null)throw new InvalidOperationException(p.Warning);
        using(var cmd=Cmd(c,tx,"SELECT EffectiveStage FROM OperationalQueue WHERE CaseId=$case;",("$case",p.CaseId)))if((string?)cmd.ExecuteScalar() is "DisputePending" or "DisputeSent" or "CorrectionReady" or "CorrectionIssued" or "PostCorrectionReview")throw new InvalidOperationException("Sprawa jest już w późniejszym etapie obsługi. Wymaga ręcznej weryfikacji.");
        var now=DateTimeOffset.UtcNow.ToString("O",CultureInfo.InvariantCulture);var evidence=JsonSerializer.Serialize(p);
        if(p.Source=="ARC"){
            long old;using(var cmd=Cmd(c,tx,"SELECT CaseId FROM OperationalReceiptLinks WHERE ReceiptId=$id;",("$id",p.SourceId)))old=Convert.ToInt64(cmd.ExecuteScalar());
            using(var cmd=Cmd(c,tx,"UPDATE OperationalReceiptLinks SET CaseId=$case,LinkedUtc=$now WHERE ReceiptId=$id AND CaseId=$old;",("$case",p.CaseId),("$now",now),("$id",p.SourceId),("$old",old)))if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Przyjęcie zostało już powiązane.");
            using(var cmd=Cmd(c,tx,"UPDATE OperationalCases SET SupersededByCaseId=$case,Revision=Revision+1 WHERE Id=$old AND RegisterId IS NULL AND NOT EXISTS(SELECT 1 FROM OperationalReceiptLinks WHERE CaseId=$old);",("$case",p.CaseId),("$old",old)))if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Sprawa tymczasowa zmieniła się.");
            using(var cmd=Cmd(c,tx,"INSERT INTO OperationalCaseEvents(CaseId,RecordedUtc,EventType,ReceiptId,Detail) VALUES($old,$now,'VendorLinkSuperseded',$id,$detail);",("$old",old),("$now",now),("$id",p.SourceId),("$detail",evidence)))cmd.ExecuteNonQuery();
        }else{
            using var cmd=Cmd(c,tx,"INSERT INTO OperationalBlgLinks(BlgRowId,CaseId,ConfirmedUtc,Evidence) VALUES($id,$case,$now,$detail);",("$id",p.SourceId),("$case",p.CaseId),("$now",now),("$detail",evidence));cmd.ExecuteNonQuery();
        }
        using(var cmd=Cmd(c,tx,"INSERT INTO OperationalVendorConfirmations(CaseId,ReceiptId,BlgRowId,SnapshotId,ConfirmedUtc,Evidence) VALUES($case,$receipt,$blg,$snap,$now,$detail);",("$case",p.CaseId),("$receipt",p.Source=="ARC"?(long?)p.SourceId:null),("$blg",p.Source=="Excel"?(long?)p.SourceId:null),("$snap",p.SnapshotId),("$now",now),("$detail",evidence)))cmd.ExecuteNonQuery();
        using(var cmd=Cmd(c,tx,"UPDATE OperationalCases SET Stage=$stage,Revision=Revision+1 WHERE Id=$case AND Revision=$rev;",("$stage",p.Complete?"Verified":"Review"),("$case",p.CaseId),("$rev",p.Revision)))if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Sprawa zmieniła się.");
        using(var cmd=Cmd(c,tx,"INSERT INTO OperationalCaseEvents(CaseId,RecordedUtc,EventType,ReceiptId,Detail) VALUES($case,$now,'VendorLinkConfirmed',$receipt,$detail);",("$case",p.CaseId),("$now",now),("$receipt",p.Source=="ARC"?(long?)p.SourceId:null),("$detail",evidence)))cmd.ExecuteNonQuery();
        tx.Commit();
    }
}
