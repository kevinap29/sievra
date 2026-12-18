# Architecture Documentation: Sievra (.NET 10 MAUI Blazor Hybrid) — v2.0

> **Document Status:** Revised & Implementation-Ready Blueprint (v2.0)  
> **Primary Target:** Windows Desktop (`net10.0-windows10.0.19041.0`, Unpackaged)  
> **Scope:** Full v2.0 architecture specification covering strict layer boundaries, `rclone rcd` security, EF Core 10 + SQLite DB-first compatibility, accurate `.gitignore → rclone` filtering, Velopack installer/auto-update packaging, and the **Phase 1 (MVP)** vs. **Phase 2 (Pro)** roadmap.

This document specifies the architecture of **Sievra**—a local-first Windows desktop graphical client for browsing local disks and managing 2-way or 1-way file synchronization across multiple backup destinations (**Google Drive, NAS SMB/SFTP/WebDAV, S3/Cloudflare R2, and External HDD/USB drives**) using an isolated `rclone rcd` sidecar, featuring **Auto-Detect `.gitignore`** (*smart filtering*), **Windows DPAPI** credential isolation, and optional *Zero-Knowledge* encryption (`rclone crypt`, Phase 2).

---

## 1. Product Identity, Tech Stack & Phased Roadmap

### Identity & Core Stack
* **Product Name:** **Sievra** (*Sieve* + *-ra* — automatically filters out build/dependency clutter such as `node_modules`, `bin`, and `obj` so only clean source data is synchronized).
* **Visual Identity:** **Teal–Emerald** palette (`#0D9488` / `#10B981`), **Light & Dark Mode**, offline CSS/fonts, and native Razor SVG icons based on **Lucide Icons** (100% offline, zero CDN links, and zero JS DOM mutation via `lucide.createIcons()`).
* **Runtime & UI Host:** **.NET 10** (pinned via `global.json`), **.NET MAUI Blazor Hybrid** (`WindowsPackageType=None` / Unpackaged) for full local disk access, `FileSystemWatcher`, and isolated `rclone` sidecar management.
* **Architecture:** **Vertical Slice Architecture (VSA)** + thin `Sievra.Contracts` library so `Sievra.UI` is prevented at compile time from accessing `AppDbContext`, `rclone`, or `ProtectedData`.
* **Messaging / Decoupling:** Custom **Mediator** using cached generic wrappers (no per-call `MethodInfo.Invoke`, preserving original stack traces/exceptions) with `IPipelineBehavior<,>` and `Result<T>`.
* **Database:** **Entity Framework Core 10 + SQLite** via **`IDbContextFactory<AppDbContext>`** (safe for concurrent UI and background worker access), WAL mode + per-connection pragma interceptor (`busy_timeout=5000`, `foreign_keys=ON`, `synchronous=NORMAL`), and **DB-First idempotent SQL bootstrap scripts** tracked via `PRAGMA user_version` (retaining EF Core 10 & LINQ for all application queries/CRUD without EF Code-First Migrations overhead).
* **Sync Engine:** **Bundled isolated `rclone.exe` sidecar** inside the application directory (`tools/rclone/rclone.exe`, minimum `v1.67+`), launched as `rclone rcd` on a **dynamic free port (`127.0.0.1:<free-port>`)** with **per-session random HTTP Basic Auth** (`RCLONE_RC_USER`/`RCLONE_RC_PASS`), encrypted config at `%LocalAppData%\Sievra\rclone.conf` (master key protected by **Windows DPAPI**), and process lifecycle bound to a **Windows Job Object**.
* **Packaging & Auto-Update:** **Velopack** (`DISABLE_XAML_GENERATED_MAIN` + `Platforms/Windows/Program.cs` running `VelopackApp.Build().Run()`, `IAppUpdateService`, GitHub Releases delta updates).
* **Solution Orchestrator:** Modern **`.slnx`** (.NET XML Solution).

### Phased Implementation Roadmap (Shipped v1.0.x vs. Phase 2)

| Area | Shipped — v1.0.0–v1.0.4 (Daily-Driver Desktop) | Phase 2 — Pro / Advanced (Planned) |
| :--- | :--- | :--- |
| **Destinations (Providers)** | 1. **Google Drive (OAuth2)** (+ optional custom Client ID/Secret)<br>2. **NAS SMB** (Host, Share, Port, User, Pass, Domain)<br>3. **Local / External USB Drive** (+ direct OS probe, `--check-access` / drive-presence guard, self & cross-pair anti-overlap) | 1. **S3 / Cloudflare R2 / MinIO** (Provider, Endpoint, Region, Bucket, Keys)<br>2. **NAS SFTP** (Password & SSH Key) & **WebDAV**<br>3. **OneDrive & Dropbox** (OAuth2)<br>4. In-place OAuth Re-authorize & SMB Credential Update |
| **Sync Modes & Safety** | `bisync` (2-Way with `--max-lock 15m`), `upload-copy`, `upload-mirror`, `download-copy`, `download-mirror` via `_async: true`, bounded parallel queue (`MaxConcurrentJobs = 2`), `/core/stats-delete` cleanup, and **Dry-Run Preview (`--dry-run`)** modal before `--resync`, `Mirror`, or on-demand sync | Live Bandwidth Limit (`--bwlimit`), advanced day/time scheduling |
| **Smart Ignore Engine** | Auto-detect **root & recursive nested** ignore files (`.gitignore`, `.dockerignore`, `.eslintignore`, `.prettierignore`, `.npmignore`, `.gdignore`, max depth 8, scoped under `/{relDir}/...`), Dev Presets, Custom Rules, `.gitignore → rclone` compiler honoring *first-match-wins* ordering + compiled regex & 5s snapshot cache, Live Path Filter Tester, SHA-256 hash change detection & `--resync` guard | Custom user-defined scan exclusion directories |
| **Zero-Knowledge Encryption** | DB columns & contracts ready (`IsEncrypted`, `BaseRcloneRemoteName`), UI toggle disabled until Recovery Key flow ships | Full **`rclone crypt`** with user passphrase input/generation + **mandatory Recovery Key Export & Confirmation** before activation |
| **Automation, Conflicts & Desktop** | Lazy-load `Disk Explorer`, `FileSystemWatcher` (loop-guarded, nested ignore watch) + 5s debounce + `Channel<SyncRequest>`, **Periodic Sync Scheduler**, **Conflict Resolution UI (`/conflicts`)** (Keep Original / Use Variant / Delete Variant / Open Explorer), **System Tray** (minimize-to-tray, `Open`/`Pause All`/`Preferences`/`Quit`, tray alerts), **Start with Windows (`--autostart`)**, **Auto-Maximized** launch, Single-Instance Guard, Sleep/Resume watchdog grace, and scrubbed rolling file logs (`%LocalAppData%\Sievra\logs\`) | On-demand async folder size calculator, silent background auto-update check |
| **UX & Hygiene** | Full Destination & Sync Pair CRUD, `AppSettings` (`PRAGMA user_version = 2`) + compact **App Preferences** modal, native WinUI 3 `FolderPicker` & Explorer launcher, First-Run Onboarding/Empty States, destructive Confirmation Dialogs, `About & Third-Party Licenses` (MIT `rclone`, ISC Lucide, MIT Velopack) | Dedicated full `/settings` page (Custom `rclone.exe` path, log retention policy, non-credential config export/import) |

---

## 2. Solution Structure (`.slnx`) & Dependency Boundaries

The solution is split into **6 projects under `src/` + 1 unit/integration test project under `tests/`**. Adding **`Sievra.Contracts`** breaks transitive references so `Sievra.UI` cannot access `AppDbContext`, `rclone`, or `ProtectedData` at compile time.

```text
Sievra/
├── global.json                              # Pins .NET 10 SDK deterministically
├── Sievra.slnx
├── Directory.Build.props                    # Nullable, ImplicitUsings, LangVersion
├── NuGet.Config                             # Clean nuget.org source
├── LICENSE                                  # GNU General Public License v3.0 (GPL-3.0)
├── PRIVACY.md                               # Local-first, zero-telemetry privacy policy
├── THIRD-PARTY-NOTICES.txt                  # MIT (rclone, Velopack), ISC (Lucide)
├── assets/
│   └── branding/                            # Master SVG, 120px & 512px PNG icons
├── scripts/
│   ├── fetch-rclone.ps1                     # Downloads pinned rclone.exe + SHA-256 verification
│   └── package-velopack.ps1                 # End-to-end Windows Velopack installer builder
├── docs/
│   ├── Sievra-Architecture.md
│   └── Google-Drive-Custom-OAuth-Guide.md
├── src/
│   ├── Sievra.Shared.Kernel/                # Custom Mediator, Result<T>, AppPaths, Clock
│   ├── Sievra.Contracts/                    # DTOs, Commands, Queries, Constants, Platform Interfaces
│   ├── Sievra.Infrastructure/               # EF Core 10 SQLite, SQL Scripts, Rclone Sidecar, DPAPI, Disk I/O, Watcher, Scheduler
│   ├── Sievra.Features/                     # Vertical Slice Handlers (DiskExplorer, Remotes, SyncPairs, IgnoreRules, SyncExecution)
│   ├── Sievra.UI/                           # Razor Class Library (Pages, Components, Offline Tailwind CSS, Razor SVG Icons)
│   └── Sievra.App/                          # .NET 10 MAUI Blazor Hybrid Host (Windows Unpackaged Composition Root)
└── tests/
    └── Sievra.Tests/                        # xUnit tests (Ignore Compiler, Mediator, Overlap Guard, SQLite Bootstrap, Security)
```

### Project Dependency Flow (Enforced by `.csproj`)

```text
                      ┌──────────────────────────┐
                      │        Sievra.App        │  (Composition Root / MAUI Host)
                      └──┬──────────┬─────────┬──┘
                         │          │         │
          ┌──────────────▼──┐  ┌────▼─────────▼──────────┐
          │    Sievra.UI    │  │     Sievra.Features     │  (Vertical Slice Handlers)
          └────────┬────────┘  └────┬───────────────┬────┘
                   │                │               │
                   │                │      ┌────────▼───────────────┐
                   │                │      │  Sievra.Infrastructure │  (EF Core, Rclone, DPAPI)
                   │                │      └────────┬───────────────┘
                   │                │               │
               ┌───▼────────────────▼───────────────▼───┐
               │            Sievra.Contracts            │  (DTOs, Commands, Queries)
               └────────────────────┬───────────────────┘
                                    │
               ┌────────────────────▼───────────────────┐
               │          Sievra.Shared.Kernel          │  (Mediator, Result<T>, AppPaths)
               └────────────────────────────────────────┘
```

### Solution File: `Sievra.slnx`

```xml
<Solution>
  <Folder Name="/src/">
    <Project Path="src/Sievra.Shared.Kernel/Sievra.Shared.Kernel.csproj" />
    <Project Path="src/Sievra.Contracts/Sievra.Contracts.csproj" />
    <Project Path="src/Sievra.Infrastructure/Sievra.Infrastructure.csproj" />
    <Project Path="src/Sievra.Features/Sievra.Features.csproj" />
    <Project Path="src/Sievra.UI/Sievra.UI.csproj" />
    <Project Path="src/Sievra.App/Sievra.App.csproj" />
  </Folder>
  <Folder Name="/tests/">
    <Project Path="tests/Sievra.Tests/Sievra.Tests.csproj" />
  </Folder>
</Solution>
```

---

## 3. Project-by-Project Breakdown (`.csproj`)

### A. `Sievra.Shared.Kernel` (Class Library — `net10.0`)

Contains core primitives (`Result`, `Result<T>`, `AppPaths`, `ISystemClock`) and the **Custom Mediator** with zero external dependencies beyond `Microsoft.Extensions.DependencyInjection.Abstractions`.

#### 1) `Result<T>` Primitives (`Primitives/Result.cs`)

```csharp
namespace Sievra.Shared.Kernel.Primitives;

public sealed record Error(string Code, string Message);

public class Result
{
    protected Result(bool isSuccess, Error? error)
    {
        IsSuccess = isSuccess;
        Error = error;
    }

    public bool IsSuccess { get; }
    public bool IsFailure => !IsSuccess;
    public Error? Error { get; }

    public static Result Success() => new(true, null);
    public static Result Failure(string code, string message) => new(false, new Error(code, message));
}

public sealed class Result<T> : Result
{
    private Result(T? value, bool isSuccess, Error? error) : base(isSuccess, error)
        => Value = value;

    public T? Value { get; }

    public static Result<T> Success(T value) => new(value, true, null);
    public new static Result<T> Failure(string code, string message) => new(default, false, new Error(code, message));
}
```

#### 2) Unified Application Paths (`Paths/AppPaths.cs`)
All application data, encrypted configuration, compiled filters, and `bisync-workdir` are consolidated under `%LocalAppData%\Sievra` (avoiding `FileSystem.AppDataDirectory` inconsistencies in unpackaged Windows apps):

```csharp
namespace Sievra.Shared.Kernel.Paths;

public sealed class AppPaths
{
    public string DataRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Sievra");

    public string DatabasePath => Path.Combine(DataRoot, "sievra.db");
    public string RcloneConfigPath => Path.Combine(DataRoot, "rclone.conf");
    public string MasterKeyPath => Path.Combine(DataRoot, "master.key");
    public string FiltersDir => Path.Combine(DataRoot, "filters");
    public string BisyncWorkDir => Path.Combine(DataRoot, "bisync-workdir");
    public string LogsDir => Path.Combine(DataRoot, "logs");
    public string BundledRclonePath => Path.Combine(AppContext.BaseDirectory, "tools", "rclone", "rclone.exe");

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(FiltersDir);
        Directory.CreateDirectory(BisyncWorkDir);
        Directory.CreateDirectory(LogsDir);
    }
}
```

#### 3) Custom Mediator Without `TargetInvocationException` (`Mediator/Mediator.cs`)
Uses a cached generic wrapper (`ConcurrentDictionary`) to eliminate per-call `MethodInfo.Invoke` overhead and prevent original handler exceptions from being wrapped in `TargetInvocationException`:

```csharp
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Sievra.Shared.Kernel.Mediator;

public interface IRequest<TResponse> { }

public interface IRequestHandler<in TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    Task<TResponse> HandleAsync(TRequest request, CancellationToken ct = default);
}

public interface IPipelineBehavior<in TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    Task<TResponse> HandleAsync(
        TRequest request,
        Func<Task<TResponse>> next,
        CancellationToken ct = default);
}

public interface IMediator
{
    Task<TResponse> SendAsync<TResponse>(IRequest<TResponse> request, CancellationToken ct = default);
}

internal abstract class RequestHandlerWrapper<TResponse>
{
    public abstract Task<TResponse> HandleAsync(
        object request,
        IServiceProvider serviceProvider,
        CancellationToken ct);
}

internal sealed class RequestHandlerWrapperImpl<TRequest, TResponse> : RequestHandlerWrapper<TResponse>
    where TRequest : IRequest<TResponse>
{
    public override Task<TResponse> HandleAsync(
        object request,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        var typedRequest = (TRequest)request;
        var handler = serviceProvider.GetRequiredService<IRequestHandler<TRequest, TResponse>>();
        var behaviors = serviceProvider.GetServices<IPipelineBehavior<TRequest, TResponse>>().Reverse().ToList();

        Func<Task<TResponse>> pipeline = () => handler.HandleAsync(typedRequest, ct);

        foreach (var behavior in behaviors)
        {
            var next = pipeline;
            pipeline = () => behavior.HandleAsync(typedRequest, next, ct);
        }

        return pipeline();
    }
}

public sealed class Mediator(IServiceProvider serviceProvider) : IMediator
{
    private static readonly ConcurrentDictionary<(Type RequestType, Type ResponseType), object> WrapperCache = new();

    public Task<TResponse> SendAsync<TResponse>(
        IRequest<TResponse> request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var key = (request.GetType(), typeof(TResponse));
        var wrapper = (RequestHandlerWrapper<TResponse>)WrapperCache.GetOrAdd(key, static k =>
        {
            var wrapperType = typeof(RequestHandlerWrapperImpl<,>).MakeGenericType(k.RequestType, k.ResponseType);
            return Activator.CreateInstance(wrapperType)!;
        });

        return wrapper.HandleAsync(request, serviceProvider, ct);
    }
}
```

> **Concurrency Note:** Background `Singleton` workers (such as `SyncQueueWorker` and `PeriodicSyncScheduler`) **must** create a fresh DI scope via `IServiceScopeFactory.CreateScope()` before dispatching through `IMediator.SendAsync(...)`.

---

### B. `Sievra.Contracts` (Class Library — `net10.0`)

Contains all public contracts shared between the UI and backend:
* `DiskExplorer/`: `DriveInfoDto`, `FileSystemEntryDto`, `DirectoryContentsDto`, `GetDrivesQuery`, `GetDirectoryContentsQuery`.
* `Remotes/`: `RemoteDto`, `RemoteFolderDto`, `OAuthTokenResultDto`, `AuthorizeGoogleDriveCommand`, `AddOAuthRemoteCommand`, `AddSmbRemoteCommand`, `AddLocalRemoteCommand`, `UpdateRemoteCommand`, `TestRemoteConnectionCommand`, `BrowseRemoteFoldersQuery`, `CreateRemoteFolderCommand`, `DeleteRemoteCommand` *(+ `AddS3RemoteCommand`, `AddSftpRemoteCommand`, `AddWebDavRemoteCommand` in Phase 2)*.
* `SyncPairs/`: `SyncPairDto`, `CreateSyncPairCommand`, `UpdateSyncPairCommand`, `TogglePauseSyncPairCommand`, `TogglePauseAllSyncPairsCommand`, `DeleteSyncPairCommand`, `GetSyncPairsQuery`.
* `IgnoreRules/`: `ConvertedRuleDto`, `DetectedIgnoreFileDto`, `CompiledFilterSnapshotDto`, `FolderIgnoreScanDto`, `PathTestResultDto`, `ScanFolderIgnoreFilesQuery`, `GetPairFilterSnapshotQuery`, `UpdateIgnoreRulesCommand`, `QuickToggleIgnoreItemCommand`, `TestFilterPathQuery`.
* `SyncExecution/`: `ActiveTransferDto`, `DaemonStatusDto`, `DaemonLogEntryDto`, `SyncLogSummaryDto`, `DryRunChangeItemDto`, `DryRunPreviewDto`, `RunDryRunPreviewCommand`, `TriggerSyncCommand`, `TriggerSyncAllCommand`, `StopSyncJobCommand`, `ToggleDaemonCommand`, `GetDaemonStatusQuery`, `GetDaemonLogsQuery`, `ClearDaemonLogsCommand`, `GetSyncHistoryQuery`.
* `Conflicts/`: `ConflictFileVariantDto`, `ConflictGroupDto`, `ConflictOverviewDto`, `GetSyncConflictsQuery`, `ResolveConflictCommand`.
* `Settings/`: `AppPreferencesDto`, `GetAppPreferencesQuery`, `UpdateAppPreferencesCommand`.
* `Platform/`: `IFolderPickerService`, `IDaemonStateNotifier`, `IAppUpdateService`, `AppUpdateStatusDto`, `UpdateFeedClassifier`, `IExternalLinkService`, `ExternalLinkValidator`, `IStartupRegistrationService`, `IShellExplorerService`, `ITrayNotificationService`, `IAppPreferencesRuntimeSync`.

---

### C. `Sievra.Infrastructure` (Class Library — `net10.0`)

Responsible for:
1. **Database (EF Core 10 + SQLite via `IDbContextFactory<AppDbContext>` + DB-First SQL Scripts):**
   - Safe for concurrent access across Blazor UI events and background workers.
   - Every opened connection automatically applies integrity and concurrency pragmas via `SqlitePragmaInterceptor`.
2. **Credential Security (`rclone.conf` + Windows DPAPI):**
   - `[SupportedOSPlatform("windows")]` for `ProtectedData`.
   - Explicit first-run `rclone.conf` encryption bootstrap (`rclone config encryption set`).
3. **Sidecar `rclone rcd` Manager & Job Object:**
   - Runs isolated `tools/rclone/rclone.exe` on a dynamic free port (`127.0.0.1:<free-port>`) with random per-session HTTP Basic Auth.
   - `/rc/noopauth` authenticated health watchdog + clean shutdown via `Window.Destroying` & Windows Job Object.
4. **Filter Compiler Engine (`.gitignore` → `rclone filters-file`):**
   - Accurate conversion reordering negations (`!`) to match `rclone`'s *first-match-wins* semantics, plus SHA-256 hashing.
5. **Disk Explorer Service, `FileSystemWatcher` + Debounce, `Channel<SyncRequest>` Worker & Periodic Sync Scheduler.**
6. **Daemon Log Ring Buffer + Scrubbed Rolling File Logs** (1,000-entry bounded in-memory buffer for the live `Daemon & Logs` console mirrored to `%LocalAppData%\Sievra\logs\` capped at 5 files × 2 MB, separate from SQLite `SyncLogs` run history) & **Isolated Dry-Run Runner** (`RcloneDryRunService` invoking Job-Object-bound `rclone.exe --dry-run --use-json-log`).

#### 1) EF Core 10 Entity Schema (`Persistence/Entities.cs`)

```csharp
namespace Sievra.Infrastructure.Persistence;

public sealed class StorageRemote
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string DisplayName { get; set; }           // e.g., "Primary Google Drive", "Synology NAS"
    public required string RcloneRemoteName { get; set; }      // active remote name in rclone.conf (crypt wrapper if encrypted)
    public string? BaseRcloneRemoteName { get; set; }          // underlying base remote if wrapped by crypt (Phase 2)
    public string? CryptSubPath { get; set; }                  // e.g., "SievraVault" (Phase 2)
    public required string ProviderType { get; set; }          // drive, smb, local (Phase 1); s3, sftp, webdav, onedrive, dropbox (Phase 2)
    public string? HostDisplay { get; set; }                   // e.g., "user@example.com" or "\\192.168.1.50\Backups"
    public bool SupportsQuota { get; set; } = true;            // false for S3/R2 so UI renders "Quota N/A"
    public long? QuotaTotalBytes { get; set; }
    public long? QuotaUsedBytes { get; set; }
    public bool IsEncrypted { get; set; }
    public string Status { get; set; } = "Connected";          // Connected, Disconnected, Error
    public string? LastError { get; set; }
    public DateTime? LastCheckedUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public List<SyncPair> SyncPairs { get; set; } = [];
}

public sealed class SyncPair
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StorageRemoteId { get; set; }
    public StorageRemote StorageRemote { get; set; } = null!;

    public required string Name { get; set; }
    public required string LocalPath { get; set; }
    public required string RemoteSubPath { get; set; }         // e.g., "Backup/Sievra"
    public string Direction { get; set; } = "bisync";          // bisync, upload-copy, upload-mirror, download-copy, download-mirror
    public string ConflictPolicy { get; set; } = "none";       // none, newer, larger, path1
    public string InitialResyncMode { get; set; } = "newer";   // path1, path2, newer
    public bool AutoWatchIgnoreFiles { get; set; } = true;
    public string EnabledIgnoreTypesJson { get; set; } =       // JSON array of active ignore file chips per pair
        """[".gitignore",".dockerignore",".eslintignore",".prettierignore",".npmignore",".gdignore"]""";
    public int SyncIntervalMinutes { get; set; } = 15;         // 0 = manual/watcher only, >0 = periodic remote pull
    public bool IsEnabled { get; set; } = true;
    public bool IsPaused { get; set; }
    public bool RequiresResync { get; set; } = true;
    public string? SavedFilterHash { get; set; }               // last successfully synced SHA-256 hash
    public string LastStatus { get; set; } = "Pending";        // Pending, Synced, Syncing, ResyncRequired, Paused, Error, Conflict
    public string? LastError { get; set; }
    public DateTime? LastSyncedUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public List<IgnoreRule> IgnoreRules { get; set; } = [];
    public List<SyncLog> Logs { get; set; } = [];
}

public sealed class IgnoreRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SyncPairId { get; set; }
    public required string Pattern { get; set; }               // e.g., "node_modules/**", "*.tmp", "!keep.env"
    public string Source { get; set; } = "Manual";             // Preset, Manual (.gitignore files are read live from disk)
    public bool IsActive { get; set; } = true;
}

public sealed class SyncLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SyncPairId { get; set; }
    public required string Direction { get; set; }
    public bool IsResync { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public required string Status { get; set; }                // Running, Success, Failed, Conflict, Cancelled
    public int FilesTransferred { get; set; }
    public long BytesTransferred { get; set; }
    public string? Message { get; set; }
}

public sealed class AppSetting
{
    public required string Key { get; set; }                   // minimize_to_tray, start_with_windows, start_maximized
    public required string Value { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
```

#### 2) SQLite Concurrency Interceptor & DB-First Schema Bootstrap

* **Per-Connection Pragma Interceptor (`Persistence/SqlitePragmaInterceptor.cs`):**
  Executes required pragmas every time a SQLite connection is opened via `IDbContextFactory<AppDbContext>`:
  ```sql
  PRAGMA foreign_keys = ON;
  PRAGMA busy_timeout = 5000;
  PRAGMA synchronous = NORMAL;
  ```
* **DB-First Versioned SQL Bootstrap (`Persistence/Scripts/001_initial_schema.sql`, `002_app_settings.sql` → `PRAGMA user_version = 2`):**
  - During non-blocking async startup, `DatabaseInitializer` enables `PRAGMA journal_mode = WAL;` and `PRAGMA foreign_keys = ON;`, inspects `PRAGMA user_version;`, and executes pending idempotent SQL scripts (`CREATE TABLE IF NOT EXISTS ...`, `CREATE UNIQUE INDEX IF NOT EXISTS ...`) inside a **`BEGIN IMMEDIATE ... COMMIT`** transaction before bumping `PRAGMA user_version = N;`.
  - All application queries and writes continue to use **EF Core 10 + LINQ** (`.AsNoTracking()` for reads, `IDbContextFactory<AppDbContext>` for concurrency isolation) without needing `Microsoft.EntityFrameworkCore.Design` or Code-First Migrations.
  - `SyncLogs` automatically prunes older records (retaining the latest 200 runs per `SyncPairId`) to keep `sievra.db` compact.

#### 3) Distributing `rclone.exe` (Bundled Isolated Sidecar — Not a Global Install)
* `rclone.exe` is **not** installed globally into Windows / `PATH`; it is bundled as an **isolated sidecar binary** inside Sievra's application directory (`<InstallDir>\tools\rclone\rclone.exe`).
* **Benefits:** Works 100% offline after installation, guarantees a verified minimum version (`>= v1.67`), and never conflicts with any standalone `rclone` installation on the user's PC.
* **Repository Hygiene:** The ~60 MB binary is **excluded from Git** (`.gitignore`). `scripts/fetch-rclone.ps1` downloads the pinned official release, verifies its **SHA-256** checksum against `SHA256SUMS`, and extracts it to `src/Sievra.App/tools/rclone/rclone.exe` (automatically invoked during `dotnet publish` via the `EnsureBundledRclone` MSBuild target and `scripts/package-velopack.ps1`).

#### 4) Credential Security (`rclone.conf` + Windows DPAPI) & `rclone rcd`
1. **Master Key Generation & Storage:** On first run, generate a 32-byte random base64 master password, encrypt it with `ProtectedData.Protect(bytes, entropy, DataProtectionScope.CurrentUser)` (`[SupportedOSPlatform("windows")]`), and store it at `%LocalAppData%\Sievra\master.key`.
2. **Explicit `rclone.conf` Encryption Bootstrap (Prompt-Synchronized Stdin):** Because passing `RCLONE_CONFIG_PASS` on an empty/new config file does **not** automatically encrypt it — and because `rclone`'s non-TTY `ReadLine()` creates a fresh 4 KiB `bufio.NewReader(os.Stdin)` per prompt (meaning eagerly dumping 2 password lines causes prompt #2 to hit `EOF`) — Sievra creates a 0-byte BOM-free file and runs `rclone config encryption set --config "{RcloneConfigPath}"` driven by `RcloneEncryptionPromptDriver`:
   - Strips inherited `RCLONE_CONFIG_PASS`, `RCLONE_PASSWORD_COMMAND`, `RCLONE_CONFIG_PASS_FILE`, and `RCLONE_PASSWORD_CHANGE` case-insensitively (`SanitizeEncryptionProcessEnvironment(includeConfigPass: true)`).
   - Uses UTF-8 no-BOM redirected `StandardInput` and concurrently drains both `StandardOutput` and `StandardError` via chunk-based `ReadAsync` (never `ReadLineAsync`, as `password:` has no trailing newline), matching `password:` strictly at line start (preventing false triggers on banners ending in `password:` such as `Enter NEW configuration password:`).
   - Writes `masterKey + "\n"` after prompt #1, waits for prompt #2 (`Confirm NEW password:\npassword:`), writes `masterKey + "\n"` + closes stdin, redacts diagnostic output (`SanitizeDiagnosticOutput` + `DaemonLogBuffer.ScrubSecrets`), and kills the entire process tree on timeout/cancellation/error.
   - Verifies encryption (`IsEncryptedConfigFileAsync`) by skipping bounded leading blank/comment lines (`#` / `;`, since `rclone` writes `# Encrypted rclone configuration File` + blank line before `RCLONE_ENCRYPT_V0:`) and checking that the **first** non-blank, non-comment line starts with `RCLONE_ENCRYPT_V0:` (preventing plaintext INI configs from spoofing encryption).
3. **Authenticated Dynamic-Port `rclone rcd`:**
   - Allocate a free local TCP port on `127.0.0.1` (`TcpListener(IPAddress.Loopback, 0)`).
   - Generate random per-session `rcUser` & `rcPass`.
   - Launch `rclone rcd --rc-addr 127.0.0.1:{port} --config "{RcloneConfigPath}"` after stripping inherited override variables (`RCLONE_PASSWORD_COMMAND`, `RCLONE_CONFIG_PASS_FILE`, `RCLONE_PASSWORD_CHANGE` via `SanitizeEncryptionProcessEnvironment(includeConfigPass: false)`) and setting environment variables:
     - `RCLONE_CONFIG_PASS` = DPAPI-decrypted master password
     - `RCLONE_RC_USER` = `rcUser`
     - `RCLONE_RC_PASS` = `rcPass`
   - **Never** use `--rc-no-auth` or pass secrets via command-line arguments.
   - All RC HTTP clients (`RcloneRcClient` and `"SievraRcloneWatchdog"`) configure `SocketsHttpHandler { UseProxy = false }` (bypassing system/VPN proxies for `127.0.0.1`) and send UTF-8 no-BOM `ByteArrayContent` with exact `Content-Type: application/json` (omitting `; charset=utf-8` so `rclone`'s RC server never skips JSON body decoding).
4. **Lifecycle & Watchdog:**
   - Bind the `rclone.exe` process handle to a **Windows Job Object** (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) so the sidecar terminates automatically if `Sievra.App` crashes.
   - Perform graceful shutdown on `Window.Destroying` (`POST /core/quit` followed by graceful wait).
   - Run a periodic background authenticated health check (`POST /rc/noopauth`) with deadlock-free cancellation (`StartInternalAsync` / `CleanupProcessOnCrashAsync` respecting watchdog token) to auto-restart the sidecar if it exits unexpectedly.

#### 5) `rclone rcd` Endpoint Mapping (`_async: true` Mandatory for Sync)

| Operation | `rclone rcd` Endpoint | Payload & Notes |
| :--- | :--- | :--- |
| **2-Way Bisync** | `POST /sync/bisync` | `path1`, `path2`, `filtersFile`, `workdir`, `resilient: true`, `recover: true`, `conflictResolve`, `resync` (only when explicitly confirmed via `ForceResync`), `resyncMode`, `checkAccess` (`true` for Local/USB only when `RCLONE_TEST` exists on both sides; plus drive root mount check before sync), **`_async: true`**, **`_group: "job/{pairId}/{runId}"`** |
| **1-Way Upload (Additive)** | `POST /sync/copy` | `srcFs: localPath`, `dstFs: remoteFull`, `_filter: { FilterFrom: [filtersFile] }`, **`_async: true`**, **`_group: "job/{pairId}/{runId}"`** (never deletes remote files) |
| **1-Way Upload (Mirror)** | `POST /sync/sync` | `srcFs: localPath`, `dstFs: remoteFull`, `_filter: { FilterFrom: [filtersFile] }`, **`_async: true`**, **`_group: "job/{pairId}/{runId}"`** (deletes remote files removed locally) |
| **1-Way Download (Copy/Mirror)** | `POST /sync/copy` or `/sync/sync` | Reversed `srcFs: remoteFull`, `dstFs: localPath` |
| **Status & Progress Polling** | `POST /job/status` & `POST /core/stats` | Polls every 500–1000 ms with `{"jobid": id}` and `{"group": "job/{pairId}/{runId}"}` (per-run unique group avoids cross-run stats accumulation) for speed, percentage, and active file |
| **Cancel Sync** | `POST /job/stop` | `{"jobid": id}` to cleanly cancel an active transfer |
| **Create / Delete Remote** | `POST /config/create` & `/config/delete` | Includes `opt: { obscure: true }` for SMB/SFTP/WebDAV passwords; Google Drive spawns cancellable `rclone authorize "drive"` with `CancellationToken` + timeout |
| **Test & Quota** | `POST /operations/about` | Falls back gracefully to `POST /operations/fsinfo` on backends without About support (e.g., S3/R2) and sets `SupportsQuota = false` |
| **Remote Folder Picker** | `POST /operations/list` & `/operations/mkdir` | `opt: { dirsOnly: true, noModTime: true, noMimeType: true }` |

#### 6) `.gitignore` → `rclone filters-file` Compiler Specification

Because **`.gitignore` is *last-match-wins*** whereas **`rclone --filters-file` is *first-match-wins*** — and because `rclone`'s `fs/filter/glob.go` anchors unanchored patterns with `(^|/)` while compiling `**/` into `.*/` (mandatory leading `/`, which misses root paths!) — the compiler enforces real `rclone` parity (covered by xUnit tests in `Sievra.Tests`):

1. **Normalization & Sanitization:** Trim whitespace, skip blank lines & `#` comments, enforce forward slashes (`/`), strip leading `**/` (never prepending `**/`), cap interior `/**/` expansions (max 16), and enforce a 250ms Regex timeout against malformed custom patterns.
2. **Pattern Syntax Conversion (Real `rclone` `glob.go` Parity):**
   - Trailing `/` (directory-only at any depth or anchored): `node_modules/` → `node_modules/**`, `/build/` → `/build/**`, `src/dist/` → `/src/dist/**`, `!src/` → `+ src/**` (`/**` works for both `-` excludes and `+` includes).
   - Patterns without trailing `/` (e.g., `node_modules`, `.next`, `.svelte-kit`, `/dist`, `src/generated`, `Makefile`, `*.env`): emit **both** the file match (`- Makefile`, `- node_modules`, `- /dist`) **and** the companion directory-contents rule (`- Makefile/**`, `- node_modules/**`, `- /dist/**`, except bare `*`/`**`) so both files and directories match per `.gitignore` spec (while `ConvertLine("Makefile")` previews primary `- Makefile`).
   - Nested ignore files (`.gitignore`, `.dockerignore`, etc. in subdirectories, discovered via bounded BFS skipping `.git`/`node_modules`/`bin`/`obj`/`.vs`/`.venv`/`__pycache__` and symlinks, max depth 8, max 64 files): scoped strictly under `/{relDir}/...` (direct for anchored rules; direct + `/{relDir}/**/...` for unanchored rules).
   - Windows NTFS case-insensitivity: sync payloads include `"_filter": { "IgnoreCase": true }` (alongside `FilterFrom` on `/sync/copy` & `/sync/sync`, and alongside `filtersFile` on `/sync/bisync`).
3. ***First-Match-Wins* Precedence (Reverse Order per Source):**
   - Within each source, rules are emitted in **reverse declaration order** (exact inverse of `.gitignore` last-match-wins: `!keep.env` after `*.env` yields `+ keep.env` before `- *.env`, while `*.log` after `!keep.log` keeps `keep.log` ignored).
   - Section ordering in `filters-{SyncPairId}.txt`:
     1. `# --- Custom Rules ---` (highest priority; overrides Presets & Auto-Imported)
     2. `# --- Dev Presets (-) ---`
     3. `# --- Auto-Imported Ignore Files ---` (deepest nested directory first → root `.gitignore` last)
4. **Hash Change Detection:** Compute the **SHA-256** hash of the compiled `filters-{SyncPairId}.txt`. Compare against `SyncPair.SavedFilterHash`; on mismatch, set `RequiresResync = true` and surface the `--resync` confirmation banner (never silently auto-promoting background syncs to `--resync`).

---

### D. `Sievra.Features` (Class Library — `net10.0`)

Each folder is a self-contained Vertical Slice (Handlers + Validators; DTOs/Requests live in `Sievra.Contracts`):

```text
Sievra.Features/
├── DiskExplorer/
│   ├── GetDrivesHandler.cs                # DriveInfo.GetDrives() + free capacity
│   └── GetDirectoryContentsHandler.cs     # Lazy-load folder, safe UnauthorizedAccessException, Synced/Ignored/Modified/Conflict status
├── Remotes/
│   ├── GetRemotesHandler.cs
│   ├── AuthorizeGoogleDriveHandler.cs     # Cancellable rclone authorize "drive" via env vars
│   ├── AddOAuthRemoteHandler.cs           # Persist Google Drive remote via /config/create
│   ├── AddSmbRemoteHandler.cs             # SMB via /config/create (opt.obscure=true)
│   ├── AddLocalRemoteHandler.cs           # Local/USB direct OS path validation
│   ├── UpdateRemoteHandler.cs             # Rename DisplayName
│   ├── TestRemoteConnectionHandler.cs     # /operations/about + /operations/fsinfo fallback
│   ├── BrowseRemoteFoldersHandler.cs      # /operations/list (dirsOnly) & /operations/mkdir
│   └── DeleteRemoteHandler.cs             # Active SyncPairs guard + /config/delete
├── SyncPairs/
│   ├── PathOverlapValidator.cs            # Blocks exact, parent, child, traversal, and drive-escape overlap
│   ├── GetSyncPairsHandler.cs
│   ├── CreateSyncPairHandler.cs           # Self & cross-pair overlap guard + auto-scan ignore files
│   ├── UpdateSyncPairHandler.cs           # Update ConflictPolicy, SyncIntervalMinutes, Direction
│   ├── TogglePauseSyncPairHandler.cs      # Pause/Resume single pair watcher & stop active job
│   ├── TogglePauseAllSyncPairsHandler.cs  # Global Pause All / Resume All (shared with System Tray)
│   └── DeleteSyncPairHandler.cs           # Detach watcher, delete DB row, stop job, remove filter file
├── IgnoreRules/
│   ├── ScanFolderIgnoreFilesHandler.cs    # Read root & nested ignore files & preview rclone conversion
│   ├── GetPairFilterSnapshotHandler.cs    # Current compiled filter snapshot & SHA-256 diff
│   ├── UpdateIgnoreRulesHandler.cs        # Save presets/manual/enabled types + compile + hash check
│   ├── QuickToggleIgnoreItemHandler.cs    # Quick ignore/unignore from Disk Explorer
│   └── TestFilterPathHandler.cs           # Evaluate live test path with the exact compiler engine
├── SyncExecution/
│   ├── TriggerSyncHandler.cs              # Enqueue single pair or Sync All (skipping running/--resync pairs)
│   ├── RunDryRunPreviewHandler.cs         # Isolated rclone --dry-run --use-json-log preview
│   ├── StopSyncJobHandler.cs              # POST /job/stop
│   ├── ToggleDaemonHandler.cs             # Start/Stop watchers, worker & sidecar rclone rcd
│   └── GetDaemonTelemetryHandler.cs       # Daemon status, queue depth, active transfers, logs & history
├── Conflicts/
│   ├── ConflictFileNameParser.cs          # Parses .conflictN filenames back to base relative paths
│   ├── GetSyncConflictsHandler.cs         # Scans bisync pairs respecting ignore rules, grouped by base file
│   └── ResolveConflictHandler.cs          # Atomic KeepVariant / KeepOriginal / DeleteVariant + symlink guard
└── Settings/
    ├── GetAppPreferencesHandler.cs        # Loads AppSettings (user_version=2) + startup registry state
    └── UpdateAppPreferencesHandler.cs     # Persists preferences + syncs HKCU Run & live tray runtime
```

> **`DiskExplorer` Status Strategy (Anti-UI-Freeze):**
> * Folder sizes render as `--` in the primary table (no synchronous recursive directory sizing that would freeze the UI on large trees like `node_modules`).
> * Item status is evaluated cheaply in memory: `Access Denied` (exception/ACL) → `Ignored` (compiled filter match) → `Conflict` (`.conflict*` suffix) → `Modified` (`LastWriteTimeUtc > pair.LastSyncedUtc` or tracked in `DirtyPathTracker`) → `Synced` / `Local Only`.

---

### E. `Sievra.UI` (Razor Class Library — `net10.0`)

Contains all Blazor pages and components (`Pages/`, `Components/`, `Layout/`, `wwwroot/`). References **only** `Sievra.Shared.Kernel` and `Sievra.Contracts`.

#### 100% Offline Asset Pipeline & Blazor Safety
1. **Local Tailwind CSS:** Compiled via Tailwind CLI (`npm run build` in `src/Sievra.UI`) into `wwwroot/css/app.css` — zero `cdn.tailwindcss.com`.
2. **Offline Fonts:** System font stacks and local assets with zero external Google Fonts requests.
3. **Native Razor SVG Icons:** `<SievraIcon Name="..." Class="..." />` renders inline static `<svg>` markup. **Never** call `lucide.createIcons()` because direct DOM mutation conflicts with Blazor's RenderTree diffing.
4. **Native Folder Picker & External Links:** Uses `IFolderPickerService` (WinUI 3 `FolderPicker`) and `IExternalLinkService` (strict HTTPS validation via `ExternalLinkValidator` opening the system browser).
5. **Production UX Completeness:**
   - First-Run Onboarding & Empty States (0 Destinations / 0 Sync Pairs).
   - Confirmation Dialogs for destructive actions (`Delete Remote`, `Delete Sync Pair`, `Run --resync`, `Mirror` mode, `Restart & Install Update`).
   - Graceful `Quota N/A` display for backends without `/operations/about` support.
   - **About & Third-Party Licenses** modal with Velopack update controls, GPL-3.0 info, optional Ko-fi and Trakteer support links, and MIT/ISC notices.
   - Reusable `SievraSelect<T>` with automatic debounced search (`250ms`, `IDisposable`) when options > 8.

---

### F. `Sievra.App` (.NET 10 MAUI Blazor Hybrid — Windows Unpackaged)

Serves purely as the **Composition Root**, Windows native host, Velopack bootstrap (`Platforms/Windows/Program.cs`), single-instance guard (`Local\Sievra.Desktop.SingleInstance.v1` + window activation restore), native Win32 System Tray (`WindowsTrayService` via `Shell_NotifyIconW`, `TaskbarCreated`, `WM_POWERBROADCAST` sleep/resume grace), `Start with Windows` (`HKCU\...\Run` + `--autostart`), auto-maximized WinUI 3 `AppWindow` (`OverlappedPresenter.Maximize()`), `AppWindow.SetIcon`, lifecycle manager for `rclone rcd` + Job Object, and WinUI 3 `FolderPicker` / `explorer.exe` / `Launcher` implementations.

#### `global.json` (Solution Root)

```json
{
  "sdk": {
    "version": "10.0.404",
    "rollForward": "latestFeature"
  }
}
```

#### `Sievra.App.csproj` Key Configuration

```xml
<Project Sdk="Microsoft.NET.Sdk.Razor">
  <PropertyGroup>
    <TargetFrameworks>net10.0-windows10.0.19041.0</TargetFrameworks>
    <RuntimeIdentifiers>win-x64</RuntimeIdentifiers>
    <RuntimeIdentifier Condition="'$(RuntimeIdentifier)' == ''">win-x64</RuntimeIdentifier>
    <OutputType>WinExe</OutputType>
    <RootNamespace>Sievra.App</RootNamespace>
    <ApplicationTitle>Sievra</ApplicationTitle>
    <ApplicationId>com.sievra.desktop</ApplicationId>
    <ApplicationIcon>Platforms\Windows\appicon.ico</ApplicationIcon>
    <DefineConstants>$(DefineConstants);DISABLE_XAML_GENERATED_MAIN</DefineConstants>
    <WindowsPackageType>None</WindowsPackageType>
    <WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>
    <UseMaui>true</UseMaui>
    <SingleProject>true</SingleProject>
  </PropertyGroup>
</Project>
```

#### DI Registration in `MauiProgram.cs`

```csharp
using Microsoft.EntityFrameworkCore;
using Sievra.App.Services;
using Sievra.Contracts.Platform;
using Sievra.Features.DiskExplorer;
using Sievra.Infrastructure;
using Sievra.Infrastructure.Persistence;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Paths;

namespace Sievra.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();

        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts => fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular"));

        builder.Services.AddMauiBlazorWebView();
#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
#endif

        // 1. Unified AppPaths (%LocalAppData%\Sievra)
        var paths = new AppPaths();
        paths.EnsureDirectoriesExist();
        builder.Services.AddSingleton(paths);

        // 2. EF Core 10 + SQLite with IDbContextFactory (concurrency-safe for UI + Background Workers)
        builder.Services.AddSingleton<SqlitePragmaInterceptor>();
        builder.Services.AddDbContextFactory<AppDbContext>((sp, opt) =>
        {
            var interceptor = sp.GetRequiredService<SqlitePragmaInterceptor>();
            opt.UseSqlite($"Data Source={paths.DatabasePath};Mode=ReadWriteCreate;Pooling=True")
               .AddInterceptors(interceptor);
        });

        // 3. Custom Mediator + Handler & Pipeline Behavior scan from Sievra.Features
        builder.Services.AddCustomMediator(typeof(GetDrivesHandler).Assembly);

        // 4. Infrastructure Services (SQL Bootstrap, DPAPI, Rclone Sidecar, Filter Compiler, Watcher, Queue, Scheduler)
        builder.Services.AddSievraInfrastructure();

        // 5. Platform Native & Packaging Services (WinUI 3 FolderPicker, Explorer, Startup, System Tray, Velopack Updater)
        builder.Services.AddSingleton<IFolderPickerService, WindowsFolderPickerService>();
        builder.Services.AddSingleton<IAppUpdateService, VelopackUpdateService>();
        builder.Services.AddSingleton<IExternalLinkService, WindowsExternalLinkService>();
        builder.Services.Replace(ServiceDescriptor.Singleton<IStartupRegistrationService, WindowsStartupRegistrationService>());
        builder.Services.Replace(ServiceDescriptor.Singleton<IShellExplorerService, WindowsShellExplorerService>());
        builder.Services.AddSingleton<WindowsTrayService>();
        builder.Services.Replace(ServiceDescriptor.Singleton<ITrayNotificationService>(sp => sp.GetRequiredService<WindowsTrayService>()));
        builder.Services.Replace(ServiceDescriptor.Singleton<IAppPreferencesRuntimeSync>(sp => sp.GetRequiredService<WindowsTrayService>()));
        builder.Services.AddSingleton<WorkspaceUiState>();

        return builder.Build();
        // Note: DatabaseInitializer.InitializeAsync() & RcloneDaemonService.StartAsync()
        // run asynchronously on window creation (non-blocking).
    }
}
```

---

## 4. CLI Commands to Build & Package

```powershell
# 1. Fetch pinned isolated rclone.exe sidecar (SHA-256 verified)
.\scripts\fetch-rclone.ps1

# 2. Build offline Tailwind CSS in src/Sievra.UI
Push-Location src/Sievra.UI
npm ci
npm run build
Pop-Location

# 3. Build Windows Unpackaged Desktop App
dotnet build src/Sievra.App/Sievra.App.csproj -f net10.0-windows10.0.19041.0

# 4. Run Unit & Integration Tests
dotnet test tests/Sievra.Tests/Sievra.Tests.csproj

# 5. Package Velopack Windows Installer (auto-fetches rclone.exe, embeds appicon.ico & notices)
.\scripts\package-velopack.ps1 -Version 1.0.0 -UpdateFeedUrl "https://github.com/<owner>/<repo>"
```

---

## 5. Security, Compliance & Pre-Release Checklist

1. **Zero Credential Leaks:** Zero passwords or OAuth tokens in SQLite, logs, or CLI arguments. Verify `rclone.conf` starts with `RCLONE_ENCRYPT_V0:`.
2. **Data-Loss Safeguards:**
   - Unit tests for the `.gitignore → rclone` compiler (including `!keep.env` hoisting, extensionless `Makefile`, anchored `/dir/`, malformed Regex resilience, and Windows path separators).
   - Local path anti-overlap validation (blocks exact, parent, and child nested pairs).
   - Drive-presence & `--check-access` safeguards for USB/Local targets.
   - Mandatory confirmation dialogs for `Delete`, `--resync`, `Mirror` mode, and `Restart & Install Update`.
   - Zero silent auto-promotion of background jobs to `--resync`.
3. **Clean Process Shutdown:** `rclone.exe` terminates cleanly on `Window.Destroying`, prior to Velopack `ApplyUpdatesAndRestart`, and automatically on crash via Windows Job Object.
4. **Licensing & Privacy Compliance:** Distribute GNU **GPL-3.0** (`LICENSE`), local-first **Privacy Policy** (`PRIVACY.md`), and third-party notices (**MIT `rclone`**, **ISC `Lucide Icons`**, **MIT `Velopack`**) in `THIRD-PARTY-NOTICES.txt` and the in-app *About & Licenses* dialog.
