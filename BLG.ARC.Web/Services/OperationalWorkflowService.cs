using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace BLG.ARC.Web.Services;

public sealed record WorkflowRow(long CaseId,long? RegisterId,long? SnapshotId,string Vret,string ReturnId,string Vendor,string Market,string? Summary,string? Items,string QuantityStatus,string SourceStatus,long ReceiptCount,long? Received,long ExcelCount,long CandidateReceipts,string Tracking,string Products,string Date,string Stage,string? TransferredUtc,string SearchText);
public sealed record WorkflowList(string? SyncUtc,bool Fresh,IReadOnlyList<WorkflowRow> Rows);
public sealed partial class OperationalWorkflowService(ArcDatabaseService database)
{
    public static readonly string[] Markets=["DE","FR","BE","SE","NL","PL","UK","ES","IT"];
    public static string Label(string stage)=>stage switch{"NewVendor"=>"Nowy w Vendor","WaitingReceipt"=>"Oczekuje na przyjęcie","WaitingVendor"=>"Oczekuje na Vendor","ConfirmVendor"=>"Nowe dane do potwierdzenia","Verified"=>"Powiązano z Vendor","DisputePending"=>"Do zgłoszenia DISPUTE","DisputeSent"=>"DISPUTE zgłoszono","CorrectionReady"=>"Gotowe do korekty","CorrectionIssued"=>"Korekta wystawiona","PostCorrectionReview"=>"Korekta wystawiona – nowe dane do wyjaśnienia","CandidateShadow"=>"Kandydat do powiązania",_=>"Do weryfikacji"};
    public static string Tone(string stage)=>stage switch{"NewVendor" or "ConfirmVendor"=>"arc-tone-new","WaitingVendor"=>"arc-tone-missing","WaitingReceipt"=>"arc-tone-waiting","Verified" or "CorrectionReady" or "CorrectionIssued"=>"arc-tone-ready",_=>"arc-tone-dispute"};
    private static string Now()=>DateTimeOffset.UtcNow.ToString("O",CultureInfo.InvariantCulture);
    private static string Key(string? v)=>(v??"").Trim().ToUpperInvariant();
    private static decimal? Quantity(string? v)=>decimal.TryParse(v,NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var d)&&d>=0&&d==decimal.Truncate(d)?d:null;
    private SqliteConnection Open(bool readOnly=false){var status=database.Read();if(!status.IsReady)throw new InvalidOperationException("Baza niedostępna: "+status.Error);var cs=new SqliteConnectionStringBuilder(database.GetConnectionString());if(readOnly)cs.Mode=SqliteOpenMode.ReadOnly;var c=new SqliteConnection(cs.ToString());try{c.Open();return c;}catch{c.Dispose();throw;}}
    private static SqliteCommand Cmd(SqliteConnection c,SqliteTransaction tx,string sql,params (string Name,object? Value)[] ps){var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;foreach(var p in ps)cmd.Parameters.AddWithValue(p.Name,p.Value??DBNull.Value);return cmd;}
    private static long Count(SqliteConnection c,SqliteTransaction tx,string sql,params (string Name,object? Value)[] ps){using var cmd=Cmd(c,tx,sql,ps);return Convert.ToInt64(cmd.ExecuteScalar());}
    private static bool Fresh(SqliteConnection c,SqliteTransaction tx)=>Count(c,tx,"SELECT IsFresh FROM OperationalWorkflowFresh;")!=0;
    private static IReadOnlyList<WorkflowRow> Rows(SqliteConnection c,SqliteTransaction tx,long? id=null){
        using var cmd=Cmd(c,tx,"""
            SELECT CaseId,RegisterId,SnapshotId,Vret,ReturnId,VendorCode,Market,Declared,Items,QuantityStatus,SourceStatus,ReceiptCount,Received,ExcelCount,CandidateReceipts,Tracking,Products,EntryDate,EffectiveStage,TransferredUtc,SearchText FROM OperationalQueue WHERE ($id IS NULL OR CaseId=$id) ORDER BY CaseId DESC;
            """,("$id",id));using var r=cmd.ExecuteReader();var rows=new List<WorkflowRow>();while(r.Read()){
            string? T(int i)=>r.IsDBNull(i)?null:r.GetString(i);long? N(int i)=>r.IsDBNull(i)?null:r.GetInt64(i);
            rows.Add(new(r.GetInt64(0),N(1),N(2),T(3)??"",T(4)??"",T(5)??"",T(6)??"",T(7),T(8),T(9)??"",T(10)??"",r.GetInt64(11),N(12),r.GetInt64(13),r.GetInt64(14),T(15)??"",T(16)??"",T(17)??"",T(18)??"Review",T(19),T(20)??""));
        }return rows;
    }
    public WorkflowList Read(){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);using var cmd=Cmd(c,tx,"SELECT SavedUtc FROM RegisterSyncRuns ORDER BY Id DESC LIMIT 1;");var sync=cmd.ExecuteScalar() as string;var rows=Rows(c,tx);var fresh=Fresh(c,tx);tx.Commit();return new(sync,fresh,rows);}
    public static bool Matches(WorkflowRow r,string? search,string? market)=> (string.IsNullOrEmpty(market)||r.Market==market||(market=="unknown"&&!Markets.Contains(r.Market)))&&Key(string.Join(" ",r.CaseId,r.Vret,r.ReturnId,r.Vendor,r.Market,r.Tracking,r.Products,r.SearchText)).Contains(Key(search),StringComparison.Ordinal);
    private static WorkflowRow Row(SqliteConnection c,SqliteTransaction tx,long id)=>Rows(c,tx,id).SingleOrDefault()??throw new InvalidOperationException("Sprawa nie istnieje lub została połączona.");
    private static VendorProfile Profile(SqliteConnection c,SqliteTransaction tx,long snapshot){using var cmd=Cmd(c,tx,"SELECT ProfileJson FROM RegisterSnapshots WHERE Id=$id;",("$id",snapshot));return JsonSerializer.Deserialize<VendorProfile>((string?)cmd.ExecuteScalar()??throw new InvalidOperationException("Brak migawki."))??throw new InvalidDataException("Nieprawidłowy profil.");}
    public VendorProfile ReadProfile(long id){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);var row=Row(c,tx,id);var p=Profile(c,tx,row.SnapshotId??throw new InvalidOperationException("Brak profilu."));tx.Commit();return p;}
    private static void Event(SqliteConnection c,SqliteTransaction tx,long id,string type,string detail){using var cmd=Cmd(c,tx,"INSERT INTO OperationalCaseEvents(CaseId,RecordedUtc,EventType,Detail) VALUES($id,$now,$type,$detail);",("$id",id),("$now",Now()),("$type",type),("$detail",detail));cmd.ExecuteNonQuery();}
    private static void SetStage(SqliteConnection c,SqliteTransaction tx,long id,string stage){using var cmd=Cmd(c,tx,"UPDATE OperationalCases SET Stage=$stage,Revision=Revision+1 WHERE Id=$id;",("$id",id),("$stage",stage));if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Brak sprawy.");}
    public void Transfer(long id,long snapshot){using var c=Open();using var tx=c.BeginTransaction();var row=Row(c,tx,id);if(!Fresh(c,tx)||row.Stage!="NewVendor"||row.SnapshotId!=snapshot)throw new InvalidOperationException("Dane zmieniły się lub wymagają synchronizacji. Odśwież kolejkę.");using(var cmd=Cmd(c,tx,"INSERT INTO OperationalVendorTransfers(CaseId,SnapshotId,AddedUtc) VALUES($id,$s,$now);",("$id",id),("$s",snapshot),("$now",Now())))cmd.ExecuteNonQuery();SetStage(c,tx,id,"WaitingReceipt");Event(c,tx,id,"VendorTransferred",JsonSerializer.Serialize(row));tx.Commit();}
    public static IReadOnlyList<VendorProfileRow> SelectedItems(VendorProfile p)=>p.Items.SingleOrDefault(f=>f.ImportId==p.Quantity?.CandidateImportId)?.Rows??[];
}
