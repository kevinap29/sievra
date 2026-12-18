<p align="center">
  <img src="assets/branding/sievra-icon-120.png" alt="Sievra Logo" width="96" height="96" />
</p>

<h1 align="center">Sievra</h1>

<p align="center">
  <strong>Clean Local File Explorer &amp; Multi-Destination Sync Manager for Windows</strong><br />
  .NET 10 MAUI Blazor Hybrid &bull; Isolated <code>rclone rcd</code> Sidecar &bull; Auto-Detect <code>.gitignore</code> &bull; Windows DPAPI
</p>

<p align="center">
  <a href="https://github.com/kevinap29/sievra/releases/latest"><img src="https://img.shields.io/github/v/release/kevinap29/sievra?color=0D9488&label=Release" alt="Latest Release" /></a>
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4.svg" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Platform-Windows%20x64-0078D6.svg" alt="Windows x64" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-GPLv3-0D9488.svg" alt="License: GPL-3.0" /></a>
  <a href="PRIVACY.md"><img src="https://img.shields.io/badge/Privacy-Local--First%20%7C%20Zero%20Telemetry-10B981.svg" alt="Privacy: Local-First" /></a>
  <a href="https://ko-fi.com/kevinap29"><img src="https://img.shields.io/badge/Ko--fi-Support-FF5E5B?logo=ko-fi&logoColor=white" alt="Support on Ko-fi" /></a>
  <a href="https://trakteer.id/kevinap29"><img src="https://img.shields.io/badge/Trakteer-Support%20Indonesia-BE1E2D" alt="Support on Trakteer" /></a>
</p>

---

**Sievra** is a free, open-source, local-first Windows desktop application (`.NET 10 MAUI Blazor Hybrid`, Unpackaged) for browsing local disks and managing 2-way (`bisync`) or 1-way (`copy` / `mirror`) file synchronization across **Google Drive, NAS SMB, and Local/USB Drives** — powered by an isolated **`rclone rcd`** sidecar with **Auto-Detect `.gitignore`** (including nested ignore files) and **Windows DPAPI** credential protection.

## Key Features
- **Multi-Destination Sync:** Sync folders with Google Drive (OAuth2 + optional custom Client ID/Secret), NAS SMB shares, and External USB/Local drives with bounded parallel sync jobs (`MaxConcurrentJobs = 2`), real-time `FileSystemWatcher` debounce, and periodic remote pulls.
- **Smart `.gitignore → rclone` Filtering:** Auto-detects root and nested ignore files (`.gitignore`, `.dockerignore`, `.eslintignore`, `.prettierignore`, `.npmignore`, `.gdignore`), Dev Presets, and Custom Rules with live path testing and SHA-256 filter-hash `--resync` safety guards.
- **Operational Safety Controls:** **Dry-Run Preview (`--dry-run`)** modal to inspect planned copies/updates/deletes before running `--resync` or `Mirror` syncs, plus a dedicated **Conflict Resolution UI (`/conflicts`)** to review and resolve `.conflict1`/`.conflict2` files safely.
- **Daily-Driver Windows Desktop:** Single-instance protection, **System Tray** minimize-to-tray (`Open` / `Pause All` / `Preferences` / `Quit`) with tray alerts for conflicts/errors, **Start with Windows (`--autostart`)**, **Auto-Maximized** launch, Windows Sleep/Resume watchdog grace, and scrubbed rolling file logs.
- **Local-First Security:** Zero telemetry, dynamic localhost port with per-session Basic Auth (`RCLONE_RC_USER`/`RCLONE_RC_PASS`), DPAPI-encrypted `rclone.conf`, and Windows Job Object process isolation.

## Architecture, Changelog & Documentation
- Release History & Changelog: [CHANGELOG.md](CHANGELOG.md)
- Full Architecture Blueprint (v2.0) & Shipped vs. Next Roadmap: [docs/Sievra-Architecture.md](docs/Sievra-Architecture.md)
- Custom Google Drive OAuth Setup Guide: [docs/Google-Drive-Custom-OAuth-Guide.md](docs/Google-Drive-Custom-OAuth-Guide.md)
- Privacy Policy (Local-First / Zero Telemetry): [PRIVACY.md](PRIVACY.md)
- Development Guidelines & Project Layout: [AGENTS.md](AGENTS.md)

## Build Prerequisites (Windows)
- `.NET 10 SDK` (pinned to `10.0.404` via `global.json`) + `.NET MAUI` workload/SDK
- `Node.js` + `npm` (for building offline Tailwind CSS in `src/Sievra.UI`)

## Build & Run Locally
```powershell
# 1. Download isolated rclone.exe sidecar (SHA-256 verified)
.\scripts\fetch-rclone.ps1

# 2. Build offline Tailwind CSS
Push-Location src/Sievra.UI
npm install
npm run build
Pop-Location

# 3. Build Windows Desktop App (.NET 10 MAUI Blazor Hybrid Unpackaged)
dotnet build src/Sievra.App/Sievra.App.csproj -f net10.0-windows10.0.19041.0

# 4. Run all Unit & Integration Tests
dotnet test tests/Sievra.Tests/Sievra.Tests.csproj

# 4b. (Optional) Run real-binary rclone.exe E2E filter & dry-run tests
$env:SIEVRA_RUN_RCLONE_E2E = "1"; dotnet test tests/Sievra.Tests/Sievra.Tests.csproj --filter Category=E2E

# 5. Package Windows Installer (Velopack + auto-fetch rclone.exe + auto-update)
.\scripts\package-velopack.ps1 -Version 1.0.4 -UpdateFeedUrl "https://github.com/kevinap29/sievra"
```

## Windows Installer & Auto-Update (Velopack)
- **Automated Bundling:** `scripts/package-velopack.ps1` (and the `EnsureBundledRclone` MSBuild target during `dotnet publish`) automatically downloads and SHA-256 verifies `rclone.exe`, compiles offline Tailwind CSS, runs tests, and packages `Sievra-win-Setup.exe` & `Sievra-win-Portable.zip` with the application icon via `vpk pack`.
- **GitHub Releases CI/CD:** Push a SemVer tag (e.g., `git tag v1.0.0 && git push origin v1.0.0`) or manually trigger `.github/workflows/release-windows.yml` to publish installers and delta auto-update packages.
- **In-App Updates:** Open **About & Licenses** inside Sievra to check, download, and install updates (automatically stops the `rclone rcd` sidecar before restarting).

## ❤️ Support Development
Sievra is developed free and open-source under the **GPL-3.0** license with zero ads, paywalls, or telemetry. If Sievra helps your backup workflow, consider supporting ongoing development:

- **Global (PayPal / Cards):** [Support on Ko-fi](https://ko-fi.com/kevinap29)
- **Indonesia (QRIS / GoPay / OVO / DANA):** [Traktir Kopi di Trakteer](https://trakteer.id/kevinap29)

## License & Third-Party Notices
- Sievra is licensed under the **GNU General Public License v3.0 (GPL-3.0)** — see [LICENSE](LICENSE).
- Sievra incorporates/bundles `rclone` (MIT), icons based on `Lucide Icons` (ISC), and `Velopack` (MIT). Full attributions are available in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) and the in-app *About & Licenses* dialog.
