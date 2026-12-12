using Microsoft.Data.Sqlite;
namespace BLG.ARC.Web.Services;
public sealed record PipelineHistoryRow(long Id,string Started,string? Finished,string Status,IReadOnlyList<PipelineStep> Steps);
public sealed record ReportCoverage(string Report,string Market,long Files,long Rows,string? Latest);
public sealed class ArcPipelineHistory(ArcDatabaseService db)
{
    private SqliteConnection Open(){var s=db.Read();if(!s.IsReady)throw new InvalidOperationException(s.Error);var c=new SqliteConnection(db.GetConnectionString());c.Open();return c;}
    private static string Now()=>DateTimeOffset.UtcNow.ToString("O",System.Globalization.CultureInfo.InvariantCulture);
    internal long Start(){using var c=Open();using var cmd=c.CreateCommand();cmd.CommandText="INSERT INTO ArcPipelineRuns(StartedUtc,Status) VALUES($n,'Running') RETURNING Id;";cmd.Parameters.AddWithValue("$n",Now());return Convert.ToInt64(cmd.ExecuteScalar());}
    internal void Record(long id,PipelineStep s){using var c=Open();using var cmd=c.CreateCommand();cmd.CommandText="INSERT INTO ArcPipelineSteps(RunId,RecordedUtc,Stage,Report,Result,Error,Warning) VALUES($id,$n,$stage,$r,$v,$e,$w);";cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$n",Now());cmd.Parameters.AddWithValue("$stage",s.Stage);cmd.Parameters.AddWithValue("$r",s.Report);cmd.Parameters.AddWithValue("$v",s.Result);cmd.Parameters.AddWithValue("$e",s.Error?1:0);cmd.Parameters.AddWithValue("$w",s.Warning?1:0);cmd.ExecuteNonQuery();}
    internal void Finish(long id,bool ok){using var c=Open();using var cmd=c.CreateCommand();cmd.CommandText="UPDATE ArcPipelineRuns SET FinishedUtc=$n,Status=$s WHERE Id=$id;";cmd.Parameters.AddWithValue("$n",Now());cmd.Parameters.AddWithValue("$s",ok?"Completed":"Failed");cmd.Parameters.AddWithValue("$id",id);cmd.ExecuteNonQuery();}
    public IReadOnlyList<PipelineHistoryRow> Read(){using var c=Open();using var tx=c.BeginTransaction(deferred:true);var list=new List<PipelineHistoryRow>();using(var cmd=c.CreateCommand()){cmd.Transaction=tx;cmd.CommandText="SELECT Id,StartedUtc,FinishedUtc,Status FROM ArcPipelineRuns ORDER BY Id DESC LIMIT 30;";using var r=cmd.ExecuteReader();while(r.Read())list.Add(new(r.GetInt64(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),r.GetString(3),[]));}for(int i=0;i<list.Count;i++){using var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT Stage,Report,Result,Error,Warning FROM ArcPipelineSteps WHERE RunId=$id ORDER BY Id;";cmd.Parameters.AddWithValue("$id",list[i].Id);using var r=cmd.ExecuteReader();var steps=new List<PipelineStep>();while(r.Read())steps.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetInt64(3)!=0,r.GetInt64(4)!=0));list[i]=list[i] with{Steps=steps};}return list;}
    public IReadOnlyList<ReportCoverage> Coverage(DateTime date){using var c=Open();using var cmd=c.CreateCommand();cmd.CommandText="""
        SELECT i.ReportType,coalesce(r.Market,''),count(DISTINCT i.Id),count(r.Id),max(i.CompletedUtc)
        FROM ImportRuns i JOIN NormalizationRuns n ON n.Id=(SELECT max(n2.Id) FROM NormalizationRuns n2 WHERE n2.ImportRunId=i.Id)
        JOIN NormalizedReportRows r ON r.NormalizationRunId=n.Id
        WHERE i.Status='Imported' AND n.Status IN ('Completed','NeedsReview') AND date(i.CompletedUtc,'localtime')=$day
        GROUP BY i.ReportType,coalesce(r.Market,'');
        """;cmd.Parameters.AddWithValue("$day",date.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture));using var r=cmd.ExecuteReader();var list=new List<ReportCoverage>();while(r.Read())list.Add(new(r.GetString(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.IsDBNull(4)?null:r.GetString(4)));return list;}
}
