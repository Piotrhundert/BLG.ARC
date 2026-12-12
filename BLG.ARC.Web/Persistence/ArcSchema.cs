namespace BLG.ARC.Web.Persistence;

// Explicit, versioned schema. Never use EnsureDeleted/EnsureCreated on this database.
internal static class ArcSchema
{
    public const int Version = 15;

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
    // ARC-011: persistent local work register and immutable source snapshots.
    public const string UpgradeVersion3To4 = """
        CREATE TABLE RegisterSyncRuns (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            SourceCheckedAt TEXT NOT NULL,
            SavedUtc TEXT NOT NULL,
            ImportCount INTEGER NOT NULL CHECK(ImportCount>=0),
            PendingImports INTEGER NOT NULL CHECK(PendingImports>=0),
            UnassignedRows INTEGER NOT NULL CHECK(UnassignedRows>=0),
            ProfileCount INTEGER NOT NULL CHECK(ProfileCount>=0),
            NewCount INTEGER NOT NULL CHECK(NewCount>=0),
            ChangedCount INTEGER NOT NULL CHECK(ChangedCount>=0),
            UnchangedCount INTEGER NOT NULL CHECK(UnchangedCount>=0),
            IssuesJson TEXT NOT NULL,
            CHECK(ProfileCount=NewCount+ChangedCount+UnchangedCount)
        );
        CREATE TABLE ReturnRegister (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            VendorCode TEXT NOT NULL CHECK(length(VendorCode)>0),
            ReturnId TEXT NOT NULL CHECK(length(ReturnId)>0),
            Vret TEXT NOT NULL,
            Market TEXT NOT NULL,
            SourceStatus TEXT NOT NULL,
            QuantityStatus TEXT NOT NULL,
            Declared TEXT NULL,
            Items TEXT NULL,
            TrackingCount INTEGER NOT NULL CHECK(TrackingCount>=0),
            SearchText TEXT NOT NULL,
            SourceHash TEXT NOT NULL CHECK(length(SourceHash)=64),
            WorkStatus TEXT NOT NULL DEFAULT 'Nowy' CHECK(WorkStatus IN ('Nowy','W obsłudze','Do wyjaśnienia','Wstrzymany','Zakończony administracyjnie')),
            WorkRevision INTEGER NOT NULL DEFAULT 0 CHECK(WorkRevision>=0),
            CreatedUtc TEXT NOT NULL,
            SourceChangedUtc TEXT NOT NULL,
            LastSeenSyncId INTEGER NOT NULL REFERENCES RegisterSyncRuns(Id) ON DELETE RESTRICT,
            UNIQUE(VendorCode,ReturnId)
        );
        CREATE INDEX IX_ReturnRegister_Status ON ReturnRegister(WorkStatus,Market,Id);
        CREATE TABLE RegisterSnapshots (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            RegisterId INTEGER NOT NULL REFERENCES ReturnRegister(Id) ON DELETE RESTRICT,
            SyncId INTEGER NOT NULL REFERENCES RegisterSyncRuns(Id) ON DELETE RESTRICT,
            SourceHash TEXT NOT NULL CHECK(length(SourceHash)=64),
            SavedUtc TEXT NOT NULL,
            ProfileJson TEXT NOT NULL,
            UNIQUE(RegisterId,SyncId)
        );
        CREATE INDEX IX_RegisterSnapshots_Register ON RegisterSnapshots(RegisterId,Id DESC);
        CREATE TABLE RegisterWorkEvents (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            RegisterId INTEGER NOT NULL REFERENCES ReturnRegister(Id) ON DELETE RESTRICT,
            SavedUtc TEXT NOT NULL,
            OldStatus TEXT NOT NULL,
            NewStatus TEXT NOT NULL,
            Note TEXT NULL CHECK(Note IS NULL OR length(Note)<=4000),
            Revision INTEGER NOT NULL CHECK(Revision>0),
            UNIQUE(RegisterId,Revision)
        );
        CREATE INDEX IX_RegisterWorkEvents_Register ON RegisterWorkEvents(RegisterId,Id DESC);
        PRAGMA user_version=4;
        """;
    // ARC-012: immutable local material-catalog snapshots, independent of Vendor data.
    public const string UpgradeVersion4To5 = """
        CREATE TABLE MaterialCatalogImports (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            FileName TEXT NOT NULL,
            Sha256 TEXT NOT NULL UNIQUE CHECK(length(Sha256)=64),
            ImportedUtc TEXT NOT NULL,
            SheetName TEXT NOT NULL,
            RowCount INTEGER NOT NULL CHECK(RowCount>=0),
            IndexedCount INTEGER NOT NULL CHECK(IndexedCount>=0),
            MissingCount INTEGER NOT NULL CHECK(MissingCount>=0),
            InvalidCount INTEGER NOT NULL CHECK(InvalidCount>=0),
            CHECK(RowCount=IndexedCount+MissingCount+InvalidCount)
        );
        CREATE TABLE MaterialCatalogRows (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ImportId INTEGER NOT NULL REFERENCES MaterialCatalogImports(Id) ON DELETE RESTRICT,
            RowNumber INTEGER NOT NULL CHECK(RowNumber>1),
            MaterialCode TEXT NOT NULL,
            MaterialName TEXT NOT NULL,
            Brand TEXT NOT NULL,
            RawBarcode TEXT NOT NULL,
            Barcode TEXT NULL,
            BarcodeStatus TEXT NOT NULL CHECK(BarcodeStatus IN ('OK','Brak','Nieprawidłowy')),
            SearchText TEXT NOT NULL,
            UNIQUE(ImportId,RowNumber),
            CHECK((BarcodeStatus='OK' AND Barcode IS NOT NULL AND length(MaterialCode)>0) OR (BarcodeStatus<>'OK' AND Barcode IS NULL))
        );
        CREATE INDEX IX_MaterialCatalogRows_Barcode ON MaterialCatalogRows(ImportId,Barcode);
        CREATE INDEX IX_MaterialCatalogRows_Code ON MaterialCatalogRows(ImportId,MaterialCode);
        PRAGMA user_version=5;
        """;
    // ARC-013: independent immutable BLG workbook snapshots.
    public const string UpgradeVersion5To6 = """
        CREATE TABLE BlgReturnImports (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            FileName TEXT NOT NULL,
            Sha256 TEXT NOT NULL UNIQUE CHECK(length(Sha256)=64),
            ImportedUtc TEXT NOT NULL,
            SheetName TEXT NOT NULL,
            RowCount INTEGER NOT NULL CHECK(RowCount>0),
            ReviewCount INTEGER NOT NULL CHECK(ReviewCount>=0 AND ReviewCount<=RowCount)
        );
        CREATE TABLE BlgReturnRows (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ImportId INTEGER NOT NULL REFERENCES BlgReturnImports(Id) ON DELETE RESTRICT,
            RowNumber INTEGER NOT NULL CHECK(RowNumber>1),
            ReturnDate TEXT NULL,
            Tracking TEXT NOT NULL,
            Vret TEXT NOT NULL,
            VendorRaw TEXT NOT NULL,
            VendorCode TEXT NOT NULL,
            Market TEXT NOT NULL,
            PurchaseOrder TEXT NOT NULL,
            Product TEXT NOT NULL,
            Quantity TEXT NULL,
            WorkStatus TEXT NOT NULL,
            RawJson TEXT NOT NULL,
            WarningsJson TEXT NOT NULL,
            NeedsReview INTEGER NOT NULL CHECK(NeedsReview IN (0,1)),
            SearchText TEXT NOT NULL,
            UNIQUE(ImportId,RowNumber)
        );
        CREATE INDEX IX_BlgReturnRows_Vret ON BlgReturnRows(ImportId,Vret,VendorCode);
        CREATE INDEX IX_BlgReturnRows_Tracking ON BlgReturnRows(ImportId,Tracking);
        CREATE INDEX IX_BlgReturnRows_Date ON BlgReturnRows(ImportId,ReturnDate);
        PRAGMA user_version=6;
        """;
    // Warehouse receipts: independent physical events, never overwritten by Vendor sync.
    public const string UpgradeVersion6To7 = """
        CREATE TABLE WarehouseReceipts (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            RequestId TEXT NOT NULL UNIQUE,
            Tracking TEXT NOT NULL CHECK(length(Tracking)>0),
            RegisterId INTEGER NULL REFERENCES ReturnRegister(Id) ON DELETE RESTRICT,
            SnapshotId INTEGER NULL REFERENCES RegisterSnapshots(Id) ON DELETE RESTRICT,
            Vret TEXT NOT NULL,
            SavedUtc TEXT NOT NULL,
            SourceStatus TEXT NOT NULL,
            Note TEXT NOT NULL,
            CHECK((RegisterId IS NULL)=(SnapshotId IS NULL))
        );
        CREATE INDEX IX_WarehouseReceipts_Tracking ON WarehouseReceipts(Tracking,Id);
        CREATE INDEX IX_WarehouseReceipts_Register ON WarehouseReceipts(RegisterId,Id);
        CREATE TABLE WarehouseReceiptLines (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ReceiptId INTEGER NOT NULL REFERENCES WarehouseReceipts(Id) ON DELETE RESTRICT,
            Ean TEXT NOT NULL,
            Product TEXT NOT NULL CHECK(length(Product)>0),
            MaterialCode TEXT NOT NULL,
            PurchaseOrder TEXT NOT NULL,
            Expected INTEGER NULL CHECK(Expected>=0),
            Received INTEGER NOT NULL CHECK(Received>=0),
            Condition TEXT NOT NULL,
            CHECK(Expected IS NOT NULL OR Received>0)
        );
        CREATE INDEX IX_WarehouseReceiptLines_Receipt ON WarehouseReceiptLines(ReceiptId);
        PRAGMA user_version=7;
        """;
    // ARC-017: shared operational identities. Sources remain immutable; no receipt or Excel quantity is copied.
    public const string UpgradeVersion7To8 = """
        CREATE TABLE OperationalCases (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            RegisterId INTEGER NULL UNIQUE REFERENCES ReturnRegister(Id) ON DELETE RESTRICT,
            OriginReceiptId INTEGER NULL UNIQUE REFERENCES WarehouseReceipts(Id) ON DELETE RESTRICT,
            CreatedUtc TEXT NOT NULL,
            Stage TEXT NOT NULL DEFAULT 'Unclassified' CHECK(Stage IN ('Unclassified','NewVendor','WaitingReceipt','WaitingVendor','ConfirmVendor','Review','Verified','DisputePending','DisputeSent','CorrectionReady','CorrectionIssued')),
            Revision INTEGER NOT NULL DEFAULT 0 CHECK(Revision>=0),
            CHECK((RegisterId IS NULL)<>(OriginReceiptId IS NULL))
        );
        CREATE TABLE OperationalReceiptLinks (
            ReceiptId INTEGER PRIMARY KEY REFERENCES WarehouseReceipts(Id) ON DELETE RESTRICT,
            CaseId INTEGER NOT NULL REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            LinkedUtc TEXT NOT NULL
        );
        CREATE INDEX IX_OperationalReceiptLinks_Case ON OperationalReceiptLinks(CaseId);
        -- Reserved for explicit, version-specific BLG confirmations. Never seed from heuristic matching.
        CREATE TABLE OperationalBlgLinks (
            BlgRowId INTEGER PRIMARY KEY REFERENCES BlgReturnRows(Id) ON DELETE RESTRICT,
            CaseId INTEGER NOT NULL REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            ConfirmedUtc TEXT NOT NULL,
            Evidence TEXT NOT NULL CHECK(length(trim(Evidence))>0)
        );
        CREATE INDEX IX_OperationalBlgLinks_Case ON OperationalBlgLinks(CaseId);
        CREATE TABLE OperationalCaseEvents (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            CaseId INTEGER NOT NULL REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            RecordedUtc TEXT NOT NULL,
            EventType TEXT NOT NULL,
            ReceiptId INTEGER NULL REFERENCES WarehouseReceipts(Id) ON DELETE RESTRICT,
            Detail TEXT NOT NULL
        );
        CREATE INDEX IX_OperationalCaseEvents_Case ON OperationalCaseEvents(CaseId,Id);
        CREATE TRIGGER TR_OperationalCases_Created AFTER INSERT ON OperationalCases BEGIN
            INSERT INTO OperationalCaseEvents(CaseId,RecordedUtc,EventType,Detail)
            VALUES(NEW.Id,strftime('%Y-%m-%dT%H:%M:%fZ','now'),'CaseCreated',
                CASE WHEN NEW.RegisterId IS NOT NULL THEN 'Profil Vendor' ELSE 'Przyjęcie bez profilu' END);
        END;
        CREATE TRIGGER TR_OperationalReceiptLinks_Added AFTER INSERT ON OperationalReceiptLinks BEGIN
            INSERT INTO OperationalCaseEvents(CaseId,RecordedUtc,EventType,ReceiptId,Detail)
            VALUES(NEW.CaseId,strftime('%Y-%m-%dT%H:%M:%fZ','now'),'ReceiptLinked',NEW.ReceiptId,'Zachowano istniejące powiązanie źródłowe');
        END;
        INSERT INTO OperationalCases(RegisterId,CreatedUtc)
            SELECT Id,strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM ReturnRegister ORDER BY Id;
        INSERT INTO OperationalCases(OriginReceiptId,CreatedUtc)
            SELECT Id,strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM WarehouseReceipts WHERE RegisterId IS NULL ORDER BY Id;
        INSERT INTO OperationalReceiptLinks(ReceiptId,CaseId,LinkedUtc)
            SELECT w.Id,c.Id,strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM WarehouseReceipts w
            JOIN OperationalCases c ON c.RegisterId=w.RegisterId OR c.OriginReceiptId=w.Id;
        -- Same transaction as existing services, including a rollback of the original receipt on error.
        CREATE TRIGGER TR_OperationalCases_Vendor AFTER INSERT ON ReturnRegister BEGIN
            INSERT INTO OperationalCases(RegisterId,CreatedUtc)
            VALUES(NEW.Id,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
        END;
        CREATE TRIGGER TR_OperationalCases_Receipt AFTER INSERT ON WarehouseReceipts BEGIN
            INSERT INTO OperationalCases(OriginReceiptId,CreatedUtc)
                SELECT NEW.Id,strftime('%Y-%m-%dT%H:%M:%fZ','now') WHERE NEW.RegisterId IS NULL;
            INSERT INTO OperationalReceiptLinks(ReceiptId,CaseId,LinkedUtc)
                VALUES(NEW.Id,(SELECT Id FROM OperationalCases WHERE RegisterId=NEW.RegisterId OR OriginReceiptId=NEW.Id),
                    strftime('%Y-%m-%dT%H:%M:%fZ','now'));
        END;
        -- A source-only candidate, not an accepted operational link. Market conflicts block the suggestion.
        CREATE INDEX IX_ReturnRegister_OperationalVret ON ReturnRegister(Vret,VendorCode);
        CREATE VIEW OperationalActiveBlgCandidates AS
            SELECT b.Id AS BlgRowId,b.ImportId,b.RowNumber,b.Vret,b.VendorCode,b.Market,b.Tracking,b.Product,
                count(r.Id) AS CandidateCount,
                CASE WHEN count(r.Id)=1 AND max(CASE WHEN b.Market IN ('DE','FR','BE','SE','NL','PL','UK','ES','IT')
                       AND b.Market=r.Market THEN 1 ELSE 0 END)=1 THEN max(c.Id) END AS CandidateCaseId,
                l.CaseId AS ConfirmedCaseId
            FROM BlgReturnRows b
            LEFT JOIN ReturnRegister r ON substr(b.Vret,1,4)='VRET' AND length(b.Vret)>4 AND b.VendorCode<>''
                AND r.Vret=b.Vret AND r.VendorCode=b.VendorCode
            LEFT JOIN OperationalCases c ON c.RegisterId=r.Id
            LEFT JOIN OperationalBlgLinks l ON l.BlgRowId=b.Id
            WHERE b.ImportId=(SELECT max(Id) FROM BlgReturnImports)
            GROUP BY b.Id;
        PRAGMA user_version=8;
        """;

    // ARC-020: confirmation of late Vendor data; source rows remain immutable.
    public const string UpgradeVersion8To9 = """
        ALTER TABLE OperationalCases ADD COLUMN SupersededByCaseId INTEGER NULL REFERENCES OperationalCases(Id) ON DELETE RESTRICT;
        CREATE TABLE OperationalVendorConfirmations (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            CaseId INTEGER NOT NULL REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            ReceiptId INTEGER NULL UNIQUE REFERENCES WarehouseReceipts(Id) ON DELETE RESTRICT,
            BlgRowId INTEGER NULL UNIQUE REFERENCES BlgReturnRows(Id) ON DELETE RESTRICT,
            SnapshotId INTEGER NOT NULL REFERENCES RegisterSnapshots(Id) ON DELETE RESTRICT,
            ConfirmedUtc TEXT NOT NULL,
            Evidence TEXT NOT NULL CHECK(json_valid(Evidence)),
            CHECK((ReceiptId IS NULL)<>(BlgRowId IS NULL))
        );
        CREATE VIEW OperationalReceiptVendor AS
            SELECT w.Id,w.Tracking,w.Vret AS OriginalVret,coalesce(nullif(json_extract(vc.Evidence,'$.Vret'),''),nullif(w.Vret,''),v.Vret,'') AS Vret,
                   c.RegisterId,c.Id AS CaseId,w.SavedUtc,
                   CASE WHEN vc.Id IS NULL THEN w.SourceStatus WHEN c.Stage='Verified' THEN 'Powiązano z Vendor' ELSE 'Powiązano z Vendor – do weryfikacji' END AS SourceStatus,w.Note
            FROM WarehouseReceipts w JOIN OperationalReceiptLinks l ON l.ReceiptId=w.Id
            JOIN OperationalCases c ON c.Id=l.CaseId LEFT JOIN ReturnRegister v ON v.Id=c.RegisterId
            LEFT JOIN OperationalVendorConfirmations vc ON vc.ReceiptId=w.Id;
        CREATE VIEW OperationalReceiptLineVendor AS
            SELECT p.Id,p.ReceiptId,p.Ean,p.Product,p.MaterialCode,
                coalesce(nullif(p.PurchaseOrder,''),(SELECT json_extract(m.value,'$.PO') FROM json_each(vc.Evidence,'$.LineMatches') m WHERE json_extract(m.value,'$.Id')=p.Id LIMIT 1),'') AS PurchaseOrder,
                p.Expected,p.Received,p.Condition
            FROM WarehouseReceiptLines p LEFT JOIN OperationalVendorConfirmations vc ON vc.ReceiptId=p.ReceiptId;
        CREATE VIEW OperationalBlgVendor AS
            SELECT b.Id,b.ImportId,b.RowNumber,b.ReturnDate,b.Tracking,
                coalesce(nullif(json_extract(vc.Evidence,'$.Vret'),''),b.Vret) AS Vret,
                CASE WHEN vc.Id IS NULL THEN b.VendorRaw ELSE json_extract(vc.Evidence,'$.Vendor')||' ('||json_extract(vc.Evidence,'$.Market')||')' END AS VendorRaw,
                coalesce(json_extract(vc.Evidence,'$.Vendor'),b.VendorCode) AS VendorCode,
                coalesce(json_extract(vc.Evidence,'$.Market'),b.Market) AS Market,
                coalesce(nullif(b.PurchaseOrder,''),json_extract(vc.Evidence,'$.LineMatches[0].PO'),'') AS PurchaseOrder,
                b.Product,b.Quantity,b.WorkStatus,b.RawJson,b.WarningsJson,b.NeedsReview,b.SearchText
            FROM BlgReturnRows b LEFT JOIN OperationalVendorConfirmations vc ON vc.BlgRowId=b.Id;
        CREATE VIEW OperationalPendingVendorLinks AS
            WITH latest AS MATERIALIZED (
                SELECT c.Id AS CaseId,c.Revision,r.Id AS RegisterId,r.Vret,r.VendorCode,r.Market,s.Id AS SnapshotId,s.ProfileJson
                FROM OperationalCases c JOIN ReturnRegister r ON r.Id=c.RegisterId
                JOIN RegisterSnapshots s ON s.Id=(SELECT max(Id) FROM RegisterSnapshots WHERE RegisterId=r.Id)
                WHERE c.SupersededByCaseId IS NULL
            ), tracks AS MATERIALIZED (
                SELECT CaseId,upper(trim(json_extract(t.value,'$.TrackingId'))) AS Tracking FROM latest,json_each(ProfileJson,'$.Tracking') t
                UNION
                SELECT CaseId,upper(trim(json_extract(i.value,'$.Fields.TrackingNumber'))) FROM latest,json_each(ProfileJson,'$.Items') f,json_each(f.value,'$.Rows') i
            ), sources AS MATERIALIZED (
                SELECT 'ARC' AS Source,w.Id AS SourceId,w.Tracking,w.Vret,'' AS VendorCode,'' AS Market
                FROM WarehouseReceipts w JOIN OperationalReceiptLinks l ON l.ReceiptId=w.Id
                JOIN OperationalCases c ON c.Id=l.CaseId WHERE c.RegisterId IS NULL AND c.SupersededByCaseId IS NULL
                UNION ALL
                SELECT 'Excel',b.Id,b.Tracking,b.Vret,b.VendorCode,b.Market
                FROM BlgReturnRows b LEFT JOIN OperationalBlgLinks l ON l.BlgRowId=b.Id
                WHERE b.ImportId=(SELECT max(Id) FROM BlgReturnImports) AND l.BlgRowId IS NULL
                  AND (trim(b.Vret)='' OR trim(b.VendorCode)='' OR trim(b.Market)='' OR trim(b.PurchaseOrder)='')
            )
            SELECT a.Source,a.SourceId,count(*) AS CandidateCount,
                CASE WHEN count(*)=1 AND max(CASE WHEN l.Market IN ('DE','FR','BE','SE','NL','PL','UK','ES','IT')
                    AND substr(l.Vret,1,4)='VRET' AND length(l.Vret)>4
                    AND (trim(a.Vret)='' OR upper(trim(a.Vret))=l.Vret)
                    AND (trim(a.VendorCode)='' OR upper(trim(a.VendorCode))=l.VendorCode)
                    AND (trim(a.Market)='' OR upper(trim(a.Market))=l.Market) THEN 1 ELSE 0 END)=1 THEN max(l.CaseId) END AS CandidateCaseId
            FROM sources a JOIN tracks t ON t.Tracking=upper(trim(a.Tracking)) AND t.Tracking<>''
            JOIN latest l ON l.CaseId=t.CaseId GROUP BY a.Source,a.SourceId;
        PRAGMA user_version=9;
        """;
    public const string UpgradeVersion9To10 = """
        CREATE TABLE OperationalVendorTransfers (
            CaseId INTEGER PRIMARY KEY REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            SnapshotId INTEGER NOT NULL REFERENCES RegisterSnapshots(Id) ON DELETE RESTRICT,
            AddedUtc TEXT NOT NULL
        );
        CREATE VIEW OperationalLatestProfiles AS
            SELECT o.Id AS CaseId,o.RegisterId,o.Stage,o.Revision,o.CreatedUtc,r.Vret,r.ReturnId,r.VendorCode,r.Market,r.Declared,r.Items,r.QuantityStatus,r.SourceStatus,r.SearchText,s.Id AS SnapshotId,s.ProfileJson,r.SourceChangedUtc
            FROM OperationalCases o JOIN ReturnRegister r ON r.Id=o.RegisterId
            JOIN RegisterSnapshots s ON s.Id=(SELECT max(Id) FROM RegisterSnapshots WHERE RegisterId=r.Id)
            WHERE o.SupersededByCaseId IS NULL;
        CREATE VIEW OperationalProfileTracks AS
            SELECT CaseId,upper(trim(json_extract(t.value,'$.TrackingId'))) AS Tracking FROM OperationalLatestProfiles,json_each(ProfileJson,'$.Tracking') t
            WHERE trim(coalesce(json_extract(t.value,'$.TrackingId'),''))<>''
            UNION
            SELECT CaseId,upper(trim(json_extract(i.value,'$.Fields.TrackingNumber'))) FROM OperationalLatestProfiles,json_each(ProfileJson,'$.Items') f,json_each(f.value,'$.Rows') i
            WHERE trim(coalesce(json_extract(i.value,'$.Fields.TrackingNumber'),''))<>'';
        CREATE VIEW OperationalCaseFacts AS
            WITH active_excel AS MATERIALIZED (SELECT * FROM OperationalBlgVendor WHERE ImportId=(SELECT max(Id) FROM BlgReturnImports)),
            tracks AS MATERIALIZED (SELECT * FROM OperationalProfileTracks),
            receipt_stats AS (SELECT l.CaseId,count(DISTINCT w.Id) AS ReceiptCount,coalesce(sum(p.Received),0) AS Received,coalesce(max(w.Id),0) AS LastReceipt
                FROM OperationalReceiptLinks l JOIN WarehouseReceipts w ON w.Id=l.ReceiptId LEFT JOIN WarehouseReceiptLines p ON p.ReceiptId=w.Id GROUP BY l.CaseId),
            excel_matches AS (SELECT p.CaseId,e.Id FROM OperationalLatestProfiles p JOIN active_excel e ON e.Vret=p.Vret AND trim(p.Vret)<>'' 
                UNION SELECT t.CaseId,e.Id FROM tracks t JOIN active_excel e ON upper(trim(e.Tracking))=t.Tracking
                UNION SELECT l.CaseId,e.Id FROM OperationalBlgLinks l JOIN active_excel e ON e.Id=l.BlgRowId),
            receipt_candidates AS (SELECT t.CaseId,l.ReceiptId FROM tracks t JOIN WarehouseReceipts w ON upper(trim(w.Tracking))=t.Tracking JOIN OperationalReceiptLinks l ON l.ReceiptId=w.Id WHERE l.CaseId<>t.CaseId
                UNION SELECT p.CaseId,w.Id FROM OperationalLatestProfiles p JOIN WarehouseReceipts w ON trim(p.Vret)<>'' AND upper(trim(w.Vret))=p.Vret JOIN OperationalReceiptLinks l ON l.ReceiptId=w.Id WHERE l.CaseId<>p.CaseId)
            SELECT o.Id AS CaseId,o.RegisterId,o.Stage,o.Revision,o.CreatedUtc,coalesce(p.Vret,w.Vret,'') AS Vret,coalesce(p.ReturnId,'') AS ReturnId,coalesce(p.VendorCode,'') AS VendorCode,coalesce(p.Market,'') AS Market,p.Declared,p.Items,coalesce(p.QuantityStatus,'') AS QuantityStatus,coalesce(p.SourceStatus,'') AS SourceStatus,p.SnapshotId,
                coalesce(p.SearchText,'') AS SearchText,coalesce(p.SourceChangedUtc,w.SavedUtc,o.CreatedUtc) AS EntryDate,
                coalesce(rs.ReceiptCount,0) AS ReceiptCount,CASE WHEN rs.ReceiptCount>0 THEN rs.Received END AS Received,coalesce(rs.LastReceipt,0) AS LastReceipt,
                (SELECT count(*) FROM excel_matches e WHERE e.CaseId=o.Id) AS ExcelCount,
                (SELECT count(*) FROM receipt_candidates e WHERE e.CaseId=o.Id) AS CandidateReceipts,
                (SELECT count(*) FROM OperationalPendingVendorLinks q WHERE q.Source='ARC' AND q.SourceId=o.OriginReceiptId) AS PendingReceipt,
                tr.AddedUtc AS TransferredUtc,
                coalesce((SELECT group_concat(Tracking,' / ') FROM (SELECT Tracking FROM tracks WHERE CaseId=o.Id UNION SELECT upper(trim(w2.Tracking)) FROM OperationalReceiptLinks l JOIN WarehouseReceipts w2 ON w2.Id=l.ReceiptId WHERE l.CaseId=o.Id)), '') AS Tracking,
                coalesce((SELECT group_concat(Product,' / ') FROM (SELECT DISTINCT json_extract(i.value,'$.Fields.Product') AS Product FROM json_each(p.ProfileJson,'$.Items') f,json_each(f.value,'$.Rows') i UNION SELECT DISTINCT x.Product FROM OperationalReceiptLinks l JOIN WarehouseReceiptLines x ON x.ReceiptId=l.ReceiptId WHERE l.CaseId=o.Id)), '') AS Products
            FROM OperationalCases o LEFT JOIN OperationalLatestProfiles p ON p.CaseId=o.Id LEFT JOIN WarehouseReceipts w ON w.Id=o.OriginReceiptId LEFT JOIN receipt_stats rs ON rs.CaseId=o.Id LEFT JOIN OperationalVendorTransfers tr ON tr.CaseId=o.Id
            WHERE o.SupersededByCaseId IS NULL;
        CREATE VIEW OperationalQueue AS
            SELECT f.*,CASE
                WHEN RegisterId IS NULL THEN CASE WHEN PendingReceipt>0 THEN 'ConfirmVendor' ELSE 'WaitingVendor' END
                WHEN SnapshotId IS NULL OR Market NOT IN ('DE','FR','BE','SE','NL','PL','UK','ES','IT') OR substr(Vret,1,4)<>'VRET' OR length(Vret)<=4 OR instr(Vret,',')>0 OR CandidateReceipts>0 OR EXISTS(SELECT 1 FROM OperationalLatestProfiles p WHERE p.CaseId<>f.CaseId AND p.Vret=f.Vret AND p.VendorCode=f.VendorCode) THEN 'Review'
                WHEN ReceiptCount>0 THEN CASE WHEN Stage='Verified' THEN 'Verified' ELSE 'Review' END
                WHEN ExcelCount>0 THEN 'Review'
                WHEN TransferredUtc IS NOT NULL THEN 'WaitingReceipt'
                ELSE 'NewVendor' END AS EffectiveStage
            FROM OperationalCaseFacts f;

        PRAGMA user_version=10;
        """;
    public const string UpgradeVersion10To11 = """
        CREATE TABLE OperationalDisputes (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            CaseId INTEGER NOT NULL REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            SnapshotId INTEGER NOT NULL REFERENCES RegisterSnapshots(Id) ON DELETE RESTRICT,
            Market TEXT NOT NULL CHECK(Market IN ('DE','FR','BE','SE','NL','PL','UK','ES','IT')),
            VendorCode TEXT NOT NULL,
            CreatedUtc TEXT NOT NULL,
            Evidence TEXT NOT NULL CHECK(json_valid(Evidence)),
            Note TEXT NOT NULL,
            Status TEXT NOT NULL DEFAULT 'Pending' CHECK(Status IN ('Pending','Sent','Closed')),
            Number TEXT NULL,
            UpdatedUtc TEXT NOT NULL,
            CHECK(Status='Pending' OR length(trim(coalesce(Number,'')))>0)
        );
        CREATE UNIQUE INDEX IX_OperationalDisputes_Open ON OperationalDisputes(CaseId) WHERE Status<>'Closed';
        CREATE UNIQUE INDEX IX_OperationalDisputes_Number ON OperationalDisputes(Market,VendorCode,Number) WHERE Number IS NOT NULL;
        ALTER TABLE OperationalDisputes ADD COLUMN Resolution TEXT NULL;
        DROP VIEW OperationalQueue;
        CREATE VIEW OperationalQueue AS
            SELECT f.*,CASE
                WHEN EXISTS(SELECT 1 FROM OperationalDisputes d WHERE d.CaseId=f.CaseId AND d.Status='Sent') THEN 'DisputeSent'
                WHEN EXISTS(SELECT 1 FROM OperationalDisputes d WHERE d.CaseId=f.CaseId AND d.Status='Pending') THEN 'DisputePending'
                WHEN RegisterId IS NULL THEN CASE WHEN PendingReceipt>0 THEN 'ConfirmVendor' ELSE 'WaitingVendor' END
                WHEN SnapshotId IS NULL OR Market NOT IN ('DE','FR','BE','SE','NL','PL','UK','ES','IT') OR substr(Vret,1,4)<>'VRET' OR length(Vret)<=4 OR instr(Vret,',')>0 OR CandidateReceipts>0 OR EXISTS(SELECT 1 FROM OperationalLatestProfiles p WHERE p.CaseId<>f.CaseId AND p.Vret=f.Vret AND p.VendorCode=f.VendorCode) THEN 'Review'
                WHEN ReceiptCount>0 THEN CASE WHEN Stage='Verified' THEN 'Verified' ELSE 'Review' END
                WHEN ExcelCount>0 THEN 'Review'
                WHEN TransferredUtc IS NOT NULL THEN 'WaitingReceipt'
                ELSE 'NewVendor' END AS EffectiveStage
            FROM OperationalCaseFacts f;

        PRAGMA user_version=11;
        """;
    public const string UpgradeVersion11To12 = """
        CREATE TABLE OperationalVerifications (
            CaseId INTEGER PRIMARY KEY REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            SnapshotId INTEGER NOT NULL REFERENCES RegisterSnapshots(Id) ON DELETE RESTRICT,
            VerifiedUtc TEXT NOT NULL,
            Fingerprint TEXT NOT NULL,
            LastReceipt INTEGER NOT NULL,
            ExcelImportId INTEGER NOT NULL,
            Evidence TEXT NOT NULL CHECK(json_valid(Evidence))
        );

        PRAGMA user_version=12;
        """;
    public const string UpgradeVersion12To13 = """
        CREATE TABLE OperationalCorrections (
            CaseId INTEGER PRIMARY KEY REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            SnapshotId INTEGER NOT NULL REFERENCES RegisterSnapshots(Id) ON DELETE RESTRICT,
            Market TEXT NOT NULL,
            VendorCode TEXT NOT NULL,
            Fingerprint TEXT NOT NULL,
            LastReceipt INTEGER NOT NULL,
            ExcelImportId INTEGER NOT NULL,
            PreparedUtc TEXT NOT NULL,
            Evidence TEXT NOT NULL CHECK(json_valid(Evidence)),
            Number TEXT NULL,
            IssuedUtc TEXT NULL,
            CHECK((Number IS NULL)=(IssuedUtc IS NULL)),
            CHECK(Number IS NULL OR length(trim(Number))>0)
        );
        CREATE UNIQUE INDEX IX_OperationalCorrections_Number ON OperationalCorrections(Number) WHERE Number IS NOT NULL;
        DROP VIEW OperationalQueue;
        CREATE VIEW OperationalQueue AS
            SELECT f.*,CASE
                WHEN EXISTS(SELECT 1 FROM OperationalCorrections k WHERE k.CaseId=f.CaseId AND k.Number IS NOT NULL) THEN 'CorrectionIssued'
                WHEN EXISTS(SELECT 1 FROM OperationalDisputes d WHERE d.CaseId=f.CaseId AND d.Status='Sent') THEN 'DisputeSent'
                WHEN EXISTS(SELECT 1 FROM OperationalDisputes d WHERE d.CaseId=f.CaseId AND d.Status='Pending') THEN 'DisputePending'
                WHEN EXISTS(SELECT 1 FROM OperationalCorrections k WHERE k.CaseId=f.CaseId AND k.Number IS NULL AND k.SnapshotId=f.SnapshotId AND k.LastReceipt=f.LastReceipt AND k.ExcelImportId=(SELECT coalesce(max(Id),0) FROM BlgReturnImports) AND f.CandidateReceipts=0 AND f.ExcelCount=0) THEN 'CorrectionReady'
                WHEN RegisterId IS NULL THEN CASE WHEN PendingReceipt>0 THEN 'ConfirmVendor' ELSE 'WaitingVendor' END
                WHEN SnapshotId IS NULL OR Market NOT IN ('DE','FR','BE','SE','NL','PL','UK','ES','IT') OR substr(Vret,1,4)<>'VRET' OR length(Vret)<=4 OR instr(Vret,',')>0 OR CandidateReceipts>0 OR EXISTS(SELECT 1 FROM OperationalLatestProfiles p WHERE p.CaseId<>f.CaseId AND p.Vret=f.Vret AND p.VendorCode=f.VendorCode) THEN 'Review'
                WHEN ReceiptCount>0 THEN CASE WHEN Stage='Verified' THEN 'Verified' ELSE 'Review' END
                WHEN ExcelCount>0 THEN 'Review'
                WHEN TransferredUtc IS NOT NULL THEN 'WaitingReceipt'
                ELSE 'NewVendor' END AS EffectiveStage
            FROM OperationalCaseFacts f;

        PRAGMA user_version=13;
        """;
    public const string UpgradeVersion13To14 = """
        CREATE TABLE OperationalExcelReconciliations (
            CaseId INTEGER PRIMARY KEY REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            SnapshotId INTEGER NOT NULL REFERENCES RegisterSnapshots(Id) ON DELETE RESTRICT,
            LastReceipt INTEGER NOT NULL,
            ExcelImportId INTEGER NOT NULL REFERENCES BlgReturnImports(Id) ON DELETE RESTRICT,
            ExcelCount INTEGER NOT NULL CHECK(ExcelCount>0),
            ConfirmedUtc TEXT NOT NULL,
            Evidence TEXT NOT NULL CHECK(json_valid(Evidence))
        );
        CREATE VIEW OperationalWorkflowFresh AS
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM RegisterSyncRuns) OR
                EXISTS(SELECT 1 FROM RegisterSyncRuns WHERE Id=(SELECT max(Id) FROM RegisterSyncRuns) AND PendingImports>0) OR
                EXISTS(SELECT 1 FROM NormalizationRuns WHERE julianday(CompletedUtc)>julianday((SELECT SourceCheckedAt FROM RegisterSyncRuns ORDER BY Id DESC LIMIT 1))) OR
                EXISTS(SELECT 1 FROM ImportRuns WHERE Status='Imported' AND julianday(CompletedUtc)>julianday((SELECT SourceCheckedAt FROM RegisterSyncRuns ORDER BY Id DESC LIMIT 1))) THEN 0 ELSE 1 END AS IsFresh;
        DROP VIEW OperationalQueue;
        DROP VIEW OperationalCaseFacts;
        CREATE VIEW OperationalCaseFacts AS
            WITH active_excel AS MATERIALIZED (SELECT * FROM OperationalBlgVendor WHERE ImportId=(SELECT max(Id) FROM BlgReturnImports)),
            tracks AS MATERIALIZED (SELECT * FROM OperationalProfileTracks),
            pending AS MATERIALIZED (SELECT * FROM OperationalPendingVendorLinks),
            receipt_stats AS (SELECT l.CaseId,count(DISTINCT w.Id) AS ReceiptCount,coalesce(sum(p.Received),0) AS Received,coalesce(max(w.Id),0) AS LastReceipt
                FROM OperationalReceiptLinks l JOIN WarehouseReceipts w ON w.Id=l.ReceiptId LEFT JOIN WarehouseReceiptLines p ON p.ReceiptId=w.Id GROUP BY l.CaseId),
            excel_matches AS (SELECT p.CaseId,e.Id FROM OperationalLatestProfiles p JOIN active_excel e ON e.Vret=p.Vret AND trim(p.Vret)<>'' 
                UNION SELECT t.CaseId,e.Id FROM tracks t JOIN active_excel e ON upper(trim(e.Tracking))=t.Tracking
                UNION SELECT l.CaseId,e.Id FROM OperationalBlgLinks l JOIN active_excel e ON e.Id=l.BlgRowId),
            receipt_candidates AS (SELECT t.CaseId,l.ReceiptId FROM tracks t JOIN WarehouseReceipts w ON upper(trim(w.Tracking))=t.Tracking JOIN OperationalReceiptLinks l ON l.ReceiptId=w.Id WHERE l.CaseId<>t.CaseId
                UNION SELECT p.CaseId,w.Id FROM OperationalLatestProfiles p JOIN WarehouseReceipts w ON trim(p.Vret)<>'' AND upper(trim(w.Vret))=p.Vret JOIN OperationalReceiptLinks l ON l.ReceiptId=w.Id WHERE l.CaseId<>p.CaseId)
            SELECT o.Id AS CaseId,o.RegisterId,o.Stage,o.Revision,o.CreatedUtc,coalesce(p.Vret,w.Vret,'') AS Vret,coalesce(p.ReturnId,'') AS ReturnId,coalesce(p.VendorCode,'') AS VendorCode,coalesce(p.Market,'') AS Market,p.Declared,p.Items,coalesce(p.QuantityStatus,'') AS QuantityStatus,coalesce(p.SourceStatus,'') AS SourceStatus,p.SnapshotId,
                coalesce(p.SearchText,'') AS SearchText,coalesce(p.SourceChangedUtc,w.SavedUtc,o.CreatedUtc) AS EntryDate,
                coalesce(rs.ReceiptCount,0) AS ReceiptCount,CASE WHEN rs.ReceiptCount>0 THEN rs.Received END AS Received,coalesce(rs.LastReceipt,0) AS LastReceipt,
                (SELECT count(*) FROM excel_matches e WHERE e.CaseId=o.Id) AS ExcelCount,
                (SELECT count(*) FROM receipt_candidates e WHERE e.CaseId=o.Id) AS CandidateReceipts,
                (SELECT count(*) FROM pending q WHERE q.Source='ARC' AND q.SourceId=o.OriginReceiptId) AS PendingReceipt,
                tr.AddedUtc AS TransferredUtc,
                coalesce((SELECT group_concat(Tracking,' / ') FROM (SELECT Tracking FROM tracks WHERE CaseId=o.Id UNION SELECT upper(trim(w2.Tracking)) FROM OperationalReceiptLinks l JOIN WarehouseReceipts w2 ON w2.Id=l.ReceiptId WHERE l.CaseId=o.Id)), '') AS Tracking,
                coalesce((SELECT group_concat(Product,' / ') FROM (SELECT DISTINCT json_extract(i.value,'$.Fields.Product') AS Product FROM json_each(p.ProfileJson,'$.Items') f,json_each(f.value,'$.Rows') i UNION SELECT DISTINCT x.Product FROM OperationalReceiptLinks l JOIN WarehouseReceiptLines x ON x.ReceiptId=l.ReceiptId WHERE l.CaseId=o.Id)), '') AS Products
            FROM OperationalCases o LEFT JOIN OperationalLatestProfiles p ON p.CaseId=o.Id LEFT JOIN WarehouseReceipts w ON w.Id=o.OriginReceiptId LEFT JOIN receipt_stats rs ON rs.CaseId=o.Id LEFT JOIN OperationalVendorTransfers tr ON tr.CaseId=o.Id
            WHERE o.SupersededByCaseId IS NULL;
        CREATE VIEW OperationalQueue AS
            WITH pending AS MATERIALIZED (SELECT * FROM OperationalPendingVendorLinks),
            facts AS MATERIALIZED (SELECT * FROM OperationalCaseFacts),
            context AS (SELECT coalesce(max(Id),0) AS ExcelId,(SELECT IsFresh FROM OperationalWorkflowFresh) AS Fresh FROM BlgReturnImports)
            SELECT f.*,CASE
                WHEN k.Number IS NOT NULL THEN CASE WHEN k.SnapshotId<>f.SnapshotId OR k.LastReceipt<>f.LastReceipt THEN 'PostCorrectionReview' ELSE 'CorrectionIssued' END
                WHEN EXISTS(SELECT 1 FROM OperationalDisputes d WHERE d.CaseId=f.CaseId AND d.Status='Sent') THEN 'DisputeSent'
                WHEN EXISTS(SELECT 1 FROM OperationalDisputes d WHERE d.CaseId=f.CaseId AND d.Status='Pending') THEN 'DisputePending'
                WHEN k.CaseId IS NOT NULL AND k.Number IS NULL AND k.SnapshotId=f.SnapshotId AND k.LastReceipt=f.LastReceipt AND k.ExcelImportId=x.ExcelId AND f.CandidateReceipts=0 AND (f.ExcelCount=0 OR EXISTS(SELECT 1 FROM OperationalExcelReconciliations e WHERE e.CaseId=f.CaseId AND e.SnapshotId=f.SnapshotId AND e.LastReceipt=f.LastReceipt AND e.ExcelImportId=x.ExcelId AND e.ExcelCount=f.ExcelCount)) AND x.Fresh=1 THEN 'CorrectionReady'
                WHEN f.RegisterId IS NULL THEN CASE WHEN EXISTS(SELECT 1 FROM pending p JOIN OperationalReceiptLinks l ON p.Source='ARC' AND p.SourceId=l.ReceiptId WHERE l.CaseId=f.CaseId AND p.CandidateCaseId IS NOT NULL) THEN 'ConfirmVendor' WHEN f.PendingReceipt>0 THEN 'Review' ELSE 'WaitingVendor' END
                WHEN f.SnapshotId IS NULL OR f.Market NOT IN ('DE','FR','BE','SE','NL','PL','UK','ES','IT') OR substr(f.Vret,1,4)<>'VRET' OR length(f.Vret)<=4 OR instr(f.Vret,',')>0 OR EXISTS(SELECT 1 FROM OperationalLatestProfiles p WHERE p.CaseId<>f.CaseId AND p.Vret=f.Vret AND p.VendorCode=f.VendorCode) THEN 'Review'
                WHEN f.ReceiptCount=0 AND f.TransferredUtc IS NULL AND EXISTS(SELECT 1 FROM pending p WHERE p.Source='ARC' AND p.CandidateCaseId=f.CaseId) THEN 'CandidateShadow'
                WHEN EXISTS(SELECT 1 FROM pending p WHERE p.Source='Excel' AND p.CandidateCaseId=f.CaseId) THEN 'ConfirmVendor'
                WHEN f.CandidateReceipts>0 THEN 'Review'
                WHEN f.ReceiptCount>0 THEN CASE WHEN v.SnapshotId=f.SnapshotId AND v.LastReceipt=f.LastReceipt AND v.ExcelImportId=x.ExcelId AND (f.ExcelCount=0 OR EXISTS(SELECT 1 FROM OperationalExcelReconciliations e WHERE e.CaseId=f.CaseId AND e.SnapshotId=f.SnapshotId AND e.LastReceipt=f.LastReceipt AND e.ExcelImportId=x.ExcelId AND e.ExcelCount=f.ExcelCount)) AND x.Fresh=1 AND k.CaseId IS NULL THEN 'Verified' ELSE 'Review' END
                WHEN f.ExcelCount>0 THEN 'Review'
                WHEN f.TransferredUtc IS NOT NULL THEN 'WaitingReceipt'
                ELSE 'NewVendor' END AS EffectiveStage
            FROM facts f CROSS JOIN context x LEFT JOIN OperationalCorrections k ON k.CaseId=f.CaseId LEFT JOIN OperationalVerifications v ON v.CaseId=f.CaseId;

        PRAGMA user_version=14;
        """;

    public const string UpgradeVersion14To15 = """
        CREATE TABLE ArcDeliveryChecks (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            CaseId INTEGER NOT NULL REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            ShipmentId TEXT NOT NULL, Tracking TEXT NOT NULL,
            SnapshotId INTEGER NOT NULL REFERENCES RegisterSnapshots(Id) ON DELETE RESTRICT,
            CheckedUtc TEXT NOT NULL, Status TEXT NOT NULL CHECK(Status IN ('Do kontroli','W drodze','Doręczono wg przewoźnika','Nie doręczono wg przewoźnika','Brak danych')),
            FollowUp TEXT NULL, PodReference TEXT NOT NULL, Note TEXT NOT NULL
        );
        CREATE INDEX IX_ArcDeliveryChecks_Key ON ArcDeliveryChecks(CaseId,ShipmentId,Tracking,Id DESC);
        CREATE TABLE ArcInventoryRuns (Id INTEGER PRIMARY KEY AUTOINCREMENT, SavedUtc TEXT NOT NULL, Note TEXT NOT NULL);
        CREATE TABLE ArcInventoryLines (
            RunId INTEGER NOT NULL REFERENCES ArcInventoryRuns(Id) ON DELETE RESTRICT,
            LineId INTEGER NOT NULL REFERENCES WarehouseReceiptLines(Id) ON DELETE RESTRICT,
            CaseId INTEGER NOT NULL REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            Product TEXT NOT NULL,Ean TEXT NOT NULL,MaterialCode TEXT NOT NULL,Tracking TEXT NOT NULL,
            Expected INTEGER NOT NULL CHECK(Expected>0), Counted INTEGER NOT NULL CHECK(Counted>=0), Note TEXT NOT NULL,
            PRIMARY KEY(RunId,LineId), CHECK(Expected=Counted OR length(trim(Note))>0)
        );
        CREATE TABLE ArcFinanceEntries (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, CaseId INTEGER NOT NULL REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            Kind TEXT NOT NULL CHECK(Kind IN ('Source','Planned','Issued','Claim','Recovered')),
            Currency TEXT NOT NULL CHECK(length(Currency)=3), AmountMinor INTEGER NOT NULL CHECK(AmountMinor>=0),
            Document TEXT NOT NULL CHECK(length(trim(Document))>0), DocumentDate TEXT NOT NULL,
            Evidence TEXT NOT NULL CHECK(length(trim(Evidence))>0), SavedUtc TEXT NOT NULL,
            UNIQUE(CaseId,Kind,Currency,Document)
        );
        CREATE INDEX IX_ArcFinanceEntries_Date ON ArcFinanceEntries(DocumentDate,Kind,Currency);
        CREATE TABLE ArcLocalPreferences (Id INTEGER PRIMARY KEY CHECK(Id=1), WarningDays INTEGER NOT NULL CHECK(WarningDays BETWEEN 1 AND 365), UrgentDays INTEGER NOT NULL CHECK(UrgentDays BETWEEN WarningDays AND 365));
        INSERT INTO ArcLocalPreferences VALUES(1,7,14);
        CREATE INDEX IX_ArcSearch_Tracking ON BlgReturnRows(ImportId,Tracking);
        CREATE INDEX IX_ArcSearch_Vret ON BlgReturnRows(ImportId,Vret);
        CREATE TABLE ArcPipelineRuns (Id INTEGER PRIMARY KEY AUTOINCREMENT, StartedUtc TEXT NOT NULL, FinishedUtc TEXT NULL, Status TEXT NOT NULL CHECK(Status IN ('Running','Completed','Failed')));
        CREATE TABLE ArcPipelineSteps (Id INTEGER PRIMARY KEY AUTOINCREMENT, RunId INTEGER NOT NULL REFERENCES ArcPipelineRuns(Id) ON DELETE RESTRICT, RecordedUtc TEXT NOT NULL, Stage TEXT NOT NULL, Report TEXT NOT NULL, Result TEXT NOT NULL, Error INTEGER NOT NULL CHECK(Error IN (0,1)), Warning INTEGER NOT NULL CHECK(Warning IN (0,1)));
        CREATE INDEX IX_ArcPipelineSteps_Run ON ArcPipelineSteps(RunId,Id);
        ALTER TABLE OperationalCorrections ADD COLUMN DocumentDate TEXT NULL;
        CREATE TABLE ArcDocumentReferences (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, CaseId INTEGER NOT NULL REFERENCES OperationalCases(Id) ON DELETE RESTRICT,
            Kind TEXT NOT NULL, Reference TEXT NOT NULL CHECK(length(trim(Reference))>0), Note TEXT NOT NULL, SavedUtc TEXT NOT NULL,
            UNIQUE(CaseId,Kind,Reference)
        );
        CREATE TABLE ArcDisputeFollowups (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, DisputeId INTEGER NOT NULL REFERENCES OperationalDisputes(Id) ON DELETE RESTRICT,
            RecordedUtc TEXT NOT NULL, Kind TEXT NOT NULL, FollowUp TEXT NULL, Response TEXT NOT NULL, Outcome TEXT NOT NULL, Evidence TEXT NOT NULL
        );
        CREATE INDEX IX_ArcDisputeFollowups_D ON ArcDisputeFollowups(DisputeId,Id DESC);
        PRAGMA user_version=15;
        """;
}
