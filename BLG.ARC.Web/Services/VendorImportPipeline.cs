namespace BLG.ARC.Web.Services;

public sealed record PipelineStep(string Stage,string Report,string Result,bool Error,bool Warning);
public sealed record PipelineResult(IReadOnlyList<PipelineStep> Steps,RegisterSync? Sync,bool Failed);
public sealed class VendorImportPipeline(ImportFolderService folders,VendorReportImporter importer,
    DataNormalizationService normalizer,BusinessDeduplicationService dedup,ReturnRegisterService register,ArcDatabaseService database,ArcPipelineHistory history)
{
    private readonly SemaphoreSlim gate=new(1,1);
    private static readonly string[] Types=["Return_Summary","Return_Items","ShipmentsSummary"];
    public bool IsRunning=>gate.CurrentCount==0;
    private bool NeedsDedup(string type)
    {
        using var c=new Microsoft.Data.Sqlite.SqliteConnection(database.GetConnectionString());c.Open();
        using var cmd=c.CreateCommand();cmd.CommandText="""
            SELECT CASE WHEN d.Id IS NULL OR d.Status='Failed' OR EXISTS(
                SELECT 1 FROM NormalizationRuns n WHERE n.ReportType=$type AND n.CompletedUtc>=d.CompletedUtc)
                THEN 1 ELSE 0 END
            FROM (SELECT 1) x LEFT JOIN DeduplicationRuns d ON d.Id=(SELECT MAX(Id) FROM DeduplicationRuns WHERE ReportType=$type);
            """;
        cmd.Parameters.AddWithValue("$type",type);return Convert.ToInt32(cmd.ExecuteScalar())==1;
    }
    public async Task<PipelineResult> RunAsync(Func<PipelineStep,Task> progress)
    {
        if(!await gate.WaitAsync(0))throw new InvalidOperationException("Import zbiorczy już trwa.");
        var steps=new List<PipelineStep>();bool failed=false,completed=false;long runId=0;
        async Task Add(string stage,string report,string result,bool error=false,bool warning=false)
        {var step=new PipelineStep(stage,report,result,error,warning);steps.Add(step);failed|=error;history.Record(runId,step);try{await progress(step);}catch{ /* UI may be disconnected; keep committed work. */ }}
        try
        {
            runId=history.Start();
            var snapshot=folders.Read();
            foreach(var type in Types)
            {
                try
                {
                    var folder=snapshot.Folders.Single(x=>x.Name==type);
                    if(folder.Status!="Dostępny")throw new IOException("Folder niedostępny.");
                    var result=await importer.ImportAsync(type);
                    var imported=result.Count(x=>x.Status=="Imported");var skipped=result.Count(x=>x.Status=="Skipped");var errors=result.Count(x=>x.Status=="Failed");
                    await Add("Import",type,$"Nowe: {imported}; identyczne pominięte: {skipped}; błędy: {errors}."+(result.Count==0?" Folder pusty.":""),errors>0,result.Count==0);
                }catch(Exception ex){await Add("Import",type,ex.Message,true);}
            }
            foreach(var type in Types)
            {
                try
                {
                    var result=await Task.Run(()=>normalizer.NormalizeAll(type,pendingOnly:true));
                    var errors=result.Count(x=>x.Status=="Failed");var review=result.Count(x=>x.Status=="NeedsReview");
                    await Add("Normalizacja",type,$"Przetworzono {result.Count}; do weryfikacji: {review}; błędy: {errors}.",errors>0,review>0);
                }catch(Exception ex){await Add("Normalizacja",type,ex.Message,true);}
            }
            if(failed){await Add("Ewidencja","Vendor","Wstrzymano synchronizację – popraw błędy i ponów import.",false,true);return new(steps,null,true);}
            // Deduplication histories are derived observations, not the current register source.
            foreach(var type in Types)
            {
                try
                {
                    if(!await Task.Run(()=>NeedsDedup(type))){await Add("Deduplikacja",type,"Bez nowych normalizacji – zachowano poprzednią analizę.");continue;}
                    var result=await Task.Run(()=>dedup.Run(type));
                    await Add("Deduplikacja",type,$"Nowe: {result.NewCount}; powtórzone: {result.RepeatedCount}; zmiany: {result.ChangedCount}; niejednoznaczne: {result.AmbiguousCount+result.NeedsReviewCount}.",result.Status=="Failed",result.Status is "NeedsReview" or "NoData");
                }catch(Exception ex){await Add("Deduplikacja",type,ex.Message,true);}
            }
            if(failed){await Add("Ewidencja","Vendor","Wstrzymano synchronizację – popraw błędy.",false,true);return new(steps,null,true);}
            try
            {
                var sync=await Task.Run(register.Synchronize);
                await Add("Ewidencja","Vendor",$"Nowe: {sync.New}; zmienione: {sync.Changed}; bez zmian: {sync.Unchanged}; oczekujące importy: {sync.Pending}; nieprzypisane wiersze: {sync.Unassigned}.",false,sync.Pending>0||sync.Unassigned>0||sync.Profiles==0);
                completed=true;
                return new(steps,sync,false);
            }catch(Exception ex){await Add("Ewidencja","Vendor",ex.Message,true);return new(steps,null,true);}
        }
        finally{try{if(runId!=0)history.Finish(runId,completed&&!failed);}finally{gate.Release();}}
    }
}
