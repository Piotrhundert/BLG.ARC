using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

// Read model only. Source quantities are never merged or treated as interchangeable.
public sealed record BlgOperationalRow(string Source,long Id,long? CaseId,long? ReceiptId,long? ExcelRow,
    string? Date,string Tracking,string Vret,string Vendor,string Market,string PO,string Product,
    string? ExcelQuantity,string? DeclaredForLine,string? Received,string Status,bool Review,bool PossibleOverlap,
    long? CandidateCaseId,long CandidateCount,string Ean,string MaterialCode,string Note,string Condition,
    string RawJson,string WarningsJson,bool PendingVendor,long? PendingVendorCaseId,bool VendorConfirmed);
public sealed record BlgOperationalPage(BlgImport? Active,IReadOnlyList<BlgImport> History,long ExcelRows,long ReceiptLines,
    long Filtered,IReadOnlyList<BlgOperationalRow> Rows,long PendingVendorCount,long DisputeCount);

public sealed class BlgOperationalRegisterService(ArcDatabaseService database)
{
    public const int PageSize=50;
    // Candidate evidence is not an accepted link. Receipt line expectation is only the saved expectation for that line.
    internal const string ProjectionSql="""
        WITH excel_tracking AS (
            SELECT DISTINCT upper(trim(Tracking)) AS Tracking FROM BlgReturnRows
            WHERE ImportId=(SELECT max(Id) FROM BlgReturnImports) AND trim(Tracking)<>''
        ), receipt_tracking AS (
            SELECT DISTINCT upper(trim(Tracking)) AS Tracking FROM WarehouseReceipts WHERE trim(Tracking)<>''
        ), excel_cases AS (
            SELECT DISTINCT coalesce(ConfirmedCaseId,CandidateCaseId) AS CaseId FROM OperationalActiveBlgCandidates
            WHERE coalesce(ConfirmedCaseId,CandidateCaseId) IS NOT NULL
        ), queue AS MATERIALIZED (SELECT CaseId,EffectiveStage FROM OperationalQueue), entries AS (
            SELECT 'Excel' AS Source,b.Id AS Id,l.ConfirmedCaseId AS CaseId,NULL AS ReceiptId,b.RowNumber AS ExcelRow,
                b.ReturnDate AS EntryDate,b.Tracking,coalesce(nullif(json_extract(vc.Evidence,'$.Vret'),''),b.Vret) AS Vret,
                CASE WHEN vc.Id IS NULL THEN b.VendorRaw ELSE json_extract(vc.Evidence,'$.Vendor')||' ('||json_extract(vc.Evidence,'$.Market')||')' END AS Vendor,
                coalesce(json_extract(vc.Evidence,'$.Market'),b.Market) AS Market,
                coalesce(nullif(b.PurchaseOrder,''),json_extract(vc.Evidence,'$.LineMatches[0].PO'),'') AS PO,b.Product,
                b.Quantity AS ExcelQuantity,NULL AS DeclaredForLine,NULL AS Received,
                CASE WHEN pv.CandidateCaseId IS NOT NULL THEN 'Nowe dane do potwierdzenia' WHEN pv.SourceId IS NOT NULL THEN 'Do weryfikacji – niejednoznaczne dane Vendor' WHEN vc.Id IS NOT NULL THEN 'Powiązano z Vendor – do weryfikacji' ELSE coalesce(CASE q.EffectiveStage WHEN 'DisputePending' THEN 'Do zgłoszenia DISPUTE' WHEN 'DisputeSent' THEN 'DISPUTE zgłoszono' WHEN 'CorrectionReady' THEN 'Gotowe do korekty' WHEN 'CorrectionIssued' THEN 'Korekta wystawiona' WHEN 'PostCorrectionReview' THEN 'Korekta wystawiona – nowe dane do wyjaśnienia' WHEN 'Verified' THEN 'Powiązano z Vendor' WHEN 'Review' THEN 'Do weryfikacji' END,b.WorkStatus) END AS Status,
                b.NeedsReview AS Review,
                (rt.Tracking IS NOT NULL OR EXISTS(SELECT 1 FROM OperationalReceiptLinks rl WHERE rl.CaseId=coalesce(l.ConfirmedCaseId,l.CandidateCaseId))) AS PossibleOverlap,
                l.CandidateCaseId,l.CandidateCount,'' AS Ean,'' AS MaterialCode,'' AS Note,'' AS Condition,
                b.RawJson,b.WarningsJson,b.SearchText||' '||upper(coalesce(json_extract(vc.Evidence,'$.Vret'),'')||' '||coalesce(json_extract(vc.Evidence,'$.Vendor'),'')||' '||coalesce(json_extract(vc.Evidence,'$.LineMatches[0].PO'),'')) AS SearchText,
                pv.SourceId IS NOT NULL AS PendingVendor,pv.CandidateCaseId AS PendingVendorCaseId,vc.Id IS NOT NULL AS VendorConfirmed
            FROM BlgReturnRows b JOIN OperationalActiveBlgCandidates l ON l.BlgRowId=b.Id
            LEFT JOIN receipt_tracking rt ON rt.Tracking=upper(trim(b.Tracking))
            LEFT JOIN OperationalPendingVendorLinks pv ON pv.Source='Excel' AND pv.SourceId=b.Id
            LEFT JOIN OperationalVendorConfirmations vc ON vc.BlgRowId=b.Id
            LEFT JOIN queue q ON q.CaseId=l.ConfirmedCaseId
            UNION ALL
            SELECT 'ARC',p.Id,o.Id,w.Id,NULL,date(w.SavedUtc,'localtime'),w.Tracking,
                coalesce(nullif(json_extract(vc.Evidence,'$.Vret'),''),nullif(w.Vret,''),v.Vret,''),
                CASE WHEN vc.Id IS NOT NULL THEN json_extract(vc.Evidence,'$.Vendor')||' ('||json_extract(vc.Evidence,'$.Market')||')' WHEN v.VendorCode IS NULL THEN '' ELSE v.VendorCode || CASE WHEN v.Market<>'' THEN ' ('||v.Market||')' ELSE '' END END,
                coalesce(json_extract(vc.Evidence,'$.Market'),v.Market,''),coalesce(nullif(p.PurchaseOrder,''),(SELECT json_extract(m.value,'$.PO') FROM json_each(vc.Evidence,'$.LineMatches') m WHERE json_extract(m.value,'$.Id')=p.Id LIMIT 1),''),p.Product,NULL,coalesce(CAST(p.Expected AS TEXT),(SELECT CAST(json_extract(m.value,'$.DeclaredQuantity') AS TEXT) FROM json_each(vc.Evidence,'$.LineMatches') m WHERE json_extract(m.value,'$.Id')=p.Id LIMIT 1)),CAST(p.Received AS TEXT),
                CASE WHEN pv.CandidateCaseId IS NOT NULL THEN 'Nowe dane do potwierdzenia' WHEN pv.SourceId IS NOT NULL THEN 'Do weryfikacji – niejednoznaczne dane Vendor'
                     WHEN o.RegisterId IS NULL THEN 'Oczekuje na Vendor' ELSE coalesce(CASE q.EffectiveStage WHEN 'DisputePending' THEN 'Do zgłoszenia DISPUTE' WHEN 'DisputeSent' THEN 'DISPUTE zgłoszono' WHEN 'CorrectionReady' THEN 'Gotowe do korekty' WHEN 'CorrectionIssued' THEN 'Korekta wystawiona' WHEN 'PostCorrectionReview' THEN 'Korekta wystawiona – nowe dane do wyjaśnienia' WHEN 'Verified' THEN 'Powiązano z Vendor' WHEN 'Review' THEN 'Do weryfikacji' END,w.SourceStatus) END,
                CASE WHEN vc.Id IS NOT NULL THEN CASE WHEN o.Stage='Verified' THEN 0 ELSE 1 END WHEN o.RegisterId IS NULL OR p.Expected IS NULL OR p.Expected<>p.Received OR p.Condition NOT IN ('Kompletny','Nie oceniono') THEN 1 ELSE 0 END,
                (et.Tracking IS NOT NULL OR ec.CaseId IS NOT NULL),
                NULL,0,p.Ean,p.MaterialCode,w.Note,p.Condition,'[]','[]',
                upper(w.Tracking||' '||w.Vret||' '||coalesce(v.Vret,'')||' '||coalesce(v.VendorCode,'')||' '||coalesce(v.Market,'')||' '||p.PurchaseOrder||' '||p.Product||' '||p.Ean||' '||p.MaterialCode||' '||coalesce((SELECT json_extract(m.value,'$.PO') FROM json_each(vc.Evidence,'$.LineMatches') m WHERE json_extract(m.value,'$.Id')=p.Id LIMIT 1),'')),
                pv.SourceId IS NOT NULL,pv.CandidateCaseId,vc.Id IS NOT NULL
            FROM WarehouseReceiptLines p JOIN WarehouseReceipts w ON w.Id=p.ReceiptId
            JOIN OperationalReceiptLinks rl ON rl.ReceiptId=w.Id JOIN OperationalCases o ON o.Id=rl.CaseId
            LEFT JOIN ReturnRegister v ON v.Id=o.RegisterId
            LEFT JOIN excel_tracking et ON et.Tracking=upper(trim(w.Tracking))
            LEFT JOIN excel_cases ec ON ec.CaseId=o.Id
            LEFT JOIN OperationalPendingVendorLinks pv ON pv.Source='ARC' AND pv.SourceId=w.Id
            LEFT JOIN OperationalVendorConfirmations vc ON vc.ReceiptId=w.Id
            LEFT JOIN queue q ON q.CaseId=o.Id
        )
        """;
    internal const string FilterSql="""
        WHERE ($source='' OR Source=$source)
          AND ($year='' OR ($year='unknown' AND EntryDate IS NULL) OR substr(EntryDate,1,4)=$year)
          AND ($pending=0 OR PendingVendorCaseId IS NOT NULL)
          AND ($dispute=0 OR Status IN ('Do zgłoszenia DISPUTE','DISPUTE zgłoszono'))
          AND ($review=0 OR PendingVendor=1 OR Review=1 OR PossibleOverlap=1 OR (CandidateCount>0 AND CaseId IS NULL))
          AND ($q='' OR instr(SearchText,$q)>0)
        """;
    public BlgOperationalPage Read(string? search,string year,bool reviewOnly,string source,int offset,bool pendingOnly=false,bool disputeOnly=false)
    {
        if(offset<0 || source is not ("" or "Excel" or "ARC"))throw new ArgumentOutOfRangeException();
        var state=database.Read();if(!state.IsReady)throw new InvalidOperationException("Baza niedostępna: "+state.Error);
        var cs=new SqliteConnectionStringBuilder(database.GetConnectionString()){Mode=SqliteOpenMode.ReadOnly};
        using var c=new SqliteConnection(cs.ToString());c.Open();using var tx=c.BeginTransaction(deferred:true);
        SqliteCommand Command(string sql){var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;return cmd;}
        var history=new List<BlgImport>();
        using(var cmd=Command("SELECT Id,FileName,ImportedUtc,SheetName,RowCount,ReviewCount FROM BlgReturnImports ORDER BY Id DESC LIMIT 30;"))
        using(var r=cmd.ExecuteReader())while(r.Read())history.Add(new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt32(4),r.GetInt32(5)));
        var active=history.FirstOrDefault();
        long receipts;using(var cmd=Command("SELECT count(*) FROM WarehouseReceiptLines;"))receipts=Convert.ToInt64(cmd.ExecuteScalar());
        void Bind(SqliteCommand cmd){cmd.Parameters.AddWithValue("$pending",pendingOnly?1:0);cmd.Parameters.AddWithValue("$dispute",disputeOnly?1:0);cmd.Parameters.AddWithValue("$source",source);cmd.Parameters.AddWithValue("$year",year);cmd.Parameters.AddWithValue("$review",reviewOnly?1:0);cmd.Parameters.AddWithValue("$q",(search??"").Trim().ToUpperInvariant());}
        long count;using(var cmd=Command(ProjectionSql+" SELECT count(*) FROM entries "+FilterSql)){Bind(cmd);count=Convert.ToInt64(cmd.ExecuteScalar());}
        var rows=new List<BlgOperationalRow>();
        using(var cmd=Command(ProjectionSql+" SELECT * FROM entries "+FilterSql+" ORDER BY EntryDate DESC, Source, Id DESC LIMIT $size OFFSET $offset;"))
        {Bind(cmd);cmd.Parameters.AddWithValue("$size",PageSize);cmd.Parameters.AddWithValue("$offset",offset);
            using var r=cmd.ExecuteReader();while(r.Read()){
                string? NullableText(int i)=>r.IsDBNull(i)?null:r.GetString(i);
                long? NullableLong(int i)=>r.IsDBNull(i)?null:r.GetInt64(i);
                rows.Add(new(r.GetString(0),r.GetInt64(1),NullableLong(2),NullableLong(3),NullableLong(4),NullableText(5),
                    r.GetString(6),r.GetString(7),r.GetString(8),r.GetString(9),r.GetString(10),r.GetString(11),NullableText(12),NullableText(13),NullableText(14),
                    r.GetString(15),r.GetInt64(16)!=0,r.GetInt64(17)!=0,NullableLong(18),r.GetInt64(19),r.GetString(20),r.GetString(21),r.GetString(22),r.GetString(23),r.GetString(24),r.GetString(25),r.GetInt64(27)!=0,NullableLong(28),r.GetInt64(29)!=0));
            }
        }
        long pending;using(var cmd=Command("SELECT count(*) FROM OperationalPendingVendorLinks WHERE CandidateCaseId IS NOT NULL;"))pending=Convert.ToInt64(cmd.ExecuteScalar());
        long disputes;using(var cmd=Command("SELECT count(*) FROM OperationalDisputes WHERE Status='Pending';"))disputes=Convert.ToInt64(cmd.ExecuteScalar());
        tx.Commit();return new(active,history,active?.Rows??0,receipts,count,rows,pending,disputes);
    }
    public static IReadOnlyDictionary<string,string> Fields(BlgOperationalRow row)
    {
        var values=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if(row.Source=="Excel"){
            using var doc=JsonDocument.Parse(row.RawJson);
            foreach(var cell in doc.RootElement.EnumerateArray())if(cell.TryGetProperty("Header",out var h)&&cell.TryGetProperty("Value",out var v)&&h.ValueKind==JsonValueKind.String)
                values[h.GetString()!]=v.ValueKind==JsonValueKind.Null?"":v.ToString();
        }else{
            values["Data"]=row.Date??"";values["Nr zwrotu/lp"]=row.Tracking;values["Nr Vret"]=row.Vret;values["Vendor konto"]=row.Vendor;
            values["PO"]=row.PO;values["Produkt"]=row.Product;values["Ilość szt"]=row.Received??"";values["Status"]=row.Status;values["Uwagi"]=row.Note;
        }
        return values;
    }
    public static IReadOnlyList<string> Warnings(BlgOperationalRow row)
    {
        var result=new List<string>();
        if(row.Source=="Excel")result.AddRange(JsonSerializer.Deserialize<string[]>(row.WarningsJson)??[]);
        else{
            if(row.Vendor.Length==0)result.Add("Brak potwierdzonego profilu Vendor.");
            if(row.Condition is not ("Kompletny" or "Nie oceniono"))result.Add("Stan produktu: "+row.Condition+".");
            if(row.DeclaredForLine is null)result.Add("Brak pewnej deklaracji dla tej pozycji listu.");
            else if(row.DeclaredForLine!=row.Received)result.Add("Różnica w zapisanym przyjęciu; może to być dostawa częściowa.");
        }
        if(row.PossibleOverlap)result.Add("Możliwy wspólny list lub profil w Excelu i ARC. Nie sumuj ilości bez uzgodnienia.");
        if(row.CaseId is null && row.CandidateCount>0)result.Add(row.CandidateCaseId is not null?"Kandydat do powiązania z profilem Vendor – wymaga potwierdzenia.":"Niejednoznaczne powiązanie lub rynek do sprawdzenia.");
        return result;
    }
}
