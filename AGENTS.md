# AGENTS.md — Sievra (.NET 10 MAUI Blazor Hybrid)

## Architecture & Stack
- **Product:** Sievra — Windows desktop local file explorer & multi-destination sync manager (`rclone rcd` sidecar + auto-detect `.gitignore`).
- **Target:** `.NET 10` (pinned in `global.json` to `10.0.404`), `.NET MAUI Blazor Hybrid` (`net10.0-windows10.0.19041.0`, `WindowsPackageType=None`, Unpackaged `win-x64`).
- **Solution (`Sievra.slnx`):**
  - `src/Sievra.Shared.Kernel` — Custom Mediator (cached generic wrapper, no `MethodInfo.Invoke`), `Result`/`Result<T>`, `AppPaths` (`%LocalAppData%\Sievra`).
  - `src/Sievra.Contracts` — Pure DTOs, Commands, Queries, Enums, `IFolderPickerService`, `IAppUpdateService`.
  - `src/Sievra.Infrastructure` — EF Core 10 + SQLite (`IDbContextFactory<AppDbContext>` + `SqlitePragmaInterceptor`), DB-first SQL scripts (`PRAGMA user_version`), DPAPI + `rclone.conf` encryption, dynamic-port authenticated `rclone rcd` sidecar + Windows Job Object, `.gitignore → rclone` filter compiler, `FileSystemWatcher` + debounce + `Channel<SyncRequest>` + periodic sync scheduler.
  - `src/Sievra.Features` — Vertical Slice handlers (`DiskExplorer`, `Remotes`, `SyncPairs`, `IgnoreRules`, `SyncExecution`).
  - `src/Sievra.UI` — Razor Class Library, offline Tailwind CSS (`wwwroot/css/app.css`), native Razor SVG icons (`SievraIcon.razor`, never `lucide.createIcons()`). **MUST NOT reference `Sievra.Infrastructure` or `Sievra.Features`.**
  - `src/Sievra.App` — MAUI Blazor Hybrid composition root, Velopack bootstrap (`DISABLE_XAML_GENERATED_MAIN` + `Platforms/Windows/Program.cs`), WinUI 3 `FolderPicker`, window lifecycle shutdown.
  - `tests/Sievra.Tests` — xUnit tests.

## Non-Negotiable Rules
1. **DB-First + EF Core 10:** Use EF Core 10 + LINQ (`IDbContextFactory<AppDbContext>`, `.AsNoTracking()` for reads) for all queries/CRUD. Manage SQLite schema ONLY via idempotent SQL scripts in `src/Sievra.Infrastructure/Persistence/Scripts/` tracked by `PRAGMA user_version` inside `BEGIN IMMEDIATE` transactions. **NO EF Core Code-First Migrations.**
2. **Security (`rclone` & DPAPI):** Never store passwords/OAuth tokens in SQLite, logs, or CLI arguments. Run `rclone rcd` on a dynamic free localhost port (`127.0.0.1:<port>`) with random per-session `RCLONE_RC_USER` / `RCLONE_RC_PASS` (never `--rc-no-auth`). Encrypt `rclone.conf` explicitly on first-run (`rclone config encryption set`). Bind `rclone.exe` to a Windows Job Object.
3. **Async Sync:** Always invoke `/sync/bisync`, `/sync/copy`, `/sync/sync` with `"_async": true` + `"_group"`, polling `/job/status` & `/core/stats`.
4. **Filter Compiler:** Convert `.gitignore` (*last-match-wins*) to `rclone --filters-file` (*first-match-wins*) via reverse per-source order (`Custom → Presets → Nested deepest-to-root`), real `rclone` unanchored patterns (NEVER prepend `**/`), `/**` for trailing-slash dirs, dual file + `/**` dir rules for unslashed patterns (`Makefile`, `node_modules`, `.next`), and `_filter.IgnoreCase = true` on Windows.
5. **Offline UI & Blazor Safety:** Zero CDN links in `Sievra.UI`/`Sievra.App`. Use native Razor SVG components instead of `lucide.createIcons()`. Support Light & Dark mode, empty/loading/error states, confirmation dialogs for destructive actions, and searchable `SievraSelect` when items > 8.

## Commands & Environment Notes
- Always set `$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"` in sandboxed shells.
- Fetch pinned `rclone.exe`: `.\scripts\fetch-rclone.ps1`
- Build Tailwind CSS (in `src/Sievra.UI`): `npm run build`
- Build Windows App: `dotnet build src/Sievra.App/Sievra.App.csproj -f net10.0-windows10.0.19041.0`
- Run Unit Tests: `dotnet test tests/Sievra.Tests/Sievra.Tests.csproj`
- Package Windows Installer (Velopack + auto-fetch `rclone.exe`): `.\scripts\package-velopack.ps1 -Version 1.0.0`

## Full Blueprint
- Detailed v2.0 architecture, Phase 1 vs Phase 2 roadmap, and RC API contracts: `docs/Sievra-Architecture.md`
- Custom Google Drive OAuth setup guide: `docs/Google-Drive-Custom-OAuth-Guide.md`
