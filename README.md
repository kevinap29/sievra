<p align="center">
  <img src="assets/branding/sievra-icon-120.png" alt="Sievra Logo" width="96" height="96" />
</p>

<h1 align="center">Sievra</h1>

<p align="center">
  <strong>Clean Local File Explorer &amp; Multi-Destination Sync Manager for Windows</strong><br />
  .NET 10 MAUI Blazor Hybrid &bull; Isolated <code>rclone rcd</code> Sidecar &bull; Auto-Detect <code>.gitignore</code> &bull; Windows DPAPI
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-GPLv3-0D9488.svg" alt="License: GPL-3.0" /></a>
  <a href="PRIVACY.md"><img src="https://img.shields.io/badge/Privacy-Local--First%20%7C%20Zero%20Telemetry-10B981.svg" alt="Privacy: Local-First" /></a>
  <a href="https://www.paypal.com/paypalme/mainapidev"><img src="https://img.shields.io/badge/Donate-PayPal-00457C.svg" alt="Donate via PayPal" /></a>
</p>

---

**Sievra** is a free, open-source Windows desktop application (`.NET 10 MAUI Blazor Hybrid`, Unpackaged) for browsing local disks and managing 2-way or 1-way file synchronization across multiple backup destinations (**Google Drive, NAS SMB, and Local/USB Drives** in Phase 1 MVP; S3/R2, SFTP, WebDAV, and `rclone crypt` in Phase 2). Powered by an isolated **`rclone rcd`** sidecar with **Auto-Detect `.gitignore`** smart filtering and **Windows DPAPI** credential protection.

## Architecture, Privacy & Documentation
- Full Architecture Blueprint (v2.0) & Phase 1 / Phase 2 Roadmap: [docs/Sievra-Architecture.md](docs/Sievra-Architecture.md)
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

# 5. Package Windows Installer (Velopack + auto-fetch rclone.exe + auto-update)
.\scripts\package-velopack.ps1 -Version 1.0.0 -UpdateFeedUrl "https://github.com/<owner>/<repo>"
```

## Windows Installer & Auto-Update (Velopack)
- **Automated Bundling:** `scripts/package-velopack.ps1` (and the `EnsureBundledRclone` MSBuild target during `dotnet publish`) automatically downloads and SHA-256 verifies `rclone.exe`, compiles offline Tailwind CSS, runs tests, and packages `Sievra-win-Setup.exe` & `Sievra-win-Portable.zip` with the application icon via `vpk pack`.
- **GitHub Releases CI/CD:** Push a SemVer tag (e.g., `git tag v1.0.0 && git push origin v1.0.0`) or manually trigger `.github/workflows/release-windows.yml` to publish installers and delta auto-update packages.
- **In-App Updates:** Open **About & Licenses** inside Sievra to check, download, and install updates (automatically stops the `rclone rcd` sidecar before restarting).

## Support Development
Sievra is developed free and open-source under the **GPL-3.0** license with zero ads, paywalls, or telemetry. If Sievra helps your backup workflow, you can voluntarily support ongoing development via PayPal:

- **Donate via PayPal:** [https://www.paypal.com/paypalme/mainapidev](https://www.paypal.com/paypalme/mainapidev)

## License & Third-Party Notices
- Sievra is licensed under the **GNU General Public License v3.0 (GPL-3.0)** — see [LICENSE](LICENSE).
- Sievra incorporates/bundles `rclone` (MIT), icons based on `Lucide Icons` (ISC), and `Velopack` (MIT). Full attributions are available in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) and the in-app *About & Licenses* dialog.
