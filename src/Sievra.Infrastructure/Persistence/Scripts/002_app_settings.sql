-- =============================================================================
-- Sievra — DB-First SQLite Schema Migration
-- Script:  002_app_settings.sql
-- Version: PRAGMA user_version = 2
-- Engine:  SQLite 3 (EF Core 10 + Microsoft.Data.Sqlite)
-- =============================================================================
-- EXECUTION CONTRACT (enforced by DatabaseInitializer & SqlitePragmaInterceptor):
--   1. Bootstrap (DatabaseInitializer.cs):
--        - Read PRAGMA user_version and apply this script only when version < 2
--        - Wrap execution of this script + PRAGMA user_version = 2 inside an
--          explicit BEGIN IMMEDIATE ... COMMIT transaction (ROLLBACK on error)
--      NOTE: Do NOT embed BEGIN/COMMIT, PRAGMA journal_mode, or PRAGMA
--            user_version inside this file.
--   2. EF Core 10 SQLite Type Mapping:
--        - string   -> TEXT
--        - DateTime -> TEXT (ISO-8601 UTC via UtcDateTimeConverter)
--   3. Security Boundary:
--        - Store only non-secret UI/desktop preferences (e.g. minimize_to_tray,
--          start_with_windows, start_maximized). Never store passwords,
--          OAuth tokens, or encryption keys in AppSettings.
-- =============================================================================

-- -----------------------------------------------------------------------------
-- 1. AppSettings
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS AppSettings (
    Key        TEXT NOT NULL PRIMARY KEY,
    Value      TEXT NOT NULL,
    UpdatedUtc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),

    CONSTRAINT CK_AppSettings_Key        CHECK (length(trim(Key)) > 0),
    CONSTRAINT CK_AppSettings_UpdatedUtc CHECK (length(trim(UpdatedUtc)) > 0)
);
