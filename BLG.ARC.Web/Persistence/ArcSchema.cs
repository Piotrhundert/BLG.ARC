namespace BLG.ARC.Web.Persistence;

// Explicit, versioned schema. Never use EnsureDeleted/EnsureCreated on this database.
// A subsequent package must add an explicit, non-destructive upgrade from version 1.
internal static class ArcSchema
{
    public const int Version = 1;
    public const string CreateVersion1 = """
        CREATE TABLE ImportRuns (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ReportType TEXT NOT NULL CHECK (ReportType IN ('Return_Items','Return_Summary','ShipmentsSummary')),
            FileName TEXT NOT NULL,
            Sha256 TEXT NULL CHECK (Sha256 IS NULL OR length(Sha256) = 64),
            FileSizeBytes INTEGER NULL CHECK (FileSizeBytes IS NULL OR FileSizeBytes >= 0),
            StartedUtc TEXT NOT NULL,
            CompletedUtc TEXT NULL,
            Status TEXT NOT NULL CHECK (Status IN ('Pending','Imported','Failed','Skipped')),
            RowCount INTEGER NULL CHECK (RowCount IS NULL OR RowCount >= 0),
            ErrorMessage TEXT NULL,
            ArchiveRelativePath TEXT NULL,
            CHECK (Status <> 'Imported' OR (Sha256 IS NOT NULL AND RowCount IS NOT NULL AND CompletedUtc IS NOT NULL))
        );
        CREATE UNIQUE INDEX UX_ImportRuns_ImportedHash ON ImportRuns(ReportType, Sha256)
            WHERE Status = 'Imported' AND Sha256 IS NOT NULL;
        CREATE INDEX IX_ImportRuns_StartedUtc ON ImportRuns(StartedUtc);
        CREATE TABLE RawReportRows (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ImportRunId INTEGER NOT NULL REFERENCES ImportRuns(Id) ON DELETE RESTRICT,
            SheetIndex INTEGER NOT NULL CHECK (SheetIndex >= 0),
            SheetName TEXT NOT NULL,
            RowNumber INTEGER NOT NULL CHECK (RowNumber > 0),
            CellsJson TEXT NOT NULL
        );
        CREATE UNIQUE INDEX UX_RawReportRows_Position ON RawReportRows(ImportRunId, SheetIndex, RowNumber);
        PRAGMA user_version = 1;
        """;
}
