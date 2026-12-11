# Antigravity Switcher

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

- **📤 Credential JSON Export**:
  - `⤓` on a card exports that one account; `⤓ Xuất JSON` exports every saved account into one file.
  - Two formats, picked in the export dialog:
    - **Full backup** — the Antigravity credential (same shape as `gemini:antigravity`), or a list of them with email, plan and target.
    - **Token list** — `[{"email":"…","refresh_token":"…","proxy_url":"…"}]`, one account per line. The optional `proxy_url` (`socks5://`, `socks4://`, `http://`, `https://`) is written to every entry; leave it blank for `""`.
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

- **🔒 100% Policy-Compliant & Native**:
  - Pure native implementation; no proxy servers, no man-in-the-middle token interceptors, no unauthorized rotation.
  - Follows standard **RFC 8252 (OAuth 2.0 for Native Apps)** with official Google OAuth Client specifications.
  - Credentials stored securely in **Windows Credential Manager** (`Advapi32.dll`).

---

## 🚀 Quick Start (Pre-built Binary)

1. Go to the [Releases](https://github.com/huvny-de/antigravity-switcher/releases) page.
2. Download `AntigravitySwitcher-win-x64.zip`.
3. Extract the folder anywhere on your Windows PC.
4. Run `AntigravitySwitcher.exe`.
   *(No .NET runtime or SDK installation required — self-contained executable).*

> **Prerequisite**: Google Antigravity 2.0 must be installed and signed in to at least one account.

---

## 📖 How to Use

1. **Save Your First Account**:
   - Open Antigravity and sign in to your primary Google account.
   - Launch `Antigravity Switcher` and click **`➕ Lưu tài khoản`**. Your account will appear with the active badge `● ĐANG DÙNG`.

2. **Add Additional Accounts ($N$ accounts)**:
   - In Antigravity, sign out and sign in to your second Google account.
   - In `Antigravity Switcher`, click **`➕ Lưu tài khoản`**.
   - Repeat for as many accounts as you need.

3. **Switch Between Accounts**:
   - Simply click **`⇄ Đổi sang`** next to any saved account.
   - The core language server updates within 2 seconds.

---

## 🛠️ Building from Source

### Prerequisites
- [.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (or later)
- Windows 10/11 x64

### Build & Publish
```powershell
# Clone the repository
git clone https://github.com/huvny-de/antigravity-switcher.git
cd antigravity-switcher

# Publish standalone single-file binary
dotnet publish app/app.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

The compiled standalone executable and runtime assets will be generated in `./publish`.

---

## 🏛️ Architecture & Security

- **Credential Storage**: Uses Windows Native `Advapi32.dll` APIs (`CredReadW`, `CredWriteW`, `CredDeleteW`, `CredEnumerateW`) targeting `gemini:antigravity` and namespaced profiles `gemini:antigravity_profile_*`.
- **Quota Endpoints**: Queries `v1internal:retrieveUserQuotaSummary`, `v1internal:retrieveUserQuota` and `v1internal:loadCodeAssist` on the Cloud Code endpoint Antigravity itself uses (read from the `language_server` `--cloud_code_endpoint` flag, default `https://daily-cloudcode-pa.googleapis.com`).
- **Identity**: Emails are verified via `https://www.googleapis.com/oauth2/v2/userinfo` (cached per refresh token for the app session).
- **Silent Refresh**: Expired tokens are refreshed against `https://oauth2.googleapis.com/token` using the standard OAuth 2.0 Refresh Token Grant flow.

---

## 📄 License

This project is licensed under the [MIT License](LICENSE).
