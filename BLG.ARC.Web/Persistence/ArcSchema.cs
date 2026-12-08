namespace BLG.ARC.Web.Persistence;

// Explicit, versioned schema. Never use EnsureDeleted/EnsureCreated on this database.
internal static class ArcSchema
{
    public const int Version = 2;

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

    // Non-destructive additive migration. Existing raw imports and archives are untouched.
    public const string UpgradeVersion1To2 = """
        CREATE TABLE NormalizationRuns (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ImportRunId INTEGER NOT NULL REFERENCES ImportRuns(Id) ON DELETE RESTRICT,
            ReportType TEXT NOT NULL CHECK (ReportType IN ('Return_Items','Return_Summary','ShipmentsSummary')),
            StartedUtc TEXT NOT NULL,
            CompletedUtc TEXT NOT NULL,
            Status TEXT NOT NULL CHECK (Status IN ('Completed','NeedsReview','NoData','Failed')),
            HeaderMapJson TEXT NOT NULL,
            DataRowCount INTEGER NOT NULL DEFAULT 0 CHECK (DataRowCount >= 0),
            WarningCount INTEGER NOT NULL DEFAULT 0 CHECK (WarningCount >= 0),
            ErrorCount INTEGER NOT NULL DEFAULT 0 CHECK (ErrorCount >= 0),
            Message TEXT NULL
        );
        CREATE INDEX IX_NormalizationRuns_ImportRunId ON NormalizationRuns(ImportRunId);
        CREATE INDEX IX_NormalizationRuns_ReportType_CompletedUtc ON NormalizationRuns(ReportType, CompletedUtc);

        CREATE TABLE NormalizedReportRows (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            NormalizationRunId INTEGER NOT NULL REFERENCES NormalizationRuns(Id) ON DELETE RESTRICT,
            SourceRowId INTEGER NOT NULL REFERENCES RawReportRows(Id) ON DELETE RESTRICT,
            ReportType TEXT NOT NULL CHECK (ReportType IN ('Return_Items','Return_Summary','ShipmentsSummary')),
            Market TEXT NULL,
            ValidationStatus TEXT NOT NULL CHECK (ValidationStatus IN ('OK','NeedsReview')),
            NormalizedJson TEXT NOT NULL,
            WarningsJson TEXT NOT NULL,
            UNIQUE (NormalizationRunId, SourceRowId)
        );
        CREATE INDEX IX_NormalizedReportRows_ReportType_Market ON NormalizedReportRows(ReportType, Market);
        CREATE INDEX IX_NormalizedReportRows_NormalizationRunId ON NormalizedReportRows(NormalizationRunId);
        PRAGMA user_version = 2;
        """;
}
