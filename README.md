# Antigravity Switcher

A Windows desktop app for managing Google Antigravity profiles. The WPF interface is in Vietnamese. Each profile shows its quota, plan, proxy and last model test when available.

> [!WARNING]
> Switcher reads and updates Antigravity sessions in Windows Credential Manager. Changing the active account can affect both Antigravity and `agy` under the same Windows user. Review the [Antigravity FAQ](https://antigravity.google/docs/faq/) before using saved credentials outside the official app.

## Build and run

Use Windows x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Install [Antigravity and agy](https://antigravity.google/docs/install/) for the account you use on Windows. CLI login and model tests require `agy`. Desktop sign-in uses Antigravity 2.0. The dedicated login browser supports Chrome and Edge.

```powershell
dotnet test -c Release
dotnet run --project app/app.csproj -c Release
```

To build a self-contained executable, run

```powershell
dotnet publish app/app.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o publish
```

Launch `publish/AntigravitySwitcher.exe`. Publish only the executable if you distribute a build. The output directory may also contain local files.

## Updates from GitHub

Open **Cập nhật** next to **Làm mới** to see your version and the last check. On packaged Windows x64 builds, **Tự cập nhật** checks [the latest stable release](https://github.com/huvny-de/antigravity-switcher/releases/latest) at startup and every six hours by default. Turn it off for manual **Kiểm tra** and **Tải và cài**. The preference is per Windows user. A source build can check the version manually. Separate OAuth launcher windows never run the updater.

Switcher downloads the ZIP and its SHA-256 from the same GitHub release over HTTPS. It trusts this repository's release publishers. The checksum detects corruption and is not an independent publisher signature. The updater sends no Google profile data, session tokens or profile proxy credentials. It accepts one Windows x64 executable matching the release version and replaces the installed file in a writable directory.

The current session continues until you exit. Use **Mở lại** to restart immediately when idle. If Switcher is providing a proxy, finish those sessions before closing and reopening it. To roll back, close Switcher, rename the current executable, then rename `AntigravitySwitcher.exe.previous.bak` to `AntigravitySwitcher.exe`. To prevent reinstallation, turn off automatic updates before exiting or create an empty `%LOCALAPPDATA%\AntigravitySwitcher\auto-update.off` file before restarting.

### Publishing a release

1. Set `Version` in `app/app.csproj` to a higher `major.minor.patch` version. Run `./scripts/Build-Release.ps1` in PowerShell on Windows x64 to test and package locally.
2. Commit the reviewed source and push the matching `vX.Y.Z` tag. The [release workflow](.github/workflows/release.yml) checks the tag, runs the tests and publishes only `AntigravitySwitcher-win-x64.zip` and `AntigravitySwitcher-win-x64.zip.sha256`. The ZIP contains only `AntigravitySwitcher.exe`. The checksum file contains the ZIP's 64 hexadecimal SHA-256 characters.
3. Protect release tags and restrict publishing access. Consider enabling [immutable releases](https://docs.github.com/en/code-security/concepts/supply-chain-security/immutable-releases). Older installations without the updater need a one-time manual upgrade.

## Manage profiles

| Control | What it does |
| --- | --- |
| **Thêm Gmail** | Choose a separate environment and sign in with **agy CLI** or **Antigravity 2.0**. The signed-in session stays there. |
| **Lưu hiện tại** | Verify and save the active Antigravity session. Updating an existing profile keeps its group, notes, star and test history. |
| **Đổi sang** | Save the outgoing session, verify the destination email and switch the shared sign-in. Switcher may restart the current user's language server. |
| **Làm mới** | Refresh quota, plan and reset times. A missing quota window means no reading was available. |
| **Test model** | Check the active `agy` email and send a short prompt requesting an OK reply. Tests use model quota. The model list is cached for 24 hours per account and proxy. |
| **Xuất JSON** | Export only the selected profiles. Both export formats contain sensitive credentials. |

### Isolated authorization

Open **Thêm Gmail** or **Mở phiên → OAuth riêng**. Enter the requested Google account, choose the environment and a sign-in method, then click **Mở đăng nhập riêng**. Compare the short account IDs in the two windows. Enter any required proxy credentials in the separate window.

- **Windows Sandbox** is the default and requires the Windows feature and the published single-file Switcher. The sandbox receives read-only access to a directory containing the Switcher binary and, for CLI mode, agy. Desktop mode also maps the Antigravity installation directory read-only. Clipboard sharing is disabled. Closing Sandbox discards the session. If Sandbox is unavailable, the request stops.
- **Windows khác · cùng máy** starts a separate Windows user on the same PC. This is a separate user profile on shared hardware. Choose another user with the required applications installed. Switcher rejects the original Windows identity.
- **agy CLI** opens `agy login --no-browser`. Paste its link into the dedicated browser inside that environment. If Google requests QR verification, complete it on your phone. Enter the resulting code in the same agy console. Switcher checks the CLI status up to five times.
- **Antigravity 2.0** opens the desktop app directly. Use **Sign in** there and complete Google verification. Choose **Kiểm tra sau khi quét QR** to verify the account without starting another authorization. If the app opens a system browser, check its proxy configuration before proceeding.

An isolated login never signs out the host user. It does not add tokens to the host profile list or repair a host profile. **Lưu hiện tại** explicitly saves the current local session. The local **Mở CLI…** and **Antigravity** shortcuts are for an already signed-in account.

Switcher launches its dedicated Chrome and Edge windows with the two Autofill features implicated in [Chromium issue 541310282](https://issues.chromium.org/issues/541310282) disabled. It also sets a restricted server allowlist for integrated authentication. If an earlier Switcher browser still owns the same profile, close that profile's windows and retry. These options apply to browsers started directly by Switcher. They leave the Windows account policy and normal browser shortcuts unchanged.

Use **Ctrl+F** to find an account, group or note. Star frequently used accounts, group selected profiles, or use **Ẩn test lỗi** to hide failed tests. A successful retest clears the error label.

## Sessions and recovery

Each verified profile can have one recovery copy in Windows Credential Manager. Switcher checks the current session before switching. If it cannot save a new session, it stops the switch. It can leave an expired session whose grant is already stored.

When a saved session expires, Switcher tries OAuth renewal if configured, then checks a distinct recovery copy when available. It verifies the returned Google email before applying a session. A refresh can repair an inactive profile. To retry and activate a session, choose **Cần khôi phục → Khôi phục**. If the available sessions cannot be used, Switcher offers **Đăng nhập lại**.

Automatic renewal requires the authorized OAuth client settings for the session in the local environment variables `ANTIGRAVITY_SWITCHER_CLIENT_ID` and `ANTIGRAVITY_SWITCHER_CLIENT_SECRET`. The app ships without these values. If they are unavailable, use the interactive sign-in when an access token expires.

## Proxies and separate windows

1. Open **Mở phiên** or **Thêm Gmail**. Choose Chrome or Edge and enter an HTTP, HTTPS or SOCKS5 endpoint such as `http://127.0.0.1:8080`. Enter the optional username and password separately, or paste one of the formats below into the proxy field.
2. Choose **Kiểm tra proxy** to test HTTPS connectivity to the Google sign-in service. **Lưu cấu hình** saves the endpoint and browser. You can retest with **Test proxy** on the profile row. Clear the address and save to remove a proxy.
3. Use **OAuth riêng** to authorize in a separate environment. Close existing Antigravity and agy clients before switching a proxied account, then reopen through Switcher.

| Pasted format | Authentication |
| --- | --- |
| `host:port:user:pass` | HTTP Basic |
| `http://user:pass@host:port` or `https://user:pass@host:port` | HTTP Basic, with TLS to the proxy for HTTPS |
| `socks5://user:pass@host:port` | SOCKS5 username and password |

For special characters, use the separate fields or percent-encode the credentials in a URL. Only use trusted proxy servers. Plain HTTP and SOCKS5 do not encrypt the proxy login. The saved login lives in Windows Credential Manager. **Gỡ xác thực** followed by **Lưu cấu hình** removes it. Another Windows user must supply their own proxy login.

Switcher routes identity, renewal, plan and quota requests through the configured proxy. Conflicting routes and proxy failures stop those requests. Proxied accounts skip the local quota fallbacks. For authenticated proxies, Switcher provides a per-login loopback relay for browser, Desktop and agy HTTPS connections on port 443. Keep Switcher running while using those windows. Reopen them after restarting Switcher or changing proxy settings. External applications control their own network stacks.

## Local data and privacy

- Windows Credential Manager stores profiles and recovery copies. Removing a profile in Switcher deletes both saved entries and leaves the active login alone.
- `%LOCALAPPDATA%\AntigravitySwitcher` holds profile settings, notes, test results, model caches and dedicated browser data. Removing a row leaves its browser data in place.
- Keep exports, OAuth settings, proxy details, browser data and logs private. Never attach them to a public issue. Use synthetic examples in tests. The repository ignores JSON files except the root `global.json` used by the test runner.

[MIT license](LICENSE)
