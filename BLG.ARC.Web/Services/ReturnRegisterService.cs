using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record RegisterSync(long Id,string SourceCheckedAt,string SavedUtc,int Imports,int Pending,int Unassigned,
    int Profiles,int New,int Changed,int Unchanged,IReadOnlyList<string> Issues);
public sealed record RegisterEntry(long Id,string VendorCode,string ReturnId,string Vret,string Market,string SourceStatus,
    string QuantityStatus,string? Declared,string? Items,int TrackingCount,string WorkStatus,long WorkRevision,
    string SourceChangedUtc,long LastSeenSyncId,long ReceivedQuantity);
public sealed record RegisterList(RegisterSync? LastSync,int Total,int Filtered,IReadOnlyList<RegisterEntry> Entries);
public sealed record RegisterVersion(long Id,long SyncId,string SavedUtc);
public sealed record RegisterEvent(string SavedUtc,string OldStatus,string NewStatus,string? Note,long Revision);
public sealed record RegisterDetail(RegisterEntry Entry,VendorProfile Profile,IReadOnlyList<RegisterVersion> Versions,
    IReadOnlyList<RegisterEvent> Events);

// Local prototype: separate immutable source observations from mutable operational state.
public sealed class ReturnRegisterService(ArcDatabaseService database, VendorProfileService profiles)
{
    public static IReadOnlyList<string> WorkStatuses { get; } = Array.AsReadOnly(new[]{"Nowy","W obsłudze","Do wyjaśnienia","Wstrzymany","Zakończony administracyjnie"});
    private readonly object gate=new();
    private const string Columns="Id,VendorCode,ReturnId,Vret,Market,SourceStatus,QuantityStatus,Declared,Items,TrackingCount,WorkStatus,WorkRevision,SourceChangedUtc,LastSeenSyncId,(SELECT coalesce(sum(l.Received),0) FROM OperationalReceiptVendor w JOIN WarehouseReceiptLines l ON l.ReceiptId=w.Id WHERE w.RegisterId=ReturnRegister.Id)";
    private static string Now()=>DateTimeOffset.UtcNow.ToString("O",CultureInfo.InvariantCulture);
    private static string? Number(decimal? n)=>n?.ToString("G29",CultureInfo.InvariantCulture);
    private static string? NullableText(SqliteDataReader r,int i)=>r.IsDBNull(i)?null:r.GetString(i);
    private SqliteConnection Open()
    {
        var state=database.Read();
        if(!state.IsReady)throw new InvalidOperationException($"Baza niedostępna: {state.Error}");
        var c=new SqliteConnection(database.GetConnectionString());
        try{c.Open();return c;}catch{c.Dispose();throw;}
    }
    private static SqliteCommand Command(SqliteConnection c,SqliteTransaction tx,string sql,params (string Name,object? Value)[] parameters)
    {
        var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;
        foreach(var p in parameters)cmd.Parameters.AddWithValue(p.Name,p.Value??DBNull.Value);
        return cmd;
    }
    private static long LastId(SqliteConnection c,SqliteTransaction tx)
    {using var cmd=Command(c,tx,"SELECT last_insert_rowid();");return Convert.ToInt64(cmd.ExecuteScalar());}
    private static string SearchText(VendorProfile p)=>string.Join("\n",new[]{p.ReturnId,p.Vret,p.Market,p.VendorCode}
        .Concat(p.Tracking.SelectMany(t=>new[]{t.TrackingId,t.ShipmentId}))
        .Concat(p.Items.SelectMany(s=>s.Rows).SelectMany(r=>new[]{r.Get("PurchaseOrder"),r.Get("EAN"),r.Get("ASIN"),r.Get("TrackingNumber"),r.Get("Product")}))
        .Distinct(StringComparer.OrdinalIgnoreCase)).ToUpperInvariant();
    private static string Hash(string json)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    public RegisterSync Synchronize()
    {
        lock(gate)
        {
            // Analyze uses one consistent read transaction. Importers may add observations afterwards;
            // the stored timestamp describes this scan, not an Amazon report date.
            var report=profiles.Analyze();
            using var c=Open();using var tx=c.BeginTransaction();
            var now=Now();var checkedAt=report.CheckedAt.ToString("O",CultureInfo.InvariantCulture);
            using(var cmd=Command(c,tx,"""
                INSERT INTO RegisterSyncRuns(SourceCheckedAt,SavedUtc,ImportCount,PendingImports,UnassignedRows,ProfileCount,NewCount,ChangedCount,UnchangedCount,IssuesJson)
                VALUES($checked,$now,$imports,$pending,$unassigned,0,0,0,0,$issues);
                """,("$checked",checkedAt),("$now",now),("$imports",report.Imports),("$pending",report.PendingImports),
                ("$unassigned",report.UnassignedRows),("$issues",JsonSerializer.Serialize(report.Issues))))cmd.ExecuteNonQuery();
            var sync=LastId(c,tx);int added=0,changed=0,same=0;
            foreach(var p in report.Profiles)
            {
                var json=JsonSerializer.Serialize(p);var hash=Hash(json);var search=SearchText(p);
                long id=0;string? previous=null;
                using(var cmd=Command(c,tx,"SELECT Id,SourceHash FROM ReturnRegister WHERE VendorCode=$vendor AND ReturnId=$ret;",("$vendor",p.VendorCode),("$ret",p.ReturnId)))
                using(var r=cmd.ExecuteReader())if(r.Read()){id=r.GetInt64(0);previous=r.GetString(1);}
                if(id!=0&&previous==hash)
                {
                    using var cmd=Command(c,tx,"UPDATE ReturnRegister SET LastSeenSyncId=$sync WHERE Id=$id;",("$sync",sync),("$id",id));cmd.ExecuteNonQuery();same++;continue;
                }
                var parameters=new (string,object?)[]{("$vendor",p.VendorCode),("$ret",p.ReturnId),("$vret",p.Vret),("$market",p.Market),
                    ("$source",p.Status),("$quantity",p.Quantity?.Status??"Brak danych"),("$declared",Number(p.Quantity?.Declared)),("$items",Number(p.Quantity?.Items)),
                    ("$tracking",p.Tracking.Count(t=>t.ShipmentId.Length>0&&t.TrackingId.Length>0)),("$search",search),("$hash",hash),("$now",now),("$sync",sync)};
                if(id==0)
                {
                    using var cmd=Command(c,tx,"""
                        INSERT INTO ReturnRegister(VendorCode,ReturnId,Vret,Market,SourceStatus,QuantityStatus,Declared,Items,TrackingCount,SearchText,SourceHash,CreatedUtc,SourceChangedUtc,LastSeenSyncId)
                        VALUES($vendor,$ret,$vret,$market,$source,$quantity,$declared,$items,$tracking,$search,$hash,$now,$now,$sync);
                        """,parameters);cmd.ExecuteNonQuery();id=LastId(c,tx);added++;
                }
                else
                {
                    // Never write WorkStatus or WorkRevision during a source refresh.
                    using var cmd=Command(c,tx,"""
                        UPDATE ReturnRegister SET Vret=$vret,Market=$market,SourceStatus=$source,QuantityStatus=$quantity,
                        Declared=$declared,Items=$items,TrackingCount=$tracking,SearchText=$search,SourceHash=$hash,SourceChangedUtc=$now,LastSeenSyncId=$sync
                        WHERE VendorCode=$vendor AND ReturnId=$ret;
                        """,parameters);cmd.ExecuteNonQuery();changed++;
                }
                using(var cmd=Command(c,tx,"INSERT INTO RegisterSnapshots(RegisterId,SyncId,SourceHash,SavedUtc,ProfileJson) VALUES($id,$sync,$hash,$now,$json);",
                    ("$id",id),("$sync",sync),("$hash",hash),("$now",now),("$json",json)))cmd.ExecuteNonQuery();
            }
            using(var cmd=Command(c,tx,"UPDATE RegisterSyncRuns SET ProfileCount=$count,NewCount=$new,ChangedCount=$changed,UnchangedCount=$same WHERE Id=$id;",
                ("$count",report.Profiles.Count),("$new",added),("$changed",changed),("$same",same),("$id",sync)))cmd.ExecuteNonQuery();
            tx.Commit();return new(sync,checkedAt,now,report.Imports,report.PendingImports,report.UnassignedRows,report.Profiles.Count,added,changed,same,report.Issues);
        }
    }

    public RegisterList Read(string search,string status,int offset,int size=50)
    {
        if(status!="Wszystkie"&&!WorkStatuses.Contains(status))throw new ArgumentException("Nieznany status.");
        offset=Math.Max(0,offset);size=Math.Clamp(size,1,100);
        using var c=Open();using var tx=c.BeginTransaction(deferred:true);
        RegisterSync? last=null;
        using(var cmd=Command(c,tx,"SELECT Id,SourceCheckedAt,SavedUtc,ImportCount,PendingImports,UnassignedRows,ProfileCount,NewCount,ChangedCount,UnchangedCount,IssuesJson FROM RegisterSyncRuns ORDER BY Id DESC LIMIT 1;"))
        using(var r=cmd.ExecuteReader())if(r.Read())last=new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetInt32(3),r.GetInt32(4),r.GetInt32(5),r.GetInt32(6),r.GetInt32(7),r.GetInt32(8),r.GetInt32(9),JsonSerializer.Deserialize<string[]>(r.GetString(10))??[]);
        int total,filtered;
        using(var cmd=Command(c,tx,"SELECT count(*) FROM ReturnRegister;"))total=Convert.ToInt32(cmd.ExecuteScalar());
        const string where=" WHERE ($status='Wszystkie' OR WorkStatus=$status) AND ($q='' OR instr(SearchText,$q)>0 OR EXISTS(SELECT 1 FROM OperationalReceiptVendor w WHERE w.RegisterId=ReturnRegister.Id AND instr(upper(w.Tracking),$q)>0)) ";
        var q=(search??"").Trim().ToUpperInvariant();
        using(var cmd=Command(c,tx,"SELECT count(*) FROM ReturnRegister"+where,("$status",status),("$q",q)))filtered=Convert.ToInt32(cmd.ExecuteScalar());
        var rows=new List<RegisterEntry>();
        using(var cmd=Command(c,tx,"SELECT "+Columns+" FROM ReturnRegister"+where+" ORDER BY Id DESC LIMIT $size OFFSET $offset;",("$status",status),("$q",q),("$size",size),("$offset",offset)))
        using(var r=cmd.ExecuteReader())while(r.Read())rows.Add(Entry(r));
        tx.Commit();return new(last,total,filtered,rows);
    }
    private static RegisterEntry Entry(SqliteDataReader r)=>new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),NullableText(r,7),NullableText(r,8),r.GetInt32(9),r.GetString(10),r.GetInt64(11),r.GetString(12),r.GetInt64(13),r.GetInt64(14));
    public RegisterDetail Detail(long id)
    {
        using var c=Open();using var tx=c.BeginTransaction(deferred:true);
        RegisterEntry entry;
        using(var cmd=Command(c,tx,"SELECT "+Columns+" FROM ReturnRegister WHERE Id=$id;",("$id",id)))
        using(var r=cmd.ExecuteReader()){if(!r.Read())throw new InvalidOperationException("Nie znaleziono zwrotu.");entry=Entry(r);}
        var versions=new List<RegisterVersion>();
        using(var cmd=Command(c,tx,"SELECT Id,SyncId,SavedUtc FROM RegisterSnapshots WHERE RegisterId=$id ORDER BY Id DESC LIMIT 30;",("$id",id)))
        using(var r=cmd.ExecuteReader())while(r.Read())versions.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetString(2)));
        if(versions.Count==0)throw new InvalidDataException("Brak migawki źródłowej.");
        var profile=LoadProfile(c,tx,id,versions[0].Id);
        var events=new List<RegisterEvent>();
        using(var cmd=Command(c,tx,"SELECT SavedUtc,OldStatus,NewStatus,Note,Revision FROM RegisterWorkEvents WHERE RegisterId=$id ORDER BY Revision DESC LIMIT 100;",("$id",id)))
        using(var r=cmd.ExecuteReader())while(r.Read())events.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),NullableText(r,3),r.GetInt64(4)));
        tx.Commit();return new(entry,profile,versions,events);
    }
    private static VendorProfile LoadProfile(SqliteConnection c,SqliteTransaction tx,long id,long version)
    {
        using var cmd=Command(c,tx,"SELECT ProfileJson FROM RegisterSnapshots WHERE RegisterId=$id AND Id=$version;",("$id",id),("$version",version));
        return JsonSerializer.Deserialize<VendorProfile>(cmd.ExecuteScalar() as string??throw new InvalidOperationException("Nie znaleziono wersji."))??throw new InvalidDataException("Pusta migawka.");
    }
    public VendorProfile ReadVersion(long id,long version)
    {using var c=Open();using var tx=c.BeginTransaction(deferred:true);var p=LoadProfile(c,tx,id,version);tx.Commit();return p;}
    public void SaveWork(long id,long expectedRevision,string status,string? note)
    {
        if(!WorkStatuses.Contains(status))throw new ArgumentException("Nieznany status.");
        note=note?.Trim();if(note?.Length>4000)throw new ArgumentException("Uwaga może mieć najwyżej 4000 znaków.");
        lock(gate)
        {
            using var c=Open();using var tx=c.BeginTransaction();string old;long revision;
            using(var cmd=Command(c,tx,"SELECT WorkStatus,WorkRevision FROM ReturnRegister WHERE Id=$id;",("$id",id)))
            using(var r=cmd.ExecuteReader()){if(!r.Read())throw new InvalidOperationException("Nie znaleziono zwrotu.");old=r.GetString(0);revision=r.GetInt64(1);}
            if(revision!=expectedRevision)throw new InvalidOperationException("Status zmienił się w innym widoku. Otwórz zwrot ponownie przed zapisem.");
            if(old==status&&string.IsNullOrEmpty(note)){tx.Commit();return;}
            using(var cmd=Command(c,tx,"UPDATE ReturnRegister SET WorkStatus=$status,WorkRevision=WorkRevision+1 WHERE Id=$id AND WorkRevision=$rev;",("$status",status),("$id",id),("$rev",revision)))
                if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Konflikt zapisu. Otwórz zwrot ponownie.");
            using(var cmd=Command(c,tx,"INSERT INTO RegisterWorkEvents(RegisterId,SavedUtc,OldStatus,NewStatus,Note,Revision) VALUES($id,$now,$old,$new,$note,$rev);",
                ("$id",id),("$now",Now()),("$old",old),("$new",status),("$note",string.IsNullOrEmpty(note)?null:note),("$rev",revision+1)))cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }
}
