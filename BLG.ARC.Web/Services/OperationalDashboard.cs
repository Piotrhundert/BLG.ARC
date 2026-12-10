using Microsoft.Data.Sqlite;
namespace BLG.ARC.Web.Services;
public sealed record WorkflowActivity(long CaseId,string Market,string Date,long Units,bool Correction);
public sealed record WorkflowSource(string Name,string? LastSuccess,long Count);
public sealed record WorkflowDashboard(WorkflowList State,IReadOnlyList<WorkflowActivity> Activity,IReadOnlyList<WorkflowSource> Sources,long Unassigned);
public sealed partial class OperationalWorkflowService
{
    public WorkflowDashboard Dashboard(){using var c=Open(true);using var tx=c.BeginTransaction(deferred:true);using var syncCmd=Cmd(c,tx,"SELECT SavedUtc FROM RegisterSyncRuns ORDER BY Id DESC LIMIT 1;");var sync=syncCmd.ExecuteScalar() as string;var rows=Rows(c,tx);var fresh=Fresh(c,tx);var activity=new List<WorkflowActivity>();
        using(var cmd=Cmd(c,tx,"""
            SELECT l.CaseId,coalesce(v.Market,''),date(w.SavedUtc,'localtime'),coalesce(sum(p.Received),0),0
            FROM WarehouseReceipts w JOIN OperationalReceiptLinks l ON l.ReceiptId=w.Id JOIN OperationalCases o ON o.Id=l.CaseId LEFT JOIN ReturnRegister v ON v.Id=o.RegisterId LEFT JOIN WarehouseReceiptLines p ON p.ReceiptId=w.Id
            WHERE date(w.SavedUtc,'localtime')>=date('now','localtime','-29 days') GROUP BY w.Id,l.CaseId,v.Market
            UNION ALL SELECT CaseId,Market,date(IssuedUtc,'localtime'),0,1 FROM OperationalCorrections WHERE Number IS NOT NULL AND date(IssuedUtc,'localtime')>=date('now','localtime','-29 days');
            """))using(var r=cmd.ExecuteReader())while(r.Read())if(!r.IsDBNull(2))activity.Add(new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetInt64(3),r.GetInt64(4)!=0));
        var sources=new List<WorkflowSource>();foreach(var type in new[]{"Return_Summary","Return_Items","ShipmentsSummary"}){using var cmd=Cmd(c,tx,"SELECT max(CompletedUtc),count(*) FROM ImportRuns WHERE Status='Imported' AND ReportType=$type;",("$type",type));using var r=cmd.ExecuteReader();r.Read();sources.Add(new(type,r.IsDBNull(0)?null:r.GetString(0),r.GetInt64(1)));}
        using(var cmd=Cmd(c,tx,"SELECT ImportedUtc,RowCount FROM BlgReturnImports ORDER BY Id DESC LIMIT 1;"))using(var r=cmd.ExecuteReader())sources.Add(r.Read()?new("Zwroty BLG",r.GetString(0),r.GetInt64(1)):new("Zwroty BLG",null,0));
        var unassigned=Count(c,tx,"SELECT coalesce((SELECT UnassignedRows FROM RegisterSyncRuns ORDER BY Id DESC LIMIT 1),0);");tx.Commit();return new(new(sync,fresh,rows),activity,sources,unassigned);}
    public static string DashboardGroup(string stage)=>stage switch{"Review" or "Verified" or "ConfirmVendor" or "PostCorrectionReview"=>"ConfirmVendor",_=>stage};
}
