# Sievra — Clean Local File Explorer & Multi-Destination Sync

**Sievra** adalah aplikasi desktop Windows (`.NET 10 MAUI Blazor Hybrid`, Unpackaged) untuk menjelajahi seluruh disk lokal dan mengelola sinkronisasi 2 arah maupun 1 arah ke berbagai tujuan backup (**Google Drive, NAS SMB, hingga Local/USB Drive** pada Fase 1 MVP; S3/R2, SFTP, WebDAV, dan `rclone crypt` pada Fase 2) berbasis sidecar **`rclone rcd`** dengan **Auto-Detect `.gitignore`** dan konfigurasi terenkripsi **Windows DPAPI**.

## Arsitektur & Dokumentasi
- Blueprint Arsitektur lengkap (v2.0) + Roadmap Fase 1 & Fase 2: [docs/Dokumentasi-Arsitektur-Sievra.md](docs/Dokumentasi-Arsitektur-Sievra.md)
- Aturan pengembangan & struktur proyek: [AGENTS.md](AGENTS.md)

## Prasyarat Build (Windows)
- `.NET 10 SDK` (dipin ke `10.0.404` melalui `global.json`) + `.NET MAUI` workload/SDK
- `Node.js` + `npm` (untuk build offline Tailwind CSS di `src/Sievra.UI`)

## Menjalankan & Build Lokal
```powershell
# 1. Unduh sidecar rclone.exe terisolasi (terverifikasi SHA-256)
.\scripts\fetch-rclone.ps1

# 2. Build offline Tailwind CSS
Push-Location src/Sievra.UI
npm install
npm run build
Pop-Location

# 3. Build Windows Desktop App (.NET 10 MAUI Blazor Hybrid Unpackaged)
dotnet build src/Sievra.App/Sievra.App.csproj -f net10.0-windows10.0.19041.0

# 4. Jalankan seluruh Unit & Integration Tests
dotnet test tests/Sievra.Tests/Sievra.Tests.csproj

# 5. Bungkus Windows Installer (Velopack + auto-fetch rclone.exe + auto-update)
.\scripts\package-velopack.ps1 -Version 1.0.0 -UpdateFeedUrl "https://github.com/<owner>/<repo>"
```

## Windows Installer & Auto-Update (Velopack)
- **Bundling Otomatis:** `scripts/package-velopack.ps1` (dan MSBuild target `EnsureBundledRclone` saat `dotnet publish`) otomatis mengunduh + memverifikasi SHA-256 `rclone.exe`, mengkompilasi Tailwind CSS offline, menjalankan test, lalu membungkus `Sievra-win-Setup.exe` & `Sievra-win-Portable.zip` lewat `vpk pack`.
- **GitHub Releases CI/CD:** Push tag SemVer (mis. `git tag v1.0.0 && git push origin v1.0.0`) atau jalankan workflow `.github/workflows/release-windows.yml` secara manual untuk mempublikasikan installer + paket delta auto-update.
- **Di Dalam Aplikasi:** Buka dialog **About & Licenses** untuk mengecek, mengunduh, dan menerapkan update (secara otomatis menghentikan sidecar `rclone rcd` terlebih dahulu sebelum restart).

## Lisensi Pihak Ketiga
Sievra menggunakan `rclone` (lisensi MIT) dan ikon berbasis `Lucide Icons` (lisensi ISC). Detail lisensi tersedia di `THIRD-PARTY-NOTICES.txt` dan dialog *About / Third-Party Licenses* di dalam aplikasi.
