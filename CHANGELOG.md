# Changelog

All notable changes to **Sievra** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.7] - 2026-12-25

### Security
- **Bounded OAuth2 sidecar stream capture (`RcloneOAuthService`):** Replaced unbounded `ReadToEndAsync` calls on `rclone authorize` stdout/stderr with `ReadBoundedStreamAsync` (256 KiB cap, UTF-16 surrogate-safe, and EOF draining to prevent child pipe deadlocks) plus clean task observation on cancellation/timeout.
- **Least-privilege release CI & 40-char SHA pinning (`.github/workflows/release-windows.yml`):** Reduced top-level workflow `permissions` from `contents: write` to `contents: read`, isolated GitHub Release publishing into a dedicated `publish-release` job (`contents: write`), pinned the `publish-release` .NET SDK to `10.0.404` matching `global.json`, and pinned all 9 GitHub Actions (`checkout`, `setup-dotnet`, `setup-node`, `cache`, `upload-artifact`, `download-artifact`) to full 40-character commit SHAs.

### Changed
- Added unit test `RcloneOAuthService_ReadBoundedStreamAsync_CapsOversizedOutputAndDrainsToEof` in `tests/Sievra.Tests/RcloneIntegrationHardeningTests.cs` (expanding the suite to **199/199** passing tests) and bumped `ApplicationDisplayVersion` to `1.0.7` (`ApplicationVersion` `7`).

## [1.0.6] - 2026-12-19

### Changed
- **Replaced legacy PayPal support links with Ko-fi & Trakteer:**
  - Updated GitHub repository sponsor configuration (`.github/FUNDING.yml`) to `ko_fi: kevinap29` and `custom: ['https://trakteer.id/kevinap29']`.
  - Replaced the PayPal badge and support section in `README.md` (plus external link references in `PRIVACY.md` and `docs/Sievra-Architecture.md`) with **Ko-fi** (Global) and **Trakteer** (Indonesia).
  - Replaced `SievraConstants.Support.PayPalDonateUrl` with `KoFiUrl` and `TrakteerUrl` in `Sievra.Contracts`.
  - Updated the sidebar footer (`MainLayout.razor`) and **About & Third-Party Licenses** modal (`AboutLicensesModal.razor`) with separate **Ko-fi** and **Trakteer** action buttons, per-provider loading state, and rebuilt offline Tailwind CSS (`wwwroot/css/app.css`).
  - Updated `ExternalLinkValidatorTests` to validate both `KoFiUrl` and `TrakteerUrl` under strict HTTPS rules.

## [1.0.5] - 2026-12-14

### Fixed
- **Prevented `rclone rcd` bisync concurrency panic:** Serialized `bisync` job execution inside `SyncQueueWorker` via `_bisyncExecutionLock` (`SemaphoreSlim(1, 1)`) while preserving bounded parallel execution (`MaxConcurrentJobs = 2`) for one-way `copy`/`sync` jobs and mixed bisync + one-way runs.
- **Bumped pinned bundled `rclone` (`scripts/fetch-rclone.ps1`) to `v1.71.0`:** Adopts upstream stable `bisync` (promoted from beta to stable) including fixes for concurrent RC bisync runs and RC job stats (`speed`/`eta`).
- **Auto-cleaned stale `*.lck` files after mid-session sidecar crash:** `RcloneDaemonService.CleanupProcessOnCrashAsync` now waits for process exit and removes orphaned `*.lck` files in `bisync-workdir` (via shared `SievraRuntimeBootstrapper.CleanupStaleBisyncLockFiles`, skipping symlinks and preserving `.lst` baselines) before watchdog restarts `rclone rcd`.
- **Enriched generic `"bisync aborted"` errors & auto-promoted missing listings to `ResyncRequired`:** `SyncQueueWorker.EnrichBisyncFailure` now surfaces the specific `[rclone]` error line (such as missing prior `Path1`/`Path2` listings or `Safety abort: too many deletes`) and automatically marks pairs with missing baseline listings as `ResyncRequired` so the `Run --resync` action appears immediately.
- **Explicit `"maxDelete": 50` on `/sync/bisync` RC & dry-run CLI payloads:** Prevents `rclone`'s RC endpoint from zero-initializing `maxDelete` to `0%` and aborting bisync on normal single-file deletions.

## [1.0.4] - 2026-12-13

### Added
- **Windows Daily-Driver Desktop Lifecycle (`Sievra.App`):**
  - Single-instance guard (`Local\Sievra.Desktop.SingleInstance.v1`) that restores and focuses the existing window on duplicate launch instead of spawning duplicate `rclone rcd` sidecars.
  - Native Win32 System Tray (`Shell_NotifyIconW`, zero extra NuGet packages) with Minimize-to-Tray (`AppWindow.Closing` intercept), context menu (`Open Sievra`, dynamic `Pause All Syncs` / `Resume All Syncs`, `Preferences...`, `Quit Sievra`), Explorer restart recovery (`TaskbarCreated`), and tray balloon alerts for Sync Conflicts, `--resync` Required, and Sync Errors while hidden.
  - **Start with Windows** registration (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run\Sievra` with `--autostart` silent tray launch).
  - **Auto-Maximized on Launch** (`OverlappedPresenter.Maximize()`) on normal startup while preserving title bar and Windows taskbar.
  - Windows Sleep/Resume grace period (`WM_POWERBROADCAST` → 30-second watchdog grace + watcher refresh) to prevent false sidecar restarts on wake.
- **Persistent App Preferences (`002_app_settings.sql`, `PRAGMA user_version = 2`):**
  - DB-first SQLite `AppSettings` table, `GetAppPreferencesQuery` / `UpdateAppPreferencesCommand`, and compact `AppPreferencesModal` triggered from the sidebar footer.
- **Scrubbed Rolling File Logs & Crash Diagnostics:**
  - `RollingFileLogWriter` mirroring sanitized `DaemonLogBuffer` entries to `%LocalAppData%\Sievra\logs\` (capped at 5 files × 2 MB), global unhandled exception logging, and **Open Logs Folder** actions in `DaemonLogsPage` & `AppPreferencesModal`.
- **Dry-Run Preview (`--dry-run`):**
  - Isolated Job-Object-bound `RcloneDryRunService` (`--dry-run --use-json-log --log-level NOTICE`, `RCLONE_CONFIG_PASS` strictly via env) and `RunDryRunPreviewHandler`.
  - `DryRunPreviewModal` accessible on demand from `SyncPairsPage`, before `--resync` confirmation, and for `Mirror` sync pairs, displaying KPI counts, destructive delete warnings, searchable/filterable change tables (capped at 500 items with full counters), and direct `Proceed` action.
- **Conflict Resolution UI (`/conflicts`):**
  - `ConflictFileNameParser`, `GetSyncConflictsHandler`, and `ResolveConflictHandler` (`KeepVariant` atomic backup+replace, `KeepOriginal`, `DeleteVariant`) with strict path-containment and anti-symlink (`ReparsePoint`) guards.
  - Dedicated `ConflictsPage` with sidebar live conflict badge, Base vs. `.conflictN` size/timestamp comparison (`Newer`/`Larger` highlights), `Open Folder` via `explorer.exe`, and confirmation dialogs.
- **Global Pause/Resume All & Explorer Shortcuts:**
  - `TogglePauseAllSyncPairsCommand` shared between the System Tray menu and `SyncPairsPage`, plus `Open in Explorer` (`IShellExplorerService`) shortcuts.
- **Optional Real-Binary E2E Test Suite:**
  - `[Trait("Category", "E2E")]` `RcloneFilterE2ETests` (`SIEVRA_RUN_RCLONE_E2E=1 dotnet test --filter Category=E2E`) locking `GitignoreToRcloneCompiler` and `RcloneDryRunService` against real bundled `rclone.exe`.

### Changed
- Added `"Running"` spinner badge mapping in `StatusBadge.razor`.
- Added vertical scroll parity (`h-full min-h-0`) to `DestinationsPage.razor` and `IgnoreRulesPage.razor`.
- Safe ref-counted disposal of `WatchedPairState._ignoreRefreshLock` in `FileWatcherCoordinator`.
- Polished `README.md` release/platform badges and synced `docs/Sievra-Architecture.md` shipped vs. Phase 2 roadmap.

### Fixed
- Stripped raw ANSI color escape codes (`\x1B[...m`) from rclone error messages and logs (`DaemonLogBuffer`, `RollingFileLogWriter`, `RcloneRcClient`, `RcloneDryRunService`, `RcloneEncryptionPromptDriver`, `SyncQueueWorker`) so UI error banners stay clean and readable.
- Auto-cleaned stale `*.lck` files in `bisync-workdir` during startup crash recovery (`SievraRuntimeBootstrapper`, strictly before starting `rclone rcd`, skipping symlinks and preserving `.lst` listings).
- Added safe 1-time stale lock auto-recovery when the user explicitly confirms `Run --resync` (`SyncQueueWorker`, strictly verifying `.lck` path containment inside `bisync-workdir` and rejecting reparse points).

## [1.0.3] - 2026-12-13

### Added
- Bounded parallel sync execution (`MaxConcurrentJobs = 2`) with per-pair mutual exclusion and follow-up trigger coalescing (`SyncQueueWorker`).
- Filter compilation snapshot caching (5s TTL + file stamps) and compiled `Regex` caching (`GitignoreToRcloneCompiler`).
- Post-bisync `.conflict<N>` file detection honoring compiled pair ignore rules and shared conflict regex across `SyncQueueWorker` and `DiskExplorerService`.
- Multi-transfer progress UI parity (`ActiveTransfers`) across `MainLayout`, `DaemonLogsPage`, and `SyncPairsPage`, plus vertical scrolling for Sync Run History.
- Rclone RC `/core/stats-delete` cleanup and final `/core/stats` read before job finalization.
- Bisync `--max-lock 15m` lock-expiration safety for crash resilience.

### Fixed
- Startup crash recovery for sync pairs stuck in `Syncing` and incomplete `SyncLogs` (`SievraRuntimeBootstrapper`).
- Watcher feedback loop suppression during local-mutating syncs (`bisync` / `download_*`), nested ignore file watching, and debounce CTS disposal races (`FileWatcherCoordinator`).
- Watchdog exponential backoff (5 attempts), 2-failure ping tolerance, early cancellation on `StopAsync`, and Windows Job Object binding for `rclone authorize` (`RcloneDaemonService`, `RcloneOAuthService`).
- Mid-sync pause/delete/direction-switch races (`_startingPairCts`, `EntityState.Detached` checks, preserving `Paused` and `RequiresResync` on mid-sync bisync switch), full queue drain on worker stop, and watcher lifecycle sync on daemon toggle.
- Local/USB direct OS probe in `TestRemoteConnectionHandler` (avoiding false 200 OK from rclone local `/operations/fsinfo` when unplugged).
- Local/USB self-overlap and cross-pair destination overlap guards, `RemoteSubPath` drive-escape/traversal blocking, Windows drive-root (`E:\`) normalization, SMB host trimming, and invalid path validation.
- In-progress sync logs recorded as `Running` (rendered as `Syncing` badge) instead of `Failed`.

## [1.0.2] - 2026-12-12

### Fixed
- Prompt-synchronized UTF-8 no-BOM stdin exchange for `rclone config encryption set` (`RcloneEncryptionPromptDriver`) and strict `RCLONE_ENCRYPT_V0:` header verification.
- Switched sidecar health check & watchdog to `/rc/noopauth`, fixed AB-BA shutdown deadlock, and sanitized startup error diagnostics.
- Sent exact `Content-Type: application/json` (without `; charset=utf-8` or BOM) with `UseProxy = false` loopback handler and safe JSON `ValueKind` guards in `RcloneRcClient`.
- Fixed `.gitignore → rclone` filter compiler parity (removed broken `**/` prefix, dual file+directory rules for unslashed patterns, nested ignore file discovery & reverse precedence, Windows `_filter.IgnoreCase = true`).
- Optimized Windows release CI workflow (`PublishReadyToRun=false`, `en-US`/`id-ID` localization trimming, NuGet/rclone/vpk caching).

## [1.0.1] - 2026-12-12

### Added
- Initial public open-source release of **Sievra** under GNU GPL-3.0 (`v1.0.0` / `v1.0.1`).
- `.NET 10 MAUI Blazor Hybrid` Windows desktop client (`net10.0-windows10.0.19041.0`, Unpackaged `win-x64`) with offline Tailwind CSS v4, native Razor SVG icons, Light & Dark mode, and Velopack installer/auto-update pipeline.
- Isolated `rclone rcd` sidecar with dynamic localhost port, per-session HTTP Basic Auth, DPAPI-protected encrypted `rclone.conf`, and Windows Job Object lifecycle.
- Google Drive (OAuth2), NAS SMB, and Local/USB destination management, local Disk Explorer, Smart `.gitignore` filter compiler + live path tester, `FileSystemWatcher` + periodic sync scheduler, and SQLite DB-first (`PRAGMA user_version`) persistence.
