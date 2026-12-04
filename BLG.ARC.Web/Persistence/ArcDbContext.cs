using Microsoft.EntityFrameworkCore;

namespace BLG.ARC.Web.Persistence;

// Import attempts, not business returns. UTC timestamps are ISO-8601 text.
public sealed class ImportRun
{
    public long Id { get; set; }
    public string ReportType { get; set; } = "";
    public string FileName { get; set; } = "";
    public string? Sha256 { get; set; }
    public long? FileSizeBytes { get; set; }
    public string StartedUtc { get; set; } = "";
    public string? CompletedUtc { get; set; }
    public string Status { get; set; } = "Pending";
    public long? RowCount { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ArchiveRelativePath { get; set; }
    public List<RawReportRow> RawRows { get; set; } = [];
}

public sealed class RawReportRow
{
    public long Id { get; set; }
    public long ImportRunId { get; set; }
    public int SheetIndex { get; set; }
    public string SheetName { get; set; } = "";
    public long RowNumber { get; set; }
    public string CellsJson { get; set; } = "";
    public ImportRun ImportRun { get; set; } = null!;
}

public sealed class ArcDbContext(DbContextOptions<ArcDbContext> options) : DbContext(options)
{
    public DbSet<ImportRun> ImportRuns => Set<ImportRun>();
    public DbSet<RawReportRow> RawReportRows => Set<RawReportRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var runs = modelBuilder.Entity<ImportRun>();
        runs.ToTable("ImportRuns");
        runs.HasKey(x => x.Id);
        runs.Property(x => x.Id).ValueGeneratedOnAdd();
        runs.HasIndex(x => new { x.ReportType, x.Sha256 }).IsUnique()
            .HasFilter("\"Status\" = 'Imported' AND \"Sha256\" IS NOT NULL")
            .HasDatabaseName("UX_ImportRuns_ImportedHash");
        runs.HasIndex(x => x.StartedUtc).HasDatabaseName("IX_ImportRuns_StartedUtc");
        var rows = modelBuilder.Entity<RawReportRow>();
        rows.ToTable("RawReportRows");
        rows.HasKey(x => x.Id);
        rows.Property(x => x.Id).ValueGeneratedOnAdd();
        rows.HasIndex(x => new { x.ImportRunId, x.SheetIndex, x.RowNumber })
            .IsUnique().HasDatabaseName("UX_RawReportRows_Position");
        rows.HasOne(x => x.ImportRun).WithMany(x => x.RawRows)
            .HasForeignKey(x => x.ImportRunId).OnDelete(DeleteBehavior.Restrict);
    }
}
