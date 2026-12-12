# Custom Google Drive OAuth Setup Guide for Sievra

This guide explains how to create your own **Google Drive OAuth Client ID & Client Secret** in Google Cloud Console and connect it to **Sievra**.

> **Why use your own OAuth credentials?**
> 1. **Long-term reliability:** `rclone`'s built-in shared `client_id` is increasingly restricted and subject to deprecation by Google.
> 2. **Dedicated API quota:** Avoids Google's shared rate limits (10 requests/second), making large folder synchronization significantly faster and more reliable.
> 3. **Secure by design:** In Sievra, `client_id` and `client_secret` are passed via process environment variables (`RCLONE_DRIVE_CLIENT_ID` / `RCLONE_DRIVE_CLIENT_SECRET`)—never via CLI arguments—and stored encrypted with **Windows DPAPI** in `%LocalAppData%\Sievra\rclone.conf` (never stored in SQLite).

---

## Prerequisites
- A Google account to access [Google Cloud Console](https://console.cloud.google.com/) *(does not need to be the same Google account as your backup destination Drive)*.
- **Sievra** with its bundled `rclone.exe` sidecar present (via `.\scripts\fetch-rclone.ps1` or the Velopack Windows installer).

---

## Step 1 — Create a Project & Enable Google Drive API
1. Open [Google Cloud Console](https://console.cloud.google.com/) and sign in with your Google account.
2. Click the project selector dropdown in the top-left corner → **New Project**.
3. Enter a **Project name** (e.g., `Sievra-Sync`) → click **Create**, and make sure the new project is actively selected.
4. In the left navigation menu, go to **APIs & Services → Library**.
5. Search for **`Google Drive API`**, open its page, and click **Enable**.

---

## Step 2 — Configure the OAuth Consent Screen (Google Auth Platform)
6. Open **Google Auth Platform** (or **APIs & Services → OAuth consent screen**) → click **Get started**:
   - **App name:** `Sievra`
   - **User support email:** select your email address
   - **Audience:** select **External** *(for personal Gmail accounts; choose **Internal** only if you use Google Workspace and your target Drive is within the same organization)*
   - **Contact Information:** enter your email address → accept the terms → click **Create**.
7. Open **Data Access** in the left panel → click **Add or remove scopes**:
   - Select or add via *Manually add scopes*:
     - `https://www.googleapis.com/auth/drive` *(required — read/write/delete access for synchronization)*
     - `https://www.googleapis.com/auth/docs` *(optional — Google Docs export support)*
     - `https://www.googleapis.com/auth/drive.metadata.readonly` *(optional — metadata inspection)*
   - Click **Add to table → Update → Save**.
8. Open **Audience** in the left panel → scroll to **Test users** → click **+ Add users** → enter the Gmail address of the Google Drive account you want to connect to Sievra → click **Save**.

---

## Step 3 — Choose Publishing Status (*Testing* vs. *In Production*)
9. Still under **Audience**, pick the mode that fits your needs:
   - **Option A — Stay in `Testing` (fastest setup):** Works immediately for emails listed in *Test users*, but **Google automatically expires refresh tokens every 7 days**, requiring weekly re-authentication.
   - **Option B — Click `Publish App` (recommended for daily use):** Refresh tokens remain valid long-term. For personal use, you do **not** need to submit the app for Google verification—simply bypass the unverified app warning once during sign-in (*Advanced → Go to Sievra (unsafe)*).
     - *Note:* If the **Publish App** button is disabled (grayed out), open **Branding** in the left panel, fill in *Application home page*, *Privacy policy link* (you can point to `PRIVACY.md` in your GitHub repository), and *Authorized domains*, upload `assets/branding/sievra-icon-120.png` if desired, click **Save**, then return to **Audience → Publish App**.

---

## Step 4 — Create an OAuth Client ID (*Desktop app*)
10. Open **Clients** (or **APIs & Services → Credentials → + Create Credentials → OAuth client ID**).
11. Select **Application type: `Desktop app`**.
    > **Important:** Do **not** choose *Web application*. **`Desktop app`** automatically permits `rclone authorize`'s loopback redirect (`http://127.0.0.1:53682/`) without manual Redirect URI configuration.
12. Enter a client name (e.g., `Sievra Desktop`) → click **Create**.
13. Copy and temporarily keep:
    - **Client ID** (example format: `1234567890-xxxx.apps.googleusercontent.com`)
    - **Client Secret** (example format: `GOCSPX-xxxxxxxxxxxx`)

---

## Step 5 — Connect in Sievra
14. Launch **Sievra**.
15. Navigate to **Destinations** → click **Add Destination** → select the **Google Drive** tab.
16. Enter a **Display Name** (e.g., `Primary Google Drive`).
17. Expand **"Custom Google OAuth Client ID / Secret (Optional)"** and paste your:
    - **Client ID**
    - **Client Secret**
18. Click **Sign in with Google**. Your default browser will open automatically to `http://127.0.0.1:53682/auth`:
    - Select the Google account you want to synchronize.
    - If Google displays *"Google hasn't verified this app"* (normal for a personal unverified OAuth app), click **Advanced → Go to Sievra (unsafe)** → check the Google Drive permission box → click **Continue**.
    - Wait until the browser shows `Success! All done.`, then return to Sievra until the button changes to **✓ Authorized**.
19. Click **Connect & Save**. Sievra stores your configuration (`client_id`, `client_secret`, `scope: drive`, and `token`) in the DPAPI-encrypted `%LocalAppData%\Sievra\rclone.conf` and immediately verifies connectivity and Drive quota.

---

## Troubleshooting

| Symptom | Cause | Resolution |
| :--- | :--- | :--- |
| **`Error 403: access_denied`** in browser | App is in *Testing* mode and the signing-in email is not listed under **Test users**. | Add that email under Google Cloud Console → *Audience → Test users* (Step 8). |
| **Must re-authenticate every 7 days** | Google limits refresh tokens to 7 days for apps in *Testing* mode. | Switch to *In Production* via **Publish App** (Step 9), then remove and re-add the destination to issue a long-lived token. |
| **Browser fails to redirect to `127.0.0.1:53682`** | Port `53682` is blocked by local firewall or the OAuth client type was set to *Web application*. | Ensure the OAuth client type is **`Desktop app`** (Step 11) and allow loopback `127.0.0.1` traffic in Windows Firewall. |
| **Migrating from default `rclone` OAuth to Custom OAuth** | OAuth tokens are cryptographically bound to the `client_id` that issued them. | Create a new destination (or delete the old one after detaching sync pairs) and complete **Sign in with Google** using the new Client ID & Secret. |
| **`Bundled rclone.exe is missing` message** | The `rclone.exe` sidecar has not been fetched in a local dev build. | Run `.\scripts\fetch-rclone.ps1` from the repository root and restart Sievra. |

---

## Related Source References in Sievra
- Custom OAuth UI Form: `src/Sievra.UI/Components/AddDestinationModal.razor`
- `rclone authorize "drive"` execution via env vars: `src/Sievra.Infrastructure/Rclone/RcloneOAuthService.cs`
- Persisting `client_id` & `client_secret` to `rclone.conf`: `src/Sievra.Infrastructure/Rclone/RclonePayloadBuilder.cs`
