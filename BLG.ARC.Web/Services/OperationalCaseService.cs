using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record OperationalCaseRow(long Id,long? RegisterId,long? OriginReceiptId,string Vret,string Vendor,string Market,
    string? Declared,string? Items,long Receipts,long? Received,string Tracking,string Stage);
public sealed record OperationalCasePage(long Cases,long VendorCases,long ReceiptOnlyCases,long Receipts,long LinkedReceipts,
    long ActiveExcelRows,long ExcelCandidates,long ExcelConfirmed,long ExcelReview,long ExcelWithoutCandidate,
    long Filtered,IReadOnlyList<OperationalCaseRow> Rows);

// ARC-017: read-only diagnostic projection. Operational status transitions come in later stages.
public sealed class OperationalCaseService(ArcDatabaseService database)
{
    public const int PageSize=50;
    public OperationalCasePage Read(string? search,string kind,int offset)
    {
        if(kind is not ("all" or "vendor" or "receipt") || offset<0)throw new ArgumentOutOfRangeException();
        var state=database.Read();if(!state.IsReady)throw new InvalidOperationException("Baza niedostępna: "+state.Error);
        var builder=new SqliteConnectionStringBuilder(database.GetConnectionString()){Mode=SqliteOpenMode.ReadOnly};
        using var c=new SqliteConnection(builder.ToString());c.Open();using var tx=c.BeginTransaction(deferred:true);
        SqliteCommand Command(string sql)
        {
            var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;return cmd;
        }
        long Count(string sql){using var cmd=Command(sql);return Convert.ToInt64(cmd.ExecuteScalar());}
        var cases=Count("SELECT count(*) FROM OperationalCases WHERE SupersededByCaseId IS NULL;");
        var vendor=Count("SELECT count(*) FROM OperationalCases WHERE RegisterId IS NOT NULL;");
        var receipts=Count("SELECT count(*) FROM WarehouseReceipts;");
        var linked=Count("SELECT count(*) FROM OperationalReceiptLinks;");
        long excel=0,candidates=0,confirmed=0,review=0,missing=0;
        using(var cmd=Command("""
            SELECT count(*),coalesce(sum(CASE WHEN ConfirmedCaseId IS NULL AND CandidateCaseId IS NOT NULL THEN 1 ELSE 0 END),0),
                coalesce(sum(CASE WHEN ConfirmedCaseId IS NOT NULL THEN 1 ELSE 0 END),0),
                coalesce(sum(CASE WHEN ConfirmedCaseId IS NULL AND CandidateCaseId IS NULL AND CandidateCount>0 THEN 1 ELSE 0 END),0),
                coalesce(sum(CASE WHEN ConfirmedCaseId IS NULL AND CandidateCount=0 THEN 1 ELSE 0 END),0)
            FROM OperationalActiveBlgCandidates;
            """))using(var r=cmd.ExecuteReader())if(r.Read()){excel=r.GetInt64(0);candidates=r.GetInt64(1);confirmed=r.GetInt64(2);review=r.GetInt64(3);missing=r.GetInt64(4);}
        const string fromSql="""
            FROM OperationalCases o LEFT JOIN ReturnRegister v ON v.Id=o.RegisterId
            LEFT JOIN WarehouseReceipts origin ON origin.Id=o.OriginReceiptId
            WHERE o.SupersededByCaseId IS NULL AND ($kind='all' OR ($kind='vendor' AND o.RegisterId IS NOT NULL) OR ($kind='receipt' AND o.OriginReceiptId IS NOT NULL))
              AND ($q='' OR instr(upper(coalesce(v.SearchText,'')),$q)>0 OR instr(upper(coalesce(origin.Vret,'')),$q)>0
                OR instr(CAST(o.Id AS TEXT),$q)>0 OR EXISTS(
                    SELECT 1 FROM OperationalReceiptLinks l JOIN WarehouseReceipts w ON w.Id=l.ReceiptId
                    LEFT JOIN WarehouseReceiptLines p ON p.ReceiptId=w.Id WHERE l.CaseId=o.Id AND
                    (instr(upper(w.Tracking),$q)>0 OR instr(upper(coalesce(p.Product,'')),$q)>0 OR instr(upper(coalesce(p.Ean,'')),$q)>0 OR instr(upper(coalesce(p.MaterialCode,'')),$q)>0 OR instr(upper(coalesce(p.PurchaseOrder,'')),$q)>0)))
            """;
        var q=(search??"").Trim().ToUpperInvariant();
        void Bind(SqliteCommand cmd){cmd.Parameters.AddWithValue("$q",q);cmd.Parameters.AddWithValue("$kind",kind);}
        long filtered;using(var cmd=Command("SELECT count(*) "+fromSql)){Bind(cmd);filtered=Convert.ToInt64(cmd.ExecuteScalar());}
        var rows=new List<OperationalCaseRow>();
        using(var cmd=Command("""
            SELECT o.Id,o.RegisterId,o.OriginReceiptId,coalesce(v.Vret,origin.Vret,''),coalesce(v.VendorCode,''),coalesce(v.Market,''),
                v.Declared,v.Items,
                (SELECT count(*) FROM OperationalReceiptLinks l WHERE l.CaseId=o.Id),
                (SELECT sum(p.Received) FROM OperationalReceiptLinks l JOIN WarehouseReceiptLines p ON p.ReceiptId=l.ReceiptId WHERE l.CaseId=o.Id),
                coalesce((SELECT w.Tracking FROM OperationalReceiptLinks l JOIN WarehouseReceipts w ON w.Id=l.ReceiptId WHERE l.CaseId=o.Id ORDER BY w.Id DESC LIMIT 1),''),coalesce((SELECT q.EffectiveStage FROM OperationalQueue q WHERE q.CaseId=o.Id),o.Stage)
            """+" "+fromSql+" ORDER BY o.Id DESC LIMIT $size OFFSET $offset;"))
        {
            Bind(cmd);cmd.Parameters.AddWithValue("$size",PageSize);cmd.Parameters.AddWithValue("$offset",offset);
            using var r=cmd.ExecuteReader();while(r.Read())rows.Add(new(r.GetInt64(0),r.IsDBNull(1)?null:r.GetInt64(1),r.IsDBNull(2)?null:r.GetInt64(2),r.GetString(3),r.GetString(4),r.GetString(5),r.IsDBNull(6)?null:r.GetString(6),r.IsDBNull(7)?null:r.GetString(7),r.GetInt64(8),r.IsDBNull(9)?null:r.GetInt64(9),r.GetString(10),r.GetString(11)));
        }
        tx.Commit();return new(cases,vendor,cases-vendor,receipts,linked,excel,candidates,confirmed,review,missing,filtered,rows);
    }
}
