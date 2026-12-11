# Dokumentasi Arsitektur: Sievra (.NET 10 MAUI Blazor Hybrid) — v2.0

> **Status Dokumen:** Revised & Implementation-Ready Blueprint (v2.0)  
> **Target Utama:** Windows Desktop (`net10.0-windows10.0.19041.0`, Unpackaged)  
> **Lingkup:** Revisi penuh dari v1.0 untuk menutup gap arsitektur, keamanan `rclone rcd`, kompatibilitas EF Core/SQLite, akurasi filter `.gitignore → rclone`, dan peta jalan **Fase 1 (MVP)** vs **Fase 2 (Pro)**.

Dokumentasi ini merancang arsitektur aplikasi desktop **Sievra**—antarmuka grafis lokal untuk menjelajahi disk perangkat dan mengelola sinkronisasi 2 arah maupun 1 arah ke berbagai tujuan backup (**Google Drive, NAS SMB/SFTP/WebDAV, S3/Cloudflare R2, hingga HDD/USB Eksternal**) menggunakan sidecar `rclone rcd`, dengan keunggulan utama **Auto-Detect `.gitignore`** (*smart filtering*), isolasi konfigurasi via **Windows DPAPI**, dan dukungan enkripsi *Zero-Knowledge* (`rclone crypt`, Fase 2).

---

## 1. Identitas Produk, Tech Stack & Peta Jalan Bertahap

### Identitas & Stack Inti
* **Nama Produk:** **Sievra** (*Sieve* + *-ra* — menyaring file sampah seperti `node_modules`, `bin`, `obj` secara otomatis agar hanya data bersih yang disinkronkan).
* **Identitas Visual:** Tema **Teal–Emerald** (`#0D9488` / `#10B981`), **Light & Dark Mode**, font lokal (`Inter` & `JetBrains Mono`), serta ikon SVG native Razor berbasis **Lucide Icons** (100% offline, tanpa CDN dan tanpa mutasi DOM JS `lucide.createIcons()`).
* **Runtime & UI Host:** **.NET 10** (dipin via `global.json`), **.NET MAUI Blazor Hybrid** (`WindowsPackageType=None` / Unpackaged) untuk akses penuh ke seluruh disk lokal, `FileSystemWatcher`, dan sidecar process `rclone`.
* **Arsitektur:** **Vertical Slice Architecture (VSA)** + proyek tipis `Sievra.Contracts` agar `Sievra.UI` secara struktural **tidak mungkin** mengakses `AppDbContext` atau `rclone`.
* **Messaging / Decoupling:** **Custom Mediator** mandiri dengan cached generic wrapper (tanpa `MethodInfo.Invoke` per-call agar stack trace bersih) + dukungan `IPipelineBehavior<,>` dan `Result<T>`.
* **Database:** **Entity Framework Core 10 + SQLite** menggunakan **`IDbContextFactory<AppDbContext>`** (aman untuk konkuren UI + background worker), WAL mode + per-connection pragma interceptor (`busy_timeout=5000`, `foreign_keys=ON`, `synchronous=NORMAL`), dan **DB-First idempotent SQL bootstrap scripts** (dilacak via `PRAGMA user_version`—tetap memakai EF Core 10 & LINQ untuk seluruh query/CRUD tanpa overhead EF Code-First Migrations).
* **Sync Engine:** Sidecar **`rclone.exe` terisolasi (bundled)** di folder aplikasi (`tools/rclone/rclone.exe`, minimal `v1.67+`), dijalankan sebagai `rclone rcd` di **port dinamis `127.0.0.1:<free-port>`** dengan **HTTP Basic Auth acak per sesi** (`RCLONE_RC_USER`/`RCLONE_RC_PASS`), config terenkripsi di `%LocalAppData%\Sievra\rclone.conf` (kunci dilindungi **Windows DPAPI**), dan lifecycle terikat **Windows Job Object**.
* **Solution Orchestrator:** Format modern **`.slnx`** (.NET XML Solution).

### Roadmap Implementasi Bertahap (Fase 1 vs Fase 2)

| Area | Fase 1 — MVP (Core Reliable Daily-Driver) | Fase 2 — Pro / Advanced |
| :--- | :--- | :--- |
| **Destinations (Provider)** | 1. **Google Drive (OAuth2)** (+ opsi custom Client ID/Secret)<br>2. **NAS SMB** (Host, Share, Port, User, Pass, Domain)<br>3. **Local / External USB Drive** (+ `--check-access` / drive-presence guard) | 1. **S3 / Cloudflare R2 / MinIO** (Provider, Endpoint, Region, Bucket, Keys)<br>2. **NAS SFTP** (Password & SSH Key) & **WebDAV**<br>3. **OneDrive & Dropbox** (OAuth2) |
| **Sync Modes** | `bisync` (2-Way), `upload-copy` (1-Way Additive), `upload-mirror` (1-Way Mirror dengan warning), `download-copy`, `download-mirror` — seluruhnya via `_async: true` + job/stats polling & cancel | Dry-Run Preview modal sebelum initial `--resync`, Bandwidth Limit (`--bwlimit`), jadwal per-hari/jam lanjutan |
| **Smart Ignore Engine** | Auto-detect file ignore di **root folder pair** (`.gitignore`, `.dockerignore`, `.eslintignore`, `.prettierignore`, `.npmignore`, `.gdignore`), Dev Presets, Custom Rules, compiler `.gitignore → rclone` yang menghormati urutan *first-match-wins*, Live Path Filter Tester, deteksi hash SHA-256/MD5 & flag `--resync` | Support **nested `.gitignore`** secara rekursif di subfolder dengan scoping path otomatis (`- /sub/path/...`) |
| **Enkripsi Zero-Knowledge** | Infrastruktur DB & kontrak siap (`IsEncrypted`, `BaseRcloneRemoteName`), UI toggle disembunyikan/disabled sampai alur Recovery Key siap | **`rclone crypt` penuh** dengan input/generate passphrase user + **wajib Export & Konfirmasi Recovery Key** sebelum aktif |
| **Otomasi & Explorer** | Lazy-load `Disk Explorer` (`--` untuk folder size, status `Synced`/`Ignored`/`Modified`/`Conflict`/`Access Denied`/`Local Only`), `FileSystemWatcher` + debounce 5 detik + `Channel<SyncRequest>`, **Periodic Sync Scheduler** (default 15 menit untuk menarik perubahan dari remote) | On-demand async folder size calculator, **Conflict Resolution UI** (Keep Local / Keep Remote / Open Explorer / Compare), **System Tray penuh** (minimize-to-tray, quick menu, Start with Windows) |
| **UX & Hygiene** | CRUD penuh Destination & Sync Pair, validasi anti-overlap path lokal, Native WinUI 3 `FolderPicker`, First-Run Onboarding/Empty States, Confirmation Modals aksi destruktif, `About / Third-Party Licenses` (MIT `rclone`, ISC Lucide) | Halaman `Settings` lanjutan (Custom `rclone.exe` path, retensi log, export/import konfigurasi non-kredensial) |

---

## 2. Struktur Solution (`.slnx`) & Batas Dependensi

Aplikasi dipecah menjadi **6 proyek di `src/` + 1 proyek unit test di `tests/`**. Penambahan **`Sievra.Contracts`** memutus akses transitif sehingga `Sievra.UI` tidak dapat mengakses `AppDbContext`, `rclone`, atau `ProtectedData` pada level kompilasi.

```text
Sievra/
├── global.json                        # Pin .NET 10 SDK agar deterministik
├── Sievra.slnx
├── Directory.Build.props              # Nullable, ImplicitUsings, TreatWarningsAsErrors (opsional)
├── scripts/
│   └── fetch-rclone.ps1               # Download rclone.exe (pinned version) + verifikasi SHA-256
├── docs/
│   └── Dokumentasi-Arsitektur-Sievra.md
├── src/
│   ├── Sievra.Shared.Kernel/          # Custom Mediator, Result<T>, AppPaths, Clock/Abstractions
│   ├── Sievra.Contracts/              # DTOs, Commands, Queries, Enums, Validation Constants
│   ├── Sievra.Infrastructure/         # EF Core 10 SQLite, SQL Bootstrap Scripts, Rclone Sidecar, DPAPI, Disk I/O, Watcher, Scheduler
│   ├── Sievra.Features/               # Vertical Slice Handlers (DiskExplorer, Remotes, SyncPairs, IgnoreRules, SyncExecution, Daemon)
│   ├── Sievra.UI/                     # Razor Class Library (Pages, Components, Local Tailwind CSS, Razor SVG Icons)
│   └── Sievra.App/                    # .NET 10 MAUI Blazor Hybrid Host (Windows Unpackaged Composition Root)
└── tests/
    └── Sievra.Tests/                  # xUnit tests (Ignore Compiler, Mediator, Overlap Guard, SQLite Bootstrap)
```

### Alur Dependensi Antar Proyek (Sinkron dengan `.csproj`)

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

### File Orchestrator: `Sievra.slnx`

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

## 3. Detail Per Proyek (`.csproj`)

### A. `Sievra.Shared.Kernel` (Class Library — `net10.0`)

Berisi primitif inti (`Result`, `Result<T>`, `AppPaths`, `ISystemClock`) dan **Custom Mediator** tanpa dependensi pihak ketiga selain `Microsoft.Extensions.DependencyInjection.Abstractions`.

#### 1) Primitif `Result<T>` (`Primitives/Result.cs`)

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

#### 2) Path Aplikasi Terpadu (`Paths/AppPaths.cs`)
Seluruh data aplikasi, konfigurasi, cache filter, dan `bisync-workdir` dikonsolidasikan di satu direktori deterministik `%LocalAppData%\Sievra` (menghindari inkonsistensi `FileSystem.AppDataDirectory` pada Windows Unpackaged):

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
    public string BundledRclonePath => Path.Combine(AppContext.BaseDirectory, "tools", "rclone", "rclone.exe");

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(FiltersDir);
        Directory.CreateDirectory(BisyncWorkDir);
    }
}
```

#### 3) Custom Mediator Bebas `TargetInvocationException` (`Mediator/Mediator.cs`)
Menggunakan cached generic wrapper (`ConcurrentDictionary`) sehingga tidak memanggil `MethodInfo.Invoke` berulang dan tidak membungkus exception asli handler ke dalam `TargetInvocationException`:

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

> **Catatan Concurrency:** Background worker (`Singleton` seperti `SyncQueueWorker` dan `PeriodicSyncScheduler`) **wajib** membuat scope baru via `IServiceScopeFactory.CreateScope()` sebelum memanggil `IMediator.SendAsync(...)`.

---

### B. `Sievra.Contracts` (Class Library — `net10.0`)

Berisi seluruh kontrak publik antar UI dan backend:
* `DiskExplorer/`: `DriveInfoDto`, `FileSystemEntryDto`, `GetDrivesQuery`, `GetDirectoryContentsQuery`.
* `Remotes/`: `RemoteDto`, `RemoteFolderDto`, `AddOAuthRemoteCommand`, `AddSmbRemoteCommand`, `AddLocalRemoteCommand`, `UpdateRemoteCommand`, `TestRemoteConnectionCommand`, `BrowseRemoteFoldersQuery`, `CreateRemoteFolderCommand`, `DeleteRemoteCommand` *(+ `AddS3RemoteCommand`, `AddSftpRemoteCommand`, `AddWebDavRemoteCommand` di Fase 2)*.
* `SyncPairs/`: `SyncPairDto`, `SyncDirection` enum, `ConflictPolicy` enum, `CreateSyncPairCommand`, `UpdateSyncPairCommand`, `TogglePauseSyncPairCommand`, `DeleteSyncPairCommand`, `GetSyncPairsQuery`.
* `IgnoreRules/`: `IgnoreRuleDto`, `DetectedIgnoreFileDto`, `FilterPreviewDto`, `PathTestResultDto`, `ScanFolderIgnoreFilesQuery`, `UpdateIgnoreRulesCommand`, `TestFilterPathQuery`.
* `SyncExecution/`: `TriggerSyncCommand`, `StopSyncJobCommand`, `SyncJobStatusDto`, `DaemonStatusDto`, `DaemonLogEntryDto`, `GetDaemonStatusQuery`, `GetDaemonLogsQuery`.
* `Platform/`: `IFolderPickerService` (diimplementasikan di `Sievra.App` via WinUI 3 `FolderPicker` + `InitializeWithWindow`).

---

### C. `Sievra.Infrastructure` (Class Library — `net10.0`)

Bertanggung jawab atas:
1. **Database (EF Core 10 + SQLite via `IDbContextFactory<AppDbContext>` + DB-First SQL Scripts):**
   - Aman diakses secara konkuren dari Blazor UI dan background worker.
   - Setiap koneksi baru otomatis mengaktifkan pragma integritas & concurrency lewat `SqlitePragmaInterceptor`.
2. **Keamanan Kredensial (`rclone.conf` + Windows DPAPI):**
   - `[SupportedOSPlatform("windows")]` untuk `ProtectedData`.
   - Bootstrap enkripsi `rclone.conf` eksplisit saat pertama kali dijalankan.
3. **Sidecar `rclone rcd` Manager & Job Object:**
   - Menjalankan `tools/rclone/rclone.exe` terisolasi pada port dinamis `127.0.0.1:<free-port>` dengan HTTP Basic Auth acak per sesi.
   - Watchdog `/core/noop` + shutdown bersih via `Window.Destroying` & Windows Job Object.
4. **Filter Compiler Engine (`.gitignore` → `rclone filters-file`):**
   - Konversi akurat dengan reordering aturan negasi (`!`) agar cocok dengan semantik *first-match-wins* `rclone`, plus kalkulasi hash SHA-256/MD5.
5. **Disk Explorer Service, `FileSystemWatcher` + Debounce, `Channel<SyncRequest>` Worker & Periodic Sync Scheduler.**
6. **In-Memory Daemon Log Ring Buffer** (kapasitas 1.000 entri untuk UI `Daemon & Logs`, terpisah dari tabel riwayat `SyncLogs` di SQLite).

#### 1) Skema Entitas EF Core 10 (`Persistence/Entities.cs`)

```csharp
namespace Sievra.Infrastructure.Persistence;

public sealed class StorageRemote
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string DisplayName { get; set; }           // contoh: "Google Drive Utama", "Synology NAS"
    public required string RcloneRemoteName { get; set; }      // nama remote aktif di rclone.conf (crypt jika terenkripsi)
    public string? BaseRcloneRemoteName { get; set; }          // nama base remote jika dibungkus crypt (Fase 2)
    public string? CryptSubPath { get; set; }                  // contoh: "SievraVault" (Fase 2)
    public required string ProviderType { get; set; }          // drive, smb, local (Fase 1); s3, sftp, webdav, onedrive, dropbox (Fase 2)
    public string? HostDisplay { get; set; }                   // contoh: "kevin@gmail.com" atau "\\192.168.1.50\Backups"
    public bool SupportsQuota { get; set; } = true;            // false untuk S3/R2 agar UI menampilkan "Quota N/A"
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
    public required string RemoteSubPath { get; set; }         // contoh: "Backup/Sievra"
    public string Direction { get; set; } = "bisync";          // bisync, upload-copy, upload-mirror, download-copy, download-mirror
    public string ConflictPolicy { get; set; } = "none";       // none, newer, larger, path1
    public string InitialResyncMode { get; set; } = "newer";   // path1, path2, newer
    public bool AutoWatchIgnoreFiles { get; set; } = true;
    public string EnabledIgnoreTypesJson { get; set; } =       // JSON array chip aktif per pair
        """[".gitignore",".dockerignore",".eslintignore",".prettierignore",".npmignore",".gdignore"]""";
    public int SyncIntervalMinutes { get; set; } = 15;         // 0 = manual/watcher only, >0 = periodic remote pull
    public bool IsEnabled { get; set; } = true;
    public bool IsPaused { get; set; }
    public bool RequiresResync { get; set; } = true;
    public string? SavedFilterHash { get; set; }               // SHA-256/MD5 terakhir yang berhasil di-sync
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
    public required string Pattern { get; set; }               // contoh: "node_modules/**", "*.tmp", "!keep.env"
    public string Source { get; set; } = "Manual";             // Preset, Manual (file .gitignore dibaca live dari disk)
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
    public required string Status { get; set; }                // Success, Failed, Conflict, Cancelled
    public int FilesTransferred { get; set; }
    public long BytesTransferred { get; set; }
    public string? Message { get; set; }
}
```

#### 2) SQLite Concurrency Interceptor & DB-First Schema Bootstrap

* **Per-Connection Pragma Interceptor (`Persistence/SqlitePragmaInterceptor.cs`):**
  Menjalankan pragma wajib setiap kali koneksi SQLite dibuka oleh `IDbContextFactory<AppDbContext>`:
  ```sql
  PRAGMA foreign_keys = ON;
  PRAGMA busy_timeout = 5000;
  PRAGMA synchronous = NORMAL;
  ```
* **DB-First Versioned SQL Bootstrap (`Persistence/Scripts/001_initial_schema.sql`):**
  - Saat aplikasi startup (secara async, non-blocking UI), `DatabaseInitializer` membuka koneksi, menyetel `PRAGMA journal_mode = WAL;`, membaca `PRAGMA user_version;`, lalu mengeksekusi script SQL idempoten (`CREATE TABLE IF NOT EXISTS ...`, `CREATE UNIQUE INDEX IF NOT EXISTS ...`) yang belum diterapkan di dalam transaksi **`BEGIN IMMEDIATE ... COMMIT`** dan memperbarui `PRAGMA user_version = N;`.
  - Seluruh query & mutasi aplikasi tetap memakai **EF Core 10 + LINQ** (`.AsNoTracking()` untuk read-only query, `IDbContextFactory<AppDbContext>` untuk isolasi concurrency) tanpa membutuhkan `Microsoft.EntityFrameworkCore.Design` atau EF Migrations.
  - Tabel `SyncLogs` dilengkapi auto-pruning (menyimpan maksimal 200 log terakhir per `SyncPairId`) agar ukuran `sievra.db` tetap ringan.

#### 3) Distribusi `rclone.exe` (Bundled Sidecar — Bukan Global Install)
* `rclone.exe` (**bukan** diinstall secara global ke sistem Windows / `PATH`) melainkan di-bundle sebagai **isolated sidecar binary** di dalam folder instalasi aplikasi Sievra (`<InstallDir>\tools\rclone\rclone.exe`).
* **Keuntungan:** Bekerja 100% offline setelah instalasi, versi terjamin (`>= v1.67`), dan tidak pernah mengganggu instalasi `rclone` mandiri milik user.
* **Kebersihan Repositori Git:** File binary `rclone.exe` (~60 MB) **tidak di-commit ke Git** (masuk `.gitignore`). Disiapkan script `scripts/fetch-rclone.ps1` untuk mengunduh rilis resmi versi ter-pin, memverifikasi checksum **SHA-256**, dan menempatkannya di `src/Sievra.App/tools/rclone/rclone.exe` agar otomatis ikut ter-copy pada `dotnet build` / `dotnet publish`.

#### 4) Keamanan Kredensial (`rclone.conf` + Windows DPAPI) & `rclone rcd`
1. **Generasi & Penyimpanan Master Key:** Saat first-run, generate 32-byte random base64 master password, enkripsi dengan `ProtectedData.Protect(bytes, entropy, DataProtectionScope.CurrentUser)` (`[SupportedOSPlatform("windows")]`), dan simpan di `%LocalAppData%\Sievra\master.key`.
2. **Bootstrap Enkripsi `rclone.conf` (Penting!):** Karena melewatkan `RCLONE_CONFIG_PASS` pada file kosong **tidak** otomatis mengenkripsi `rclone.conf` baru, saat file belum ada, Sievra menjalankan inisialisasi enkripsi eksplisit via `rclone config encryption set` (mengirim password via environment/stdin, bukan argumen CLI) sehingga `rclone.conf` langsung memiliki header `RCLONE_ENCRYPT_V0:`.
3. **Autentikasi & Port Dinamis `rclone rcd`:**
   - Cari port TCP lokal bebas di `127.0.0.1` (`TcpListener(IPAddress.Loopback, 0)`).
   - Generate `rcUser` & `rcPass` acak per sesi aplikasi.
   - Jalankan `rclone rcd --rc-addr 127.0.0.1:{port} --config "{RcloneConfigPath}"` dengan environment variables:
     - `RCLONE_CONFIG_PASS` = master password hasil dekripsi DPAPI
     - `RCLONE_RC_USER` = `rcUser`
     - `RCLONE_RC_PASS` = `rcPass`
   - **Dilarang** memakai `--rc-no-auth` atau mengirim password lewat argumen CLI.
4. **Lifecycle & Watchdog:**
   - Ikat handle proses `rclone.exe` ke **Windows Job Object** (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) sehingga proses otomatis mati jika `Sievra.App` crash.
   - Shutdown ramah pada event `Window.Destroying` (`POST /core/quit` lalu wait graceful exit).
   - Background health check periodik (`POST /core/noop`) untuk auto-restart sidecar bila berhenti tak terduga.

#### 5) Pemetaan Endpoint `rclone rcd` (Wajib `_async: true` untuk Sync)

| Operasi | Endpoint `rclone rcd` | Payload & Catatan Penting |
| :--- | :--- | :--- |
| **2-Way Bisync** | `POST /sync/bisync` | `path1`, `path2`, `filtersFile`, `workdir`, `resilient: true`, `recover: true`, `conflictResolve`, `resync` (bila initial/hash berubah), `resyncMode`, `checkAccess` (untuk USB), **`_async: true`**, **`_group: "job/{pairId}"`** |
| **1-Way Upload (Additive)** | `POST /sync/copy` | `srcFs: localPath`, `dstFs: remoteFull`, `_filter: { FilterFrom: [filtersFile] }`, **`_async: true`**, **`_group`** (tidak menghapus file di remote) |
| **1-Way Upload (Mirror)** | `POST /sync/sync` | `srcFs: localPath`, `dstFs: remoteFull`, `_filter: { FilterFrom: [filtersFile] }`, **`_async: true`**, **`_group`** (menghapus file di remote yang dihapus lokal) |
| **1-Way Download (Copy/Mirror)** | `POST /sync/copy` atau `/sync/sync` | Kebalikan `srcFs: remoteFull`, `dstFs: localPath` |
| **Polling Status & Progress** | `POST /job/status` & `POST /core/stats` | Polling per 500–1000 ms dengan `{"jobid": id}` dan `{"group": "job/{pairId}"}` untuk speed, persentase, dan file aktif |
| **Cancel Sync** | `POST /job/stop` | `{"jobid": id}` untuk membatalkan sync berjalan secara bersih |
| **Create / Delete Remote** | `POST /config/create` & `/config/delete` | Sertakan `opt: { obscure: true }` untuk password SMB/SFTP/WebDAV; Google Drive via spawn `rclone authorize "drive"` dengan `CancellationToken` + timeout |
| **Test & Quota** | `POST /operations/about` | Bila backend tidak mendukung About (contoh S3/R2), fallback ke `POST /operations/fsinfo` untuk validasi koneksi dan set `SupportsQuota = false` |
| **Remote Folder Picker** | `POST /operations/list` & `/operations/mkdir` | `opt: { dirsOnly: true, noModTime: true, noMimeType: true }` |

#### 6) Spesifikasi Compiler `.gitignore` → `rclone filters-file`

Karena **`.gitignore` bersifat *last-match-wins*** sedangkan **`rclone --filters-file` bersifat *first-match-wins***, konversi baris-per-baris naif akan gagal pada aturan negasi (`!keep.env`). Compiler wajib mengikuti aturan berikut (dan diuji unit test di `Sievra.Tests`):

1. **Normalisasi & Sanitasi:** Trim whitespace, lewati baris kosong & komentar (`#`), paksa forward slash (`/`), buang komentar inline tidak valid.
2. **Konversi Sintaks Pattern:**
   - Leading `/` (anchored ke root): `/build/` → `/build/`, `/secret.txt` → `/secret.txt`.
   - Trailing `/` (direktori di level mana pun): `node_modules/` → `**/node_modules/` (di `rclone` tidak perlu akhiran `/**` pada direktori).
   - Pola tanpa `/` (cocok file atau folder di kedalaman mana pun, termasuk file tanpa ekstensi seperti `Makefile`, `LICENSE`, `.env`): `*.tmp` → `*.tmp`; `Makefile` → `**/Makefile` (bukan `- Makefile/**`).
   - Pola dengan `/` di tengah (`src/temp/*.log`): anchored ke root `/src/temp/*.log`.
3. **Presedensi *First-Match-Wins* (Reordering Negasi `!`):**
   - Evaluasi aturan `.gitignore` sesuai urutannya; setiap aturan negasi `!pattern` dipromosikan ke blok `+ <converted>` **sebelum** blok `- <converted>` yang menaunginya (untuk aturan override dari Custom Rules di atas Dev Presets di atas Auto-Detected files).
   - Urutan blok di `filters-{SyncPairId}.txt`:
     1. `# --- Explicit Includes (+) ---` (negasi `!` dari Custom Rules & file ignore aktif)
     2. `# --- Custom Excludes (-) ---`
     3. `# --- Dev Presets (-) ---`
     4. `# --- Auto-Imported Excludes (-) ---` (`.gitignore`, `.dockerignore`, dst.)
4. **Hash Change Detection:** Hitung hash **SHA-256** (atau MD5 kompatibel `bisync`) dari isi final `filters-{SyncPairId}.txt`. Bandingkan dengan `SyncPair.SavedFilterHash`—jika berbeda, set `RequiresResync = true` dan tampilkan banner `--resync` di UI.

---

### D. `Sievra.Features` (Class Library — `net10.0`)

Setiap folder adalah Vertical Slice lengkap (Handler + Validator; DTO/Request berada di `Sievra.Contracts`).

```text
Sievra.Features/
├── DiskExplorer/
│   ├── GetDrivesHandler.cs                # DriveInfo.GetDrives() + kapasitas bebas
│   └── GetDirectoryContentsHandler.cs     # Lazy-load folder, safe UnauthorizedAccessException, status Synced/Ignored/Modified/Conflict
├── Remotes/
│   ├── GetRemotesHandler.cs
│   ├── AddOAuthRemoteHandler.cs           # rclone authorize "drive" (cancellable) + /config/create
│   ├── AddSmbRemoteHandler.cs             # SMB via /config/create (opt.obscure=true)
│   ├── AddLocalRemoteHandler.cs           # Local/USB path + validasi eksistensi
│   ├── UpdateRemoteHandler.cs             # Ubah DisplayName
│   ├── TestRemoteConnectionHandler.cs     # /operations/about + fallback /operations/fsinfo
│   ├── BrowseRemoteFoldersHandler.cs      # /operations/list (dirsOnly) & /operations/mkdir
│   └── DeleteRemoteHandler.cs             # Guard SyncPairs aktif + /config/delete (+ base remote jika crypt)
├── SyncPairs/
│   ├── GetSyncPairsHandler.cs
│   ├── CreateSyncPairHandler.cs           # Validasi anti-overlap parent/child + auto-scan ignore files
│   ├── UpdateSyncPairHandler.cs           # Ubah ConflictPolicy, SyncIntervalMinutes, Direction
│   ├── TogglePauseSyncPairHandler.cs      # Pause/Resume watcher & scheduler
│   └── DeleteSyncPairHandler.cs           # Stop job aktif, lepas watcher, hapus filters-{id}.txt & DB
├── IgnoreRules/
│   ├── ScanFolderIgnoreFilesHandler.cs    # Baca file ignore root & preview konversi
│   ├── UpdateIgnoreRulesHandler.cs        # Simpan presets/manual/enabled types + kompilasi filter + cek hash
│   └── TestFilterPathHandler.cs           # Evaluasi live path menggunakan engine compiler yang sama persis
└── SyncExecution/
    ├── TriggerSyncHandler.cs              # Enqueue ke Channel<SyncRequest> (bisync / copy / sync)
    ├── StopSyncJobHandler.cs              # POST /job/stop
    └── GetDaemonTelemetryHandler.cs       # Status rcd, queue depth, active transfer stats, ring-buffer logs
```

> **Catatan Strategi Status `DiskExplorer` (Anti UI-Freeze):**
> * Ukuran folder (`Size`) ditampilkan `--` pada listing utama (tidak menghitung rekursif sinkron yang dapat membekukan UI pada folder besar seperti `node_modules`).
> * Status per-item dievaluasi cepat di memori: `Access Denied` (exception/ACL) → `Ignored` (match compiled filter) → `Conflict` (suffix `.conflict*`) → `Modified` (`LastWriteTimeUtc > pair.LastSyncedUtc` atau ada di dirty-set `FileSystemWatcher`) → `Synced` / `Local Only`.

---

### E. `Sievra.UI` (Razor Class Library — `net10.0`)

Berisi seluruh halaman & komponen Blazor (`Pages/`, `Components/`, `Layout/`, `wwwroot/`). **Hanya** mereferensikan `Sievra.Shared.Kernel` dan `Sievra.Contracts`.

#### Pipeline Asset 100% Offline & Kompatibilitas Blazor
1. **Tailwind CSS Lokal:** Build via Tailwind CLI (`npm run build:css` atau MSBuild target) menjadi `wwwroot/css/app.css` — tidak memakai `cdn.tailwindcss.com`.
2. **Font Lokal:** File `.woff2` untuk `Inter` dan `JetBrains Mono` di-bundle di `wwwroot/fonts/`.
3. **Ikon SVG Native Razor:** Gunakan komponen `<SievraIcon Name="..." Class="..." />` berbasis SVG statis (atau paket Blazor SVG icon). **Dilarang** memanggil `lucide.createIcons()` karena mutasi DOM langsung merusak RenderTree diffing Blazor.
4. **Native Folder Picker:** Modal *Add Sync Folder* menyertakan tombol **Browse...** yang memanggil `IFolderPickerService.PickFolderAsync()` (WinUI 3 `FolderPicker` di `Sievra.App`).
5. **Kelengkapan UX Produksi:**
   - First-Run Onboarding & Empty States (0 Destinations / 0 Sync Pairs).
   - Confirmation Dialog untuk aksi destruktif (`Delete Remote`, `Delete Sync Pair`, `Run --resync`, memilih mode `Mirror`).
   - Graceful `Quota N/A` pada card destination tanpa dukungan `/operations/about`.
   - Halaman / Modal **About & Third-Party Licenses** (lisensi MIT `rclone` dan ISC Lucide Icons).
   - Komponen `SievraSelect<T>` mendukung mode pencarian (*searchable*) otomatis bila item > 8.

---

### F. `Sievra.App` (.NET 10 MAUI Blazor Hybrid — Windows Unpackaged)

Berfungsi murni sebagai **Composition Root**, host native Windows, lifecycle `rclone rcd` + Job Object, dan implementasi `IFolderPickerService`.

#### `global.json` (Root Solution)

```json
{
  "sdk": {
    "version": "10.0.404",
    "rollForward": "latestFeature"
  }
}
```

#### Konfigurasi `Sievra.App.csproj`

```xml
<Project Sdk="Microsoft.NET.Sdk.Razor">
  <PropertyGroup>
    <TargetFrameworks>net10.0-windows10.0.19041.0</TargetFrameworks>
    <RuntimeIdentifiers>win-x64</RuntimeIdentifiers>
    <OutputType>WinExe</OutputType>
    <RootNamespace>Sievra.App</RootNamespace>
    <ApplicationTitle>Sievra</ApplicationTitle>
    <ApplicationId>com.sievra.desktop</ApplicationId>
    <WindowsPackageType>None</WindowsPackageType>
    <WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>
    <UseMaui>true</UseMaui>
    <SingleProject>true</SingleProject>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="..\Sievra.Shared.Kernel\Sievra.Shared.Kernel.csproj" />
    <ProjectReference Include="..\Sievra.Contracts\Sievra.Contracts.csproj" />
    <ProjectReference Include="..\Sievra.Infrastructure\Sievra.Infrastructure.csproj" />
    <ProjectReference Include="..\Sievra.Features\Sievra.Features.csproj" />
    <ProjectReference Include="..\Sievra.UI\Sievra.UI.csproj" />
  </ItemGroup>

  <!-- Bundled isolated rclone.exe sidecar (diunduh via scripts/fetch-rclone.ps1) -->
  <ItemGroup Condition="Exists('tools\rclone\rclone.exe')">
    <Content Include="tools\rclone\rclone.exe">
      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
      <CopyToPublishDirectory>PreserveNewest</CopyToPublishDirectory>
    </Content>
  </ItemGroup>
</Project>
```

#### Registrasi DI di `MauiProgram.cs`

```csharp
using Microsoft.EntityFrameworkCore;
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

        // 2. EF Core 10 + SQLite dengan IDbContextFactory (aman untuk concurrency UI + Background Worker)
        builder.Services.AddSingleton<SqlitePragmaInterceptor>();
        builder.Services.AddDbContextFactory<AppDbContext>((sp, opt) =>
        {
            var interceptor = sp.GetRequiredService<SqlitePragmaInterceptor>();
            opt.UseSqlite($"Data Source={paths.DatabasePath};Mode=ReadWriteCreate;Pooling=True")
               .AddInterceptors(interceptor);
        });

        // 3. Custom Mediator + Scan Handlers & Pipeline Behaviors dari Sievra.Features
        builder.Services.AddCustomMediator(typeof(GetDrivesHandler).Assembly);

        // 4. Infrastructure Services (SQL Bootstrap, DPAPI, Rclone Sidecar, Filter Compiler, Watcher, Queue, Scheduler)
        builder.Services.AddSievraInfrastructure();

        // 5. Platform Native Services (WinUI 3 FolderPicker, Window Job Object Lifecycle)
        builder.Services.AddSingleton<IFolderPickerService, WindowsFolderPickerService>();

        return builder.Build();
        // Catatan: DatabaseInitializer.InitializeAsync() & RcloneDaemonService.StartAsync()
        // dijalankan secara async saat App startup (bukan blocking di CreateMauiApp).
    }
}
```

---

## 4. Perintah CLI untuk Membuat Struktur Proyek

```powershell
# 1. Buat solution .slnx
dotnet new sln --format slnx -n Sievra

# 2. Buat proyek di src/ dan tests/
dotnet new classlib -n Sievra.Shared.Kernel -o src/Sievra.Shared.Kernel -f net10.0
dotnet new classlib -n Sievra.Contracts -o src/Sievra.Contracts -f net10.0
dotnet new classlib -n Sievra.Infrastructure -o src/Sievra.Infrastructure -f net10.0
dotnet new classlib -n Sievra.Features -o src/Sievra.Features -f net10.0
dotnet new razorclasslib -n Sievra.UI -o src/Sievra.UI -f net10.0
dotnet new maui-blazor -n Sievra.App -o src/Sievra.App -f net10.0
dotnet new xunit -n Sievra.Tests -o tests/Sievra.Tests -f net10.0

# 3. Daftarkan semua proyek ke Sievra.slnx
dotnet sln Sievra.slnx add `
  src/Sievra.Shared.Kernel/Sievra.Shared.Kernel.csproj `
  src/Sievra.Contracts/Sievra.Contracts.csproj `
  src/Sievra.Infrastructure/Sievra.Infrastructure.csproj `
  src/Sievra.Features/Sievra.Features.csproj `
  src/Sievra.UI/Sievra.UI.csproj `
  src/Sievra.App/Sievra.App.csproj `
  tests/Sievra.Tests/Sievra.Tests.csproj

# 4. Tambahkan referensi antar proyek (strict boundary: UI tidak menyentuh Infrastructure)
dotnet add src/Sievra.Contracts reference src/Sievra.Shared.Kernel
dotnet add src/Sievra.Infrastructure reference src/Sievra.Shared.Kernel src/Sievra.Contracts
dotnet add src/Sievra.Features reference src/Sievra.Shared.Kernel src/Sievra.Contracts src/Sievra.Infrastructure
dotnet add src/Sievra.UI reference src/Sievra.Shared.Kernel src/Sievra.Contracts
dotnet add src/Sievra.App reference src/Sievra.Shared.Kernel src/Sievra.Contracts src/Sievra.Infrastructure src/Sievra.Features src/Sievra.UI
dotnet add tests/Sievra.Tests reference src/Sievra.Shared.Kernel src/Sievra.Contracts src/Sievra.Infrastructure src/Sievra.Features

# 5. Install paket inti di Infrastructure (tanpa EF.Design karena schema pakai DB-First SQL scripts)
dotnet add src/Sievra.Infrastructure package Microsoft.EntityFrameworkCore.Sqlite
dotnet add src/Sievra.Infrastructure package System.Security.Cryptography.ProtectedData

# 6. Unduh sidecar rclone.exe (verifikasi SHA-256)
.\scripts\fetch-rclone.ps1
```

---

## 5. Checklist Keamanan, Kepatuhan & Verifikasi Sebelum Rilis MVP

1. **Zero-Leak Kredensial:** Tidak ada password/OAuth token di SQLite, log, atau argumen command-line proses. Verifikasi `rclone.conf` diawali header `RCLONE_ENCRYPT_V0:`.
2. **Proteksi Data-Loss:**
   - Unit test wajib untuk `.gitignore → rclone` compiler (termasuk negasi `!keep.env`, file tanpa ekstensi `Makefile`, anchored `/dir/`, dan Windows path separator).
   - Validasi anti-overlap path lokal (blokir pair nested parent/child).
   - Guard `--check-access` / drive readiness untuk target USB/Local.
   - Confirmation dialog wajib untuk `Delete`, `--resync`, dan mode `Mirror`.
3. **Clean Process Shutdown:** Pastikan `rclone.exe` selalu ikut mati saat window ditutup maupun saat proses aplikasi dimatikan paksa (via Windows Job Object).
4. **Kepatuhan Lisensi Pihak Ketiga:** Sertakan lisensi **MIT (`rclone`)** dan **ISC (`Lucide Icons`)** di folder distribusi (`THIRD-PARTY-NOTICES.txt`) dan halaman *About / Third-Party Licenses* di dalam aplikasi Sievra.
