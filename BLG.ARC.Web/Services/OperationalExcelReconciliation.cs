using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace BLG.ARC.Web.Services;
public sealed partial class OperationalWorkflowService
{
    public void ReconcileExcel(WorkflowAssessment shown,bool confirmed){if(!confirmed)throw new ArgumentException("Potwierdź pokrycie źródeł.");using var c=Open();using var tx=c.BeginTransaction();var a=Recheck(c,tx,shown);if(!a.CanReconcileExcel||a.ExcelReconciled)throw new InvalidOperationException("Brak jednoznacznego pokrycia Excel i ARC lub dane już uzgodniono.");var evidence=JsonSerializer.Serialize(a);using(var cmd=Cmd(c,tx,"""
        INSERT INTO OperationalExcelReconciliations(CaseId,SnapshotId,LastReceipt,ExcelImportId,ExcelCount,ConfirmedUtc,Evidence)
        VALUES($id,$s,$r,$e,$n,$now,$detail)
        ON CONFLICT(CaseId) DO UPDATE SET SnapshotId=excluded.SnapshotId,LastReceipt=excluded.LastReceipt,ExcelImportId=excluded.ExcelImportId,ExcelCount=excluded.ExcelCount,ConfirmedUtc=excluded.ConfirmedUtc,Evidence=excluded.Evidence;
        """,("$id",a.Row.CaseId),("$s",a.Row.SnapshotId),("$r",a.LastReceipt),("$e",a.ExcelImportId),("$n",a.Row.ExcelCount),("$now",Now()),("$detail",evidence)))cmd.ExecuteNonQuery();SetStage(c,tx,a.Row.CaseId,"Review");Event(c,tx,a.Row.CaseId,"ExcelOverlapConfirmed",evidence);tx.Commit();}
}
