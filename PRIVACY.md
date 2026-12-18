# Privacy Policy — Sievra

**Effective Date:** December 12, 2026  
**Project:** Sievra — Local File Explorer & Multi-Destination Sync Manager  
**Maintainer:** mainapidev and Sievra Contributors  
**License:** GNU General Public License v3.0 (GPL-3.0)

## 1. Local-First Principle (Zero Telemetry)
Sievra is a free, open-source, local-first desktop application for Windows.

- **No telemetry or analytics:** Sievra does **not** collect, track, sell, or transmit usage analytics, crash telemetry, filenames, directory structures, or personal data to the developers or any third-party analytics service.
- **No Sievra backend servers:** Sievra does not operate central servers that store your files, credentials, or sync metadata. All sync operations happen directly between your device and the storage providers you explicitly configure.

## 2. Data Stored Locally on Your Device
All application state is stored exclusively under your local Windows user profile (`%LocalAppData%\Sievra\`):

- **`sievra.db` (SQLite):** Stores display names, remote identifiers, local/remote folder paths, sync settings, ignore rules, and local sync run history. **No passwords or OAuth tokens are stored in SQLite.**
- **`rclone.conf` & `master.key`:** Cloud OAuth tokens and storage credentials (such as NAS SMB credentials) are stored in an isolated `rclone.conf` file encrypted by `rclone`, whose master key is protected using **Windows DPAPI (`CurrentUser`)**.
- **`filters/` & `bisync-workdir/`:** Stores compiled `.gitignore`-derived filter files and `rclone bisync` state listings locally.

## 3. Third-Party Storage Providers & Google Drive API
When you explicitly choose to connect an external storage provider:

- **Google Drive (OAuth 2.0):** Sievra spawns `rclone authorize "drive"` in your system browser to authenticate directly with Google's OAuth 2.0 servers. The resulting OAuth token is saved only in your locally encrypted `rclone.conf` file and is used exclusively to list folders, check storage quota, and synchronize the specific local/remote folder pairs you configure.
  - Sievra's use and transfer of information received from Google APIs adheres to the [Google API Services User Data Policy](https://developers.google.com/terms/api-services-user-data-policy), including the Limited Use requirements.
  - You can revoke Sievra's Google Drive access at any time from your [Google Account Permissions](https://myaccount.google.com/permissions) page and by deleting the remote inside Sievra.
- **NAS (SMB) & Local / External Drives:** Connections occur directly over your local network or local filesystem without routing through external servers.

## 4. Application Updates (Velopack)
If you install Sievra using the official Windows installer and explicitly click **Check for Updates**, Sievra queries the configured HTTPS release feed (such as GitHub Releases) to check version metadata and download signed/packaged update bundles. No personal or file data is transmitted during update checks.

## 5. External Links & Voluntary Donations
If you choose to click an optional support link (such as **Ko-fi** or **Trakteer**), Sievra opens your default system web browser to the external website (`https://ko-fi.com/kevinap29` or `https://trakteer.id/kevinap29`). Any interaction on external websites is governed by that website's own privacy policy.

## 6. Data Deletion
You remain in full control of your data at all times:
- Removing a destination or sync pair inside Sievra removes its corresponding local configuration.
- Uninstalling Sievra and deleting `%LocalAppData%\Sievra\` permanently removes all locally stored databases, encrypted credentials, and logs from your device.

## 7. Contact
If you have privacy questions or security concerns, please open an issue on the official Sievra public GitHub repository.
