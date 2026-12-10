using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace BLG.ARC.Web.Services;
public sealed record WorkflowLookup(string Tracking,long ExcelRows,IReadOnlyList<WorkflowRow> Cases);
public sealed partial class OperationalWorkflowService
{
    public WorkflowLookup LookupTracking(string input){var tracking=Key(input);if(tracking.Length==0||tracking.Length>250)throw new ArgumentException("Wprowadź pełny numer listu (do 250 znaków).");using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);var ids=new HashSet<long>();using(var cmd=Cmd(c,tx,"""
        SELECT CaseId FROM OperationalProfileTracks WHERE Tracking=$t
        UNION SELECT l.CaseId FROM OperationalReceiptLinks l JOIN WarehouseReceipts w ON w.Id=l.ReceiptId WHERE upper(trim(w.Tracking))=$t
        UNION SELECT l.CaseId FROM OperationalBlgLinks l JOIN BlgReturnRows b ON b.Id=l.BlgRowId WHERE b.ImportId=(SELECT max(Id) FROM BlgReturnImports) AND upper(trim(b.Tracking))=$t
        UNION SELECT CandidateCaseId FROM OperationalActiveBlgCandidates WHERE CandidateCaseId IS NOT NULL AND upper(trim(Tracking))=$t;
        """,("$t",tracking)))using(var r=cmd.ExecuteReader())while(r.Read())ids.Add(r.GetInt64(0));var rows=Rows(c,tx).Where(r=>ids.Contains(r.CaseId)).ToArray();var excel=Count(c,tx,"SELECT count(*) FROM BlgReturnRows WHERE ImportId=(SELECT max(Id) FROM BlgReturnImports) AND upper(trim(Tracking))=$t;",("$t",tracking));tx.Commit();return new(tracking,excel,rows);}
    public void Verify(WorkflowAssessment shown,bool identities,bool products,bool quantities){if(!identities||!products||!quantities)throw new ArgumentException("Potwierdź wszystkie trzy warunki.");using var c=Open();using var tx=c.BeginTransaction();var a=Recheck(c,tx,shown);if(!a.CanVerify||a.Row.Stage=="CorrectionIssued")throw new InvalidOperationException("Sprawa nie jest gotowa do zatwierdzenia. Sprawdź blokady.");var evidence=JsonSerializer.Serialize(a);using(var cmd=Cmd(c,tx,"""
        INSERT INTO OperationalVerifications(CaseId,SnapshotId,VerifiedUtc,Fingerprint,LastReceipt,ExcelImportId,Evidence) VALUES($id,$s,$now,$f,$r,$e,$detail)
        ON CONFLICT(CaseId) DO UPDATE SET SnapshotId=excluded.SnapshotId,VerifiedUtc=excluded.VerifiedUtc,Fingerprint=excluded.Fingerprint,LastReceipt=excluded.LastReceipt,ExcelImportId=excluded.ExcelImportId,Evidence=excluded.Evidence;
        """,("$id",a.Row.CaseId),("$s",a.Row.SnapshotId),("$now",Now()),("$f",a.Fingerprint),("$r",a.LastReceipt),("$e",a.ExcelImportId),("$detail",evidence)))cmd.ExecuteNonQuery();
        using(var cmd=Cmd(c,tx,"""
            INSERT INTO OperationalCorrections(CaseId,SnapshotId,Market,VendorCode,Fingerprint,LastReceipt,ExcelImportId,PreparedUtc,Evidence)
            VALUES($id,$s,$m,$v,$f,$r,$e,$now,$detail)
            ON CONFLICT(CaseId) DO UPDATE SET SnapshotId=excluded.SnapshotId,Market=excluded.Market,VendorCode=excluded.VendorCode,Fingerprint=excluded.Fingerprint,LastReceipt=excluded.LastReceipt,ExcelImportId=excluded.ExcelImportId,PreparedUtc=excluded.PreparedUtc,Evidence=excluded.Evidence WHERE OperationalCorrections.Number IS NULL;
            """,("$id",a.Row.CaseId),("$s",a.Row.SnapshotId),("$m",a.Row.Market),("$v",a.Row.Vendor),("$f",a.Fingerprint),("$r",a.LastReceipt),("$e",a.ExcelImportId),("$now",Now()),("$detail",evidence)))if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Korekta jest już wystawiona.");
        SetStage(c,tx,a.Row.CaseId,"CorrectionReady");Event(c,tx,a.Row.CaseId,"SoftlabVerified",evidence);Event(c,tx,a.Row.CaseId,"CorrectionPrepared",evidence);tx.Commit();}
}
