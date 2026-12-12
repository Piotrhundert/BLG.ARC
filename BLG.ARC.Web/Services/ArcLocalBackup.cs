using Microsoft.Data.Sqlite;
namespace BLG.ARC.Web.Services;
public sealed class ArcLocalBackup(ArcDatabaseService database)
{
    public static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"BLG.ARC","Backups");
    internal static string CreateFrom(SqliteConnection source,string reason)
    {
        var root=DirectoryPath; ArcDatabaseService.RejectLinks(root); Directory.CreateDirectory(root);
        var path=Path.Combine(root,$"arc-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{reason}-{Guid.NewGuid():N}.sqlite3");
        try {
            using(var target=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadWriteCreate,Pooling=false}.ToString())){
                target.Open();source.BackupDatabase(target);
                using var cmd=target.CreateCommand();cmd.CommandText="PRAGMA integrity_check;";
                using var r=cmd.ExecuteReader();if(!r.Read()||r.GetString(0)!="ok"||r.Read())throw new InvalidDataException("Kopia nie przeszła integrity_check.");
            }
            return path;
        } catch { if(File.Exists(path))File.Delete(path);throw; }
    }
    public string Create(){database.ValidateStorageDirectory(DirectoryPath);var status=database.Read();if(!status.IsReady)throw new InvalidOperationException(status.Error);using var c=new SqliteConnection(database.GetConnectionString());c.Open();return CreateFrom(c,"manual");}
    public IReadOnlyList<FileInfo> List(){var root=DirectoryPath;ArcDatabaseService.RejectLinks(root);return Directory.Exists(root)?new DirectoryInfo(root).EnumerateFiles("arc-*.sqlite3").Where(f=>(f.Attributes&FileAttributes.ReparsePoint)==0).OrderByDescending(f=>f.CreationTimeUtc).Take(100).ToArray():[];}
}
