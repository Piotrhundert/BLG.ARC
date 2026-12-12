using BLG.ARC.Web.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BLG.ARC.Web.Services;

public sealed record DatabaseStatus(string Path, bool IsReady, int? SchemaVersion,
    long? ImportCount, long? SuccessfulImports, long? RawRowCount,
    DateTimeOffset CheckedAt, string? Integrity, string? Error);

// Single-process local prototype; each DB operation uses its own short-lived connection/context.
public sealed class ArcDatabaseService(IWebHostEnvironment environment, ILogger<ArcDatabaseService> logger, ArcStorageService storage)
{
    private readonly object _gate = new();
    private volatile bool _databaseEstablished = File.Exists(storage.Active.DatabaseFile);
    private readonly string _contentRoot = environment.ContentRootPath;
    public string DatabasePath => storage.Active.DatabaseFile;
    public string ArchiveRoot => storage.ArchiveRoot;

    public DatabaseStatus Read(bool verifyIntegrity = false)
    {
        lock (_gate)
        {
            var path = DatabasePath;
            int? version = null;
            try
            {
                var connectionString = GetConnectionString();
                using var connection = new SqliteConnection(connectionString);
                connection.Open();
                version = ReadVersion(connection);
                if (version == 0)
                {
                    using var tx = connection.BeginTransaction();
                    version = ReadVersion(connection, tx);
                    if (version == 0)
                    {
                        using var check = connection.CreateCommand();
                        check.Transaction = tx;
                        check.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%';";
                        if (Convert.ToInt64(check.ExecuteScalar()) != 0)
                            throw new InvalidOperationException("Baza bez wersji zawiera obiekty. ARC nie zmieni nieznanego schematu.");
                        using var create = connection.CreateCommand();
                        create.Transaction = tx;
                        create.CommandText = ArcSchema.CreateVersion1;
                        create.ExecuteNonQuery();
                        version = ReadVersion(connection, tx);
                    }
                    tx.Commit();
                }

                // ARC-007: additive migration from v1 to v2.
                if (version == 1)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 1)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion1To2;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }

                // ARC-008: additive migration from v2 to v3.
                if (version == 2)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 2)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion2To3;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }

                // ARC-011: durable work register (additive v3 -> v4).
                if (version == 3)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 3)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion3To4;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }

                // ARC-012: material catalog (additive v4 -> v5).
                if (version == 4)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 4)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion4To5;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }

                // ARC-013: independent BLG workbook snapshots (v5 -> v6).
                if (version == 5)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 5)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion5To6;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }

                if (version == 6)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 6)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion6To7;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }
                // ARC-017: additive operational model (v7 -> v8).
                if (version == 7)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 7)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion7To8;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }
                if (version == 8)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 8)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion8To9;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }
                if (version == 9)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 9)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion9To10;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }
                if (version == 10)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 10)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion10To11;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }
                if (version == 11)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 11)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion11To12;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }
                if (version == 12)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 12)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion12To13;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }
                if (version == 13)
                {
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 13)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion13To14;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }
                if (version == 14)
                {
                    // Consistent SQLite copy before migration, outside the project tree.
                    ValidateStorageDirectory(ArcLocalBackup.DirectoryPath);
                    ArcLocalBackup.CreateFrom(connection, "before-v15");
                    using var migration = connection.BeginTransaction();
                    version = ReadVersion(connection, migration);
                    if (version == 14)
                    {
                        using var upgrade = connection.CreateCommand();
                        upgrade.Transaction = migration;
                        upgrade.CommandText = ArcSchema.UpgradeVersion14To15;
                        upgrade.ExecuteNonQuery();
                        version = ReadVersion(connection, migration);
                    }
                    migration.Commit();
                }
                if (version != ArcSchema.Version)
                    throw new InvalidOperationException($"Nieobsługiwana wersja schematu: {version}. Oczekiwano {ArcSchema.Version}. Nie zmieniono danych.");

                string? integrity = null;
                if (verifyIntegrity)
                {
                    using var check = connection.CreateCommand();
                    check.CommandText = "PRAGMA quick_check;";
                    using var reader = check.ExecuteReader();
                    var results = new List<string>();
                    while (reader.Read()) results.Add(reader.GetString(0));
                    if (results.Count != 1 || results[0] != "ok")
                        throw new InvalidOperationException("Kontrola integralności SQLite wykryła problem. Nie importuj danych.");
                    integrity = "OK (quick_check)";
                }

                using var db = CreateContext(connectionString);
                var attempts = db.ImportRuns.LongCount();
                var imported = db.ImportRuns.LongCount(x => x.Status == "Imported");
                var rows = db.RawReportRows.LongCount();
                _databaseEstablished = true;
                return new(path, true, version, attempts, imported, rows, DateTimeOffset.Now, integrity, null);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "ARC database check failed.");
                return new(path, false, version, null, null, null, DateTimeOffset.Now, null, ex.Message);
            }
        }
    }

    private static ArcDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<ArcDbContext>().UseSqlite(connectionString).Options;
        return new ArcDbContext(options);
    }

    internal string GetConnectionString()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) throw new InvalidOperationException("Brak lokalnego katalogu danych użytkownika.");
        var path = Path.GetFullPath(DatabasePath);
        var directory = Path.GetDirectoryName(path)!;
        ValidateStorageDirectory(directory);
        foreach (var target in new[] { path, path + "-journal", path + "-wal", path + "-shm" }) RejectLinks(target);
        Directory.CreateDirectory(directory);
        if (_databaseEstablished && !File.Exists(path)) throw new FileNotFoundException("Aktywna baza zniknęła. Nie utworzono pustej bazy zastępczej.", path);
        return new SqliteConnectionStringBuilder { DataSource = path, Mode = _databaseEstablished ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate, ForeignKeys = true, Pooling = false, DefaultTimeout = 5 }.ToString();
    }

    internal void ValidateStorageDirectory(string directory)
    {
        directory = Path.GetFullPath(directory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var repository = Path.GetFullPath(_contentRoot);
        for (DirectoryInfo? dir = new(_contentRoot); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, "BLG.ARC.slnx")) || File.Exists(Path.Combine(dir.FullName, "BLG.ARC.sln")))
            { repository = dir.FullName; break; }
        }
        static string Prefix(string p) => Path.EndsInDirectorySeparator(p) ? p : p + Path.DirectorySeparatorChar;
        if (string.Equals(directory, repository, comparison) || directory.StartsWith(Prefix(repository), comparison) || repository.StartsWith(Prefix(directory), comparison))
            throw new InvalidOperationException("Baza nie może znajdować się w repozytorium ani obejmować jego katalogu.");
        RejectLinks(directory);
    }

    internal static void RejectLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException("Baza nie może używać dowiązań ani przekierowanych katalogów.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static int ReadVersion(SqliteConnection connection, SqliteTransaction? tx = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar());
    }
}
