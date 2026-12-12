using System.Text.Json;
using BLG.ARC.Web.Persistence;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record ArcPaths(string Items, string Summary, string Shipments, string DatabaseDirectory, string Catalog, string BlgReturns)
{
    public string DatabaseFile => Path.Combine(DatabaseDirectory, "arc.sqlite3");
    public string Report(string type) => type switch
    {
        "Return_Items" => Items, "Return_Summary" => Summary, "ShipmentsSummary" => Shipments,
        _ => throw new ArgumentException("Nieznany raport.")
    };
}

// A process uses one immutable path set. Pending changes apply only on the next launch.
public sealed class ArcStorageService : IDisposable
{
    private sealed record Settings(ArcPaths Active, ArcPaths? Pending);
    private readonly object gate = new();
    private readonly string root, config, configFile, repository;
    private readonly FileStream processLock;
    private Settings settings;
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public ArcPaths Active { get; }
    public ArcPaths? Pending { get { lock(gate) return settings.Pending; } }
    public ArcPaths Defaults { get; }
    public string ArchiveRoot => Path.Combine(root, "Archive");
    public string? StartupMessage { get; }
    public string? StartupError { get; }

    public ArcStorageService(IWebHostEnvironment environment)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) throw new InvalidOperationException("Brak lokalnego katalogu użytkownika.");
        root = Path.Combine(local, "BLG.ARC"); config = Path.Combine(root, "Config");
        configFile = Path.Combine(config, "storage-v1.json");
        repository = FindRepository(environment.ContentRootPath);
        Defaults = new(Path.Combine(root,"Import","Return_Items"), Path.Combine(root,"Import","Return_Summary"),
            Path.Combine(root,"Import","ShipmentsSummary"), Path.Combine(root,"Data"), Path.Combine(root,"CatalogImport"), Path.Combine(root,"BlgReturnImport"));
        ArcDatabaseService.RejectLinks(config); Directory.CreateDirectory(config);
        var lockPath = Path.Combine(config,"arc-process.lock"); ArcDatabaseService.RejectLinks(lockPath);
        processLock = new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        try
        {
            ArcDatabaseService.RejectLinks(configFile);
            bool configured = File.Exists(configFile);
            settings = configured ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(configFile))
                ?? throw new InvalidDataException("Nieprawidłowa konfiguracja lokalizacji.") : new(ReadLegacy(),null);
            var active = Validate(settings.Active);
            if(configured && !File.Exists(active.DatabaseFile))
                throw new FileNotFoundException("Brak aktywnej bazy. Nie utworzono pustej bazy zastępczej.",active.DatabaseFile);
            EnsureDirectories(active);
            if(settings.Pending is not null)
            {
                try
                {
                    var next = Validate(settings.Pending);
                    EnsureDirectories(next);
                    if(!Same(active.DatabaseFile,next.DatabaseFile)) CopyDatabase(active.DatabaseFile,next.DatabaseFile);
                    Persist(new(next,null));
                    active=next;
                    StartupMessage="Zastosowano nowe lokalizacje. Przy przeniesieniu bazy zachowano oryginał.";
                }
                catch(Exception ex)
                {
                    StartupError="Nie zastosowano nowych lokalizacji; używana jest poprzednia baza. "+ex.Message;
                }
            }
            Active=active;
        }
        catch { processLock.Dispose(); throw; }
    }

    public ArcPaths Queue(ArcPaths proposed)
    {
        lock(gate)
        {
            var next=Validate(proposed);
            if(!File.Exists(Active.DatabaseFile)) throw new InvalidOperationException("Najpierw zainicjalizuj bazę w panelu Baza danych.");
            if(!Same(Active.DatabaseFile,next.DatabaseFile)) RejectOccupiedTarget(next.DatabaseFile);
            Persist(new(Active,next==Active?null:next));
            return next;
        }
    }
    public void CancelPending(){lock(gate){if(settings.Pending is not null)Persist(new(Active,null));}}
    private ArcPaths ReadLegacy()
    {
        var legacy=Path.Combine(config,"import-folders.json"); ArcDatabaseService.RejectLinks(legacy);
        if(!File.Exists(legacy))return Defaults;
        using var doc=JsonDocument.Parse(File.ReadAllText(legacy));
        var old=doc.RootElement.GetProperty("Root").GetString();
        if(string.IsNullOrWhiteSpace(old))throw new InvalidDataException("Pusta dotychczasowa ścieżka importu.");
        return Defaults with {Items=Path.Combine(old,"Return_Items"),Summary=Path.Combine(old,"Return_Summary"),Shipments=Path.Combine(old,"ShipmentsSummary")};
    }
    private void Persist(Settings next)
    {
        ArcDatabaseService.RejectLinks(configFile);
        var temp=Path.Combine(config,$"{Guid.NewGuid():N}.tmp");
        try{File.WriteAllText(temp,JsonSerializer.Serialize(next,new JsonSerializerOptions{WriteIndented=true}));File.Move(temp,configFile,true);settings=next;}
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    private ArcPaths Validate(ArcPaths input)
    {
        var next=new ArcPaths(Clean(input.Items),Clean(input.Summary),Clean(input.Shipments),Clean(input.DatabaseDirectory),Clean(input.Catalog),Clean(input.BlgReturns));
        var all=new[]{next.Items,next.Summary,next.Shipments,next.DatabaseDirectory,next.Catalog,next.BlgReturns};
        for(int i=0;i<all.Length;i++)
        {
            foreach(var reserved in new[]{config,ArchiveRoot,Path.Combine(root,"Backups"),Path.Combine(root,"Logs"),repository})
                if(Overlap(all[i],reserved))throw new InvalidOperationException("Folder koliduje z repozytorium lub chronionym katalogiem ARC: "+all[i]);
            // Old default Data and current active database are not valid import directories.
            if(i!=3 && Overlap(all[i],Defaults.DatabaseDirectory))throw new InvalidOperationException("Folder importu koliduje z pierwotną bazą danych.");
            if(settings is not null && i!=3 && Overlap(all[i],settings.Active.DatabaseDirectory))throw new InvalidOperationException("Folder importu koliduje z aktywną bazą danych.");
            for(int j=0;j<i;j++)if(Overlap(all[i],all[j]))throw new InvalidOperationException("Foldery muszą być rozłączne: "+all[i]+" / "+all[j]);
        }
        foreach(var f in DatabaseFiles(next.DatabaseFile))ArcDatabaseService.RejectLinks(f);
        return next;
    }
    private static string Clean(string path)
    {
        if(string.IsNullOrWhiteSpace(path))throw new InvalidOperationException("Uzupełnij wszystkie lokalizacje.");
        var full=Environment.ExpandEnvironmentVariables(path.Trim());
        if(!Path.IsPathFullyQualified(full)||OperatingSystem.IsWindows()&&(full.StartsWith(@"\\")||full.StartsWith("//")))throw new InvalidOperationException("Wymagana pełna lokalna ścieżka, nie UNC.");
        full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(full));var drive=Path.GetPathRoot(full)!;
        if(Same(full,drive)||OperatingSystem.IsWindows()&&new DriveInfo(drive).DriveType!=DriveType.Fixed)throw new InvalidOperationException("Wybierz podfolder na lokalnym dysku stałym.");
        ArcDatabaseService.RejectLinks(full);return full;
    }
    private static bool Same(string a,string b)=>string.Equals(a,b,Comparison);
    private static string Prefix(string p)=>Path.EndsInDirectorySeparator(p)?p:p+Path.DirectorySeparatorChar;
    private static bool Overlap(string a,string b)=>Same(a,b)||a.StartsWith(Prefix(b),Comparison)||b.StartsWith(Prefix(a),Comparison);
    private static string FindRepository(string path)
    {
        for(DirectoryInfo? d=new(path);d is not null;d=d.Parent)
            if(Directory.Exists(Path.Combine(d.FullName,".git"))||File.Exists(Path.Combine(d.FullName,".git"))||File.Exists(Path.Combine(d.FullName,"BLG.ARC.slnx"))||File.Exists(Path.Combine(d.FullName,"BLG.ARC.sln")))return d.FullName;
        return Path.GetFullPath(path);
    }
    private static void EnsureDirectories(ArcPaths p)
    {
        foreach(var folder in new[]{p.Items,p.Summary,p.Shipments,p.DatabaseDirectory,p.Catalog,p.BlgReturns})
        {ArcDatabaseService.RejectLinks(folder);Directory.CreateDirectory(folder);ArcDatabaseService.RejectLinks(folder);}
    }
    private static string[] DatabaseFiles(string p)=>[p,p+"-wal",p+"-shm",p+"-journal"];
    private static void RejectOccupiedTarget(string target)
    {
        foreach(var f in DatabaseFiles(target)){ArcDatabaseService.RejectLinks(f);if(File.Exists(f)||Directory.Exists(f))throw new IOException("Docelowa baza już istnieje. Nie nadpisano pliku: "+f);}
    }
    private static void CopyDatabase(string oldFile,string newFile)
    {
        foreach(var f in DatabaseFiles(oldFile))ArcDatabaseService.RejectLinks(f);
        RejectOccupiedTarget(newFile);
        if(!File.Exists(oldFile))throw new FileNotFoundException("Nie znaleziono źródłowej bazy.",oldFile);
        var temp=Path.Combine(Path.GetDirectoryName(newFile)!,$"arc-copy-{Guid.NewGuid():N}.sqlite3");
        try
        {
            using(var oldDb=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=oldFile,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString()))
            using(var newDb=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=temp,Mode=SqliteOpenMode.ReadWriteCreate,Pooling=false}.ToString()))
            {
                oldDb.Open();newDb.Open();oldDb.BackupDatabase(newDb);
                using var cmd=newDb.CreateCommand();cmd.CommandText="PRAGMA user_version;";
                if(Convert.ToInt32(cmd.ExecuteScalar()) is not (6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or ArcSchema.Version))throw new InvalidDataException("Nieobsługiwana wersja kopiowanej bazy.");
                cmd.CommandText="PRAGMA quick_check;";using(var r=cmd.ExecuteReader()){if(!r.Read()||r.GetString(0)!="ok"||r.Read())throw new InvalidDataException("Kopia nie przeszła kontroli SQLite.");}
                cmd.CommandText="PRAGMA foreign_key_check;";using(var r=cmd.ExecuteReader()){if(r.Read())throw new InvalidDataException("Kopia ma naruszone klucze obce.");}
                cmd.CommandText="PRAGMA journal_mode=DELETE;";if(!string.Equals(Convert.ToString(cmd.ExecuteScalar()),"delete",StringComparison.OrdinalIgnoreCase))throw new IOException("Nie udało się zamknąć dziennika kopii.");
            }
            RejectOccupiedTarget(newFile); File.Move(temp,newFile,false);
        }
        finally{foreach(var f in DatabaseFiles(temp))if(File.Exists(f))File.Delete(f);}
    }
    public void Dispose()=>processLock.Dispose();
}
