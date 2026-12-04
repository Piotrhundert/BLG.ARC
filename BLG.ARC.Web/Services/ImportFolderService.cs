using System.Text.Json;
using Microsoft.AspNetCore.Hosting;

namespace BLG.ARC.Web.Services;

public sealed record VendorReport(string Name, string Description);
public sealed record FolderStatus(string Name, string Path, string Status, int? FileCount, string? Message);
public sealed record ImportFolderSnapshot(string Root, bool IsSaved, IReadOnlyList<FolderStatus> Folders, DateTimeOffset CheckedAt);

// Local settings only. No report contents are opened or imported in ARC-002.
public sealed class ImportFolderService
{
    public static IReadOnlyList<VendorReport> Reports { get; } = Array.AsReadOnly(new VendorReport[]
    {
        new("Return_Items", "Szczegółowe pozycje produktowe i ceny jednostkowe."),
        new("Return_Summary", "Deklarowane ilości – poziom agregacji do potwierdzenia."),
        new("ShipmentsSummary", "Dane dotyczące przesyłek i logistyki.")
    });

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".xlsx", ".xls", ".csv" };
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly object _gate = new();
    private readonly string _stateRoot;
    private readonly string _repositoryRoot;
    private readonly string _configDirectory;
    private readonly string _configFile;
    public string DefaultRoot { get; }

    public ImportFolderService(IWebHostEnvironment environment)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            throw new InvalidOperationException("Brak lokalnego katalogu danych użytkownika.");
        _stateRoot = Path.Combine(local, "BLG.ARC");
        DefaultRoot = Path.Combine(_stateRoot, "Import");
        _configDirectory = Path.Combine(_stateRoot, "Config");
        _configFile = Path.Combine(_configDirectory, "import-folders.json");
        _repositoryRoot = FindRepositoryRoot(environment.ContentRootPath);
    }

    public ImportFolderSnapshot Read()
    {
        lock (_gate)
        {
            var (root, saved) = Load();
            return Snapshot(root, saved);
        }
    }

    public ImportFolderSnapshot SaveAndCreate(string input)
    {
        lock (_gate)
        {
            var root = ValidateRoot(input);
            RejectLinks(_configDirectory);
            RejectLinks(_configFile);
            // Validate every target before creating anything. Existing reports are untouched.
            foreach (var report in Reports)
                RejectLinks(Path.Combine(root, report.Name));
            foreach (var report in Reports)
                Directory.CreateDirectory(Path.Combine(root, report.Name));

            Directory.CreateDirectory(_configDirectory);
            var temp = Path.Combine(_configDirectory, $"{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(new Settings(root), JsonOptions));
                File.Move(temp, _configFile, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            return Snapshot(root, true);
        }
    }

    private (string Root, bool Saved) Load()
    {
        RejectLinks(_configDirectory);
        RejectLinks(_configFile);
        string json;
        try { json = File.ReadAllText(_configFile); }
        catch (FileNotFoundException) { return (ValidateRoot(DefaultRoot), false); }
        catch (DirectoryNotFoundException) { return (ValidateRoot(DefaultRoot), false); }
        var settings = JsonSerializer.Deserialize<Settings>(json, JsonOptions)
            ?? throw new InvalidOperationException("Plik ustawień jest pusty. Zapisz poprawną konfigurację.");
        return (ValidateRoot(settings.Root), true);
    }

    private ImportFolderSnapshot Snapshot(string root, bool saved)
    {
        var folders = Reports.Select(report => Inspect(report.Name, Path.Combine(root, report.Name))).ToArray();
        return new(root, saved, folders, DateTimeOffset.Now);
    }

    private static FolderStatus Inspect(string name, string path)
    {
        try
        {
            RejectLinks(path);
            if (!File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                return new(name, path, "Błąd", null, "Ścieżka nie jest katalogiem.");
            var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
            var count = Directory.EnumerateFiles(path, "*", options)
                .Count(file => !Path.GetFileName(file).StartsWith("~$", StringComparison.Ordinal) && Extensions.Contains(Path.GetExtension(file)));
            return new(name, path, "Dostępny", count, null);
        }
        catch (DirectoryNotFoundException) { return new(name, path, "Brak folderu", null, null); }
        catch (FileNotFoundException) { return new(name, path, "Brak folderu", null, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        { return new(name, path, "Błąd dostępu", null, ex.Message); }
    }

    private string ValidateRoot(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new InvalidOperationException("Wprowadź ścieżkę folderu.");
        var expanded = Environment.ExpandEnvironmentVariables(input.Trim());
        if (!Path.IsPathFullyQualified(expanded)) throw new InvalidOperationException("Wprowadź pełną ścieżkę lokalną, np. C:\\ARC\\Import.");
        if (OperatingSystem.IsWindows() && (expanded.StartsWith(@"\\", StringComparison.Ordinal) || expanded.StartsWith("//", StringComparison.Ordinal)))
            throw new InvalidOperationException("Ścieżki sieciowe UNC i ścieżki urządzeń nie są obsługiwane.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
        var driveRoot = Path.GetPathRoot(root) ?? throw new InvalidOperationException("Nie można określić dysku.");
        if (string.Equals(root, driveRoot, PathComparison)) throw new InvalidOperationException("Wybierz podfolder, a nie cały dysk.");
        if (OperatingSystem.IsWindows() && new DriveInfo(driveRoot).DriveType != DriveType.Fixed)
            throw new InvalidOperationException("Wybierz lokalny dysk stały, nie dysk sieciowy ani wymienny.");
        if (Overlaps(root, _repositoryRoot)) throw new InvalidOperationException("Folder importu nie może znajdować się w repozytorium ani obejmować jego katalogu.");
        foreach (var reserved in new[] { _configDirectory, Path.Combine(_stateRoot, "Data"), Path.Combine(_stateRoot, "Archive"), Path.Combine(_stateRoot, "Backups"), Path.Combine(_stateRoot, "Logs") })
            if (Overlaps(root, reserved)) throw new InvalidOperationException("Folder importu koliduje z katalogiem ustawień, danych lub archiwum ARC.");
        RejectLinks(root);
        return root;
    }

    private static bool Overlaps(string a, string b) => Within(a, b) || Within(b, a);
    private static bool Within(string path, string parent)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        return string.Equals(path, parent, PathComparison) || path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, PathComparison);
    }

    private static string FindRepositoryRoot(string contentRoot)
    {
        for (DirectoryInfo? dir = new(contentRoot); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, "BLG.ARC.slnx")) || File.Exists(Path.Combine(dir.FullName, "BLG.ARC.sln")))
                return dir.FullName;
        return Path.GetFullPath(contentRoot);
    }

    private static void RejectLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException("Dowiązania i punkty przekierowania katalogów nie są obsługiwane.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private sealed record Settings(string Root);
}
