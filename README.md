# Antigravity Switcher

> [!WARNING]
> The legacy Switcher, including v1.2.0, accesses Antigravity credentials directly. Google's [Antigravity FAQ](https://antigravity.google/docs/faq/) says this can lead to suspension of Antigravity access. Avoid running these builds. If Google reports `403 access_denied` with `Account Restricted`, check [Google's service restriction page](https://accounts.google.com/info/servicerestricted) for the affected account.

## Antigravity Usage

The standalone Windows viewer in `usage/` uses the installed official CLI. It runs `agy usage --json` only when you click **Xem hạn mức** or **Làm mới**. It does not read saved profiles, switch accounts, export credentials or restart Antigravity.

The percentages belong to the CLI session, which may differ from the Desktop account. For Desktop, use **View Usage**. The viewer displays a dash when the CLI omits a window. It preserves an explicit 0% and never infers a full week from a per-model percentage.

Build on Windows 10 or 11 x64 with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
dotnet test -c Release
dotnet publish usage/AntigravityUsage.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/usage
```

## Legacy Switcher reference

Starting with v1.2.0, Switcher ships without embedded OAuth client credentials. Grouping and local export do not require OAuth configuration. Automatic renewal of expired sessions requires the authorized client settings for that session in the local environment variables `ANTIGRAVITY_SWITCHER_CLIENT_ID` and `ANTIGRAVITY_SWITCHER_CLIENT_SECRET`. Without them, sign in again in the official app when a session expires. Keep these values and account exports out of Git and release archives.

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-blue?logo=windows)](https://github.com/huvny-de/antigravity-switcher)
[![Framework](https://img.shields.io/badge/.NET-10.0%20WPF-purple?logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![Zero Polling](https://img.shields.io/badge/Background%20CPU-0%25%20(No%20Polling)-brightgreen)](#-architecture--security)

A lightweight, translucent modern desktop widget for Windows designed to seamlessly track quotas and switch between multiple Google accounts in **Google Antigravity 2.0** with a single click.

---

## 🌟 Key Features

- **🔄 1-Click Instant Session Switching**:
  - Switch between unlimited ($N$) Google accounts effortlessly without opening a browser or restarting your IDE.
  - Automatically syncs and backs up the active session's latest tokens before applying the target account.
  - Supports Antigravity 2.40 unified sessions and older Windows sessions. Previously saved accounts work without reimporting them.
  
- **📊 Real-time Quota Gauges (Gemini + Claude/GPT)**:
  - Separate **Weekly** and **5-Hour** gauges for both model groups, matching Antigravity's *View Usage* panel.
  - Prefers the local language server's `RetrieveUserQuotaSummary` for the active account when the server exposes an authenticated quota session and confirms the account email. Saved accounts use Google's Cloud Code quota endpoints.
  - If the desktop RPC and Cloud Code summary omit Gemini's weekly bucket, the active account can also use `agy -p /usage --output-format json` from the installed Antigravity CLI. The reading is used when it provides a weekly bucket and the live Windows sign-in still matches.
  - When only a floor is known the gauge shows `≥N%`.
  - Disabled windows (e.g. 5H locked after the weekly limit runs out) are shown as `khoá`, not as 100%.
  - Dynamic status indicators:
    - 🟢 Green (> 40% quota remaining)
    - 🟡 Amber (15% - 40% quota remaining)
    - 🔴 Red (< 15% quota remaining)

- **🏷️ Plan Badges**:
  - Shows each account's subscription tier (`ULTRA`, `PRO`, `PLUS`, `FREE`, multipliers such as `x5` / `x20`) from `loadCodeAssist`.

- **Saved account groups**
  - Use **Ngày tạo** for newest dates first or **Tag / nhóm** for one group per account. **Không nhóm** restores the original order.
  - The date is the day the profile was first saved locally. For older profiles, `≈` marks an estimate based on the last write recorded by Windows when first seen. Click the pencil on a row to correct the date or edit its group.
  - Check rows or a group heading and click **Gán nhóm** to assign the same tag to the selection. A blank name removes the tag.
  - Dates and tags are stored in `%LOCALAPPDATA%\AntigravitySwitcher\profiles.json` under hashed profile identifiers. This file contains no session tokens.

- **📤 Credential JSON Export**
  - **Xuất JSON (n)** exports only checked profiles. **Chọn tất cả** selects every saved profile. An unsaved live session is never added automatically. The download button on a row still exports just that profile.
  - **Danh sách tài khoản** produces `[{"email":"…","refresh_token":"…"}]` and reports profiles without a refresh token.
  - **Bản sao lưu phiên** preserves the session structure for one profile or includes account metadata for several profiles. Both formats omit proxy fields.
  - Exported files contain refresh tokens — keep them private. `antigravity-*.json` is git-ignored so an export saved inside the repo is not committed by accident.

- **🪪 Verified Identities**:
  - Every session's email is confirmed with Google (OAuth userinfo / id_token) instead of trusting the possibly stale `id_token_email` field, so a backup can never overwrite another account's slot.
  - Slots saved under the wrong name by older versions are renamed automatically; the live session's refreshed tokens are synced back into its slot.

- **⏳ Reset Timeline Tracking**:
  - Displays the exact replenishment date and time for each saved account (e.g., `⏳ 5H reset: 03:44 (3h 12m) • Weekly reset: 07/10 (5d 20h)`).
  - Easily decide which account to use first to maximize productivity and quota cycles.

- **🎨 Anti-Confusion Visual Badging**:
  - Generates 2-character smart badges (e.g., `N0`, `NP`, `AH`) based on email formatting.
  - Curated color palettes (Cyan, Violet, Amber, Teal, Rose) ensure similar account names are immediately distinguishable.

- **🛡️ Zero Background Polling (0% CPU)**:
  - No background timers, no daemon threads, no endpoint spamming.
  - In-memory 15-minute caching mechanism queries Google endpoints only on explicit demand or window activation.

- **Legacy storage** uses Windows Credential Manager. The viewer leaves existing entries untouched.

---

## Legacy architecture

- **Credential storage** uses Windows Credential Manager. Switcher selects `gemini:antigravity-unified` when that entry or the migration marker `%USERPROFILE%\.gemini\antigravity-unified-session` exists. Otherwise, it uses `gemini:antigravity`. After migration, a missing unified entry means the user is signed out, even if a legacy entry remains. Switching writes only to the selected entry. Saved profiles keep the `gemini:antigravity_profile_*` prefix.
- **Quota Endpoints**: Queries `v1internal:retrieveUserQuotaSummary`, `v1internal:retrieveUserQuota` and `v1internal:loadCodeAssist` on the Cloud Code endpoint Antigravity itself uses (read from the `language_server` `--cloud_code_endpoint` flag, default `https://daily-cloudcode-pa.googleapis.com`).
- **Identity**: Emails are verified via `https://www.googleapis.com/oauth2/v2/userinfo` (cached per refresh token for the app session).
- **Silent Refresh**: Expired tokens are refreshed against `https://oauth2.googleapis.com/token` using the standard OAuth 2.0 Refresh Token Grant flow.

---

## 📄 License

This project is licensed under the [MIT License](LICENSE).
