namespace BLG.ARC.Web.Persistence;

// Explicit, versioned schema. Never use EnsureDeleted/EnsureCreated on this database.
internal static class ArcSchema
{
    public const int Version = 3;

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

    // Non-destructive additive migration from raw imports to normalized reports.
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

    // Additive ARC-008 migration. No source or normalized rows are changed or deleted.
    public const string UpgradeVersion2To3 = """
        CREATE TABLE DeduplicationRuns (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ReportType TEXT NOT NULL CHECK (ReportType IN ('Return_Items','Return_Summary','ShipmentsSummary')),
            StartedUtc TEXT NOT NULL,
            CompletedUtc TEXT NOT NULL,
            Status TEXT NOT NULL CHECK (Status IN ('Completed','NeedsReview','NoData','Failed')),
            SourceImportCount INTEGER NOT NULL DEFAULT 0 CHECK (SourceImportCount >= 0),
            SourceRowCount INTEGER NOT NULL DEFAULT 0 CHECK (SourceRowCount >= 0),
            PositionCount INTEGER NOT NULL DEFAULT 0 CHECK (PositionCount >= 0),
            DuplicateRowsInFileCount INTEGER NOT NULL DEFAULT 0 CHECK (DuplicateRowsInFileCount >= 0),
            NewCount INTEGER NOT NULL DEFAULT 0 CHECK (NewCount >= 0),
            RepeatedCount INTEGER NOT NULL DEFAULT 0 CHECK (RepeatedCount >= 0),
            ChangedCount INTEGER NOT NULL DEFAULT 0 CHECK (ChangedCount >= 0),
            AmbiguousCount INTEGER NOT NULL DEFAULT 0 CHECK (AmbiguousCount >= 0),
            NeedsReviewCount INTEGER NOT NULL DEFAULT 0 CHECK (NeedsReviewCount >= 0),
            Message TEXT NULL
        );
        CREATE INDEX IX_DeduplicationRuns_ReportType_CompletedUtc
            ON DeduplicationRuns(ReportType, CompletedUtc);

        CREATE TABLE DeduplicationResults (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            DeduplicationRunId INTEGER NOT NULL REFERENCES DeduplicationRuns(Id) ON DELETE RESTRICT,
            ReportType TEXT NOT NULL CHECK (ReportType IN ('Return_Items','Return_Summary','ShipmentsSummary')),
            SourceImportRunId INTEGER NOT NULL REFERENCES ImportRuns(Id) ON DELETE RESTRICT,
            SourceNormalizationRunId INTEGER NOT NULL REFERENCES NormalizationRuns(Id) ON DELETE RESTRICT,
            FileName TEXT NOT NULL,
            BusinessKey TEXT NULL,
            RelaxedKey TEXT NULL,
            MatchStatus TEXT NOT NULL CHECK (MatchStatus IN ('New','Repeated','Changed','Ambiguous','NeedsReview')),
            ValidationStatus TEXT NOT NULL CHECK (ValidationStatus IN ('OK','NeedsReview')),
            SourceRowCount INTEGER NOT NULL CHECK (SourceRowCount > 0),
            DuplicateRowsInFile INTEGER NOT NULL DEFAULT 0 CHECK (DuplicateRowsInFile >= 0),
            QuantityTotal TEXT NULL,
            PreviousQuantity TEXT NULL,
            Fingerprint TEXT NULL CHECK (Fingerprint IS NULL OR length(Fingerprint) = 64),
            AggregatedJson TEXT NOT NULL,
            SourceRowIdsJson TEXT NOT NULL,
            DetailsJson TEXT NOT NULL
        );
        CREATE INDEX IX_DeduplicationResults_Run_Status
            ON DeduplicationResults(DeduplicationRunId, MatchStatus);
        CREATE INDEX IX_DeduplicationResults_Report_BusinessKey
            ON DeduplicationResults(ReportType, BusinessKey);
        CREATE INDEX IX_DeduplicationResults_SourceImport
            ON DeduplicationResults(SourceImportRunId);
        PRAGMA user_version = 3;
        """;
}
