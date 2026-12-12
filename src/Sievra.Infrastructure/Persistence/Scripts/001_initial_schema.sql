-- =============================================================================
-- Sievra — DB-First SQLite Schema Bootstrap
-- Script:  001_initial_schema.sql
-- Version: PRAGMA user_version = 1
-- Engine:  SQLite 3 (EF Core 10 + Microsoft.Data.Sqlite)
-- =============================================================================
-- EXECUTION CONTRACT (enforced by DatabaseInitializer & SqlitePragmaInterceptor):
--   1. Bootstrap (DatabaseInitializer.cs):
--        - Run PRAGMA journal_mode = WAL outside any transaction
--        - Run PRAGMA foreign_keys = ON before starting the transaction
--        - Read PRAGMA user_version and apply this script only when version < 1
--        - Wrap execution of this script + PRAGMA user_version = 1 inside an
--          explicit BEGIN IMMEDIATE ... COMMIT transaction (ROLLBACK on error)
--      NOTE: Do NOT embed BEGIN/COMMIT, PRAGMA journal_mode, or PRAGMA
--            user_version inside this file.
--   2. Per-Connection Pragmas (SqlitePragmaInterceptor.cs):
--        - PRAGMA foreign_keys = ON
--        - PRAGMA busy_timeout = 5000
--        - PRAGMA synchronous = NORMAL
--   3. EF Core 10 SQLite Type Mapping:
--        - Guid     -> TEXT
--        - DateTime -> TEXT (ISO-8601 UTC)
--        - bool     -> INTEGER (0 or 1)
--        - long/int -> INTEGER
--   4. Security Boundary:
--        - Never store passwords, OAuth tokens, or encryption keys in SQLite.
--          Secrets live exclusively in DPAPI-encrypted rclone.conf.
-- =============================================================================

-- -----------------------------------------------------------------------------
-- 1. StorageRemotes
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS StorageRemotes (
    Id                   TEXT    NOT NULL PRIMARY KEY,
    DisplayName          TEXT    NOT NULL,
    RcloneRemoteName     TEXT    NOT NULL,
    BaseRcloneRemoteName TEXT    NULL,
    CryptSubPath         TEXT    NULL,
    ProviderType         TEXT    NOT NULL,
    HostDisplay          TEXT    NULL,
    SupportsQuota        INTEGER NOT NULL DEFAULT 1,
    QuotaTotalBytes      INTEGER NULL,
    QuotaUsedBytes       INTEGER NULL,
    IsEncrypted          INTEGER NOT NULL DEFAULT 0,
    Status               TEXT    NOT NULL DEFAULT 'Connected',
    LastError            TEXT    NULL,
    LastCheckedUtc       TEXT    NULL,
    CreatedUtc           TEXT    NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),

    CONSTRAINT CK_StorageRemotes_Id               CHECK (length(trim(Id)) > 0),
    CONSTRAINT CK_StorageRemotes_DisplayName      CHECK (length(trim(DisplayName)) > 0),
    CONSTRAINT CK_StorageRemotes_RcloneRemoteName CHECK (length(trim(RcloneRemoteName)) > 0),
    CONSTRAINT CK_StorageRemotes_ProviderType     CHECK (length(trim(ProviderType)) > 0),
    CONSTRAINT CK_StorageRemotes_SupportsQuota    CHECK (SupportsQuota IN (0, 1)),
    CONSTRAINT CK_StorageRemotes_IsEncrypted      CHECK (IsEncrypted IN (0, 1)),
    CONSTRAINT CK_StorageRemotes_Status           CHECK (length(trim(Status)) > 0),
    CONSTRAINT CK_StorageRemotes_CreatedUtc       CHECK (length(trim(CreatedUtc)) > 0)
);

CREATE UNIQUE INDEX IF NOT EXISTS IX_StorageRemotes_RcloneRemoteName
    ON StorageRemotes (RcloneRemoteName);

-- -----------------------------------------------------------------------------
-- 2. SyncPairs
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS SyncPairs (
    Id                     TEXT    NOT NULL PRIMARY KEY,
    StorageRemoteId        TEXT    NOT NULL,
    Name                   TEXT    NOT NULL,
    LocalPath              TEXT    NOT NULL COLLATE NOCASE,
    RemoteSubPath          TEXT    NOT NULL DEFAULT '',
    Direction              TEXT    NOT NULL DEFAULT 'bisync',
    ConflictPolicy         TEXT    NOT NULL DEFAULT 'none',
    InitialResyncMode      TEXT    NOT NULL DEFAULT 'newer',
    AutoWatchIgnoreFiles   INTEGER NOT NULL DEFAULT 1,
    EnabledIgnoreTypesJson TEXT    NOT NULL DEFAULT '[".gitignore",".dockerignore",".eslintignore",".prettierignore",".npmignore",".gdignore"]',
    SyncIntervalMinutes    INTEGER NOT NULL DEFAULT 15,
    IsEnabled              INTEGER NOT NULL DEFAULT 1,
    IsPaused               INTEGER NOT NULL DEFAULT 0,
    RequiresResync         INTEGER NOT NULL DEFAULT 1,
    SavedFilterHash        TEXT    NULL,
    LastStatus             TEXT    NOT NULL DEFAULT 'Pending',
    LastError              TEXT    NULL,
    LastSyncedUtc          TEXT    NULL,
    CreatedUtc             TEXT    NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),

    CONSTRAINT FK_SyncPairs_StorageRemotes_StorageRemoteId
        FOREIGN KEY (StorageRemoteId) REFERENCES StorageRemotes (Id)
        ON DELETE RESTRICT,

    CONSTRAINT CK_SyncPairs_Id                     CHECK (length(trim(Id)) > 0),
    CONSTRAINT CK_SyncPairs_StorageRemoteId        CHECK (length(trim(StorageRemoteId)) > 0),
    CONSTRAINT CK_SyncPairs_Name                   CHECK (length(trim(Name)) > 0),
    CONSTRAINT CK_SyncPairs_LocalPath              CHECK (length(trim(LocalPath)) > 0),
    CONSTRAINT CK_SyncPairs_Direction              CHECK (Direction IN ('bisync', 'upload-copy', 'upload-mirror', 'download-copy', 'download-mirror')),
    CONSTRAINT CK_SyncPairs_ConflictPolicy         CHECK (ConflictPolicy IN ('none', 'newer', 'larger', 'path1')),
    CONSTRAINT CK_SyncPairs_InitialResyncMode      CHECK (InitialResyncMode IN ('path1', 'path2', 'newer')),
    CONSTRAINT CK_SyncPairs_AutoWatchIgnoreFiles   CHECK (AutoWatchIgnoreFiles IN (0, 1)),
    CONSTRAINT CK_SyncPairs_EnabledIgnoreTypesJson CHECK (length(trim(EnabledIgnoreTypesJson)) > 0),
    CONSTRAINT CK_SyncPairs_SyncIntervalMinutes    CHECK (SyncIntervalMinutes >= 0),
    CONSTRAINT CK_SyncPairs_IsEnabled              CHECK (IsEnabled IN (0, 1)),
    CONSTRAINT CK_SyncPairs_IsPaused               CHECK (IsPaused IN (0, 1)),
    CONSTRAINT CK_SyncPairs_RequiresResync         CHECK (RequiresResync IN (0, 1)),
    CONSTRAINT CK_SyncPairs_LastStatus             CHECK (length(trim(LastStatus)) > 0),
    CONSTRAINT CK_SyncPairs_CreatedUtc             CHECK (length(trim(CreatedUtc)) > 0)
);

CREATE UNIQUE INDEX IF NOT EXISTS IX_SyncPairs_LocalPath
    ON SyncPairs (LocalPath COLLATE NOCASE);

CREATE INDEX IF NOT EXISTS IX_SyncPairs_StorageRemoteId
    ON SyncPairs (StorageRemoteId);

-- -----------------------------------------------------------------------------
-- 3. IgnoreRules
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS IgnoreRules (
    Id         TEXT    NOT NULL PRIMARY KEY,
    SyncPairId TEXT    NOT NULL,
    Pattern    TEXT    NOT NULL,
    Source     TEXT    NOT NULL DEFAULT 'Manual',
    IsActive   INTEGER NOT NULL DEFAULT 1,

    CONSTRAINT FK_IgnoreRules_SyncPairs_SyncPairId
        FOREIGN KEY (SyncPairId) REFERENCES SyncPairs (Id)
        ON DELETE CASCADE,

    CONSTRAINT CK_IgnoreRules_Id         CHECK (length(trim(Id)) > 0),
    CONSTRAINT CK_IgnoreRules_SyncPairId CHECK (length(trim(SyncPairId)) > 0),
    CONSTRAINT CK_IgnoreRules_Pattern    CHECK (length(trim(Pattern)) > 0),
    CONSTRAINT CK_IgnoreRules_Source     CHECK (Source IN ('Preset', 'Manual')),
    CONSTRAINT CK_IgnoreRules_IsActive   CHECK (IsActive IN (0, 1))
);

CREATE INDEX IF NOT EXISTS IX_IgnoreRules_SyncPairId
    ON IgnoreRules (SyncPairId);

-- -----------------------------------------------------------------------------
-- 4. SyncLogs
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS SyncLogs (
    Id               TEXT    NOT NULL PRIMARY KEY,
    SyncPairId       TEXT    NOT NULL,
    Direction        TEXT    NOT NULL,
    IsResync         INTEGER NOT NULL DEFAULT 0,
    StartedUtc       TEXT    NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
    FinishedUtc      TEXT    NULL,
    Status           TEXT    NOT NULL,
    FilesTransferred INTEGER NOT NULL DEFAULT 0,
    BytesTransferred INTEGER NOT NULL DEFAULT 0,
    Message          TEXT    NULL,

    CONSTRAINT FK_SyncLogs_SyncPairs_SyncPairId
        FOREIGN KEY (SyncPairId) REFERENCES SyncPairs (Id)
        ON DELETE CASCADE,

    CONSTRAINT CK_SyncLogs_Id               CHECK (length(trim(Id)) > 0),
    CONSTRAINT CK_SyncLogs_SyncPairId       CHECK (length(trim(SyncPairId)) > 0),
    CONSTRAINT CK_SyncLogs_Direction        CHECK (Direction IN ('bisync', 'upload-copy', 'upload-mirror', 'download-copy', 'download-mirror')),
    CONSTRAINT CK_SyncLogs_IsResync         CHECK (IsResync IN (0, 1)),
    CONSTRAINT CK_SyncLogs_StartedUtc       CHECK (length(trim(StartedUtc)) > 0),
    CONSTRAINT CK_SyncLogs_Status           CHECK (length(trim(Status)) > 0),
    CONSTRAINT CK_SyncLogs_FilesTransferred CHECK (FilesTransferred >= 0),
    CONSTRAINT CK_SyncLogs_BytesTransferred CHECK (BytesTransferred >= 0)
);

CREATE INDEX IF NOT EXISTS IX_SyncLogs_SyncPairId_StartedUtc
    ON SyncLogs (SyncPairId, StartedUtc DESC);
