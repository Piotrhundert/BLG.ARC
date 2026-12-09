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
    private readonly ArcStorageService storage;
    public string DefaultRoot => Path.GetDirectoryName(storage.Defaults.Items)!;
    public ImportFolderService(ArcStorageService storage) => this.storage=storage;
    public ImportFolderSnapshot Read()=>new(Path.GetDirectoryName(storage.Active.Items)!,true,
        Reports.Select(report=>Inspect(report.Name,storage.Active.Report(report.Name))).ToArray(),DateTimeOffset.Now);

    private static FolderStatus Inspect(string name, string path)
    {
        try
        {
            ArcDatabaseService.RejectLinks(path);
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

}
