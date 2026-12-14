# Antigravity Switcher

A Windows desktop app for managing Google Antigravity profiles. The WPF interface is in Vietnamese. Each profile shows its quota, plan, proxy and last model test when available.

> [!WARNING]
> Switcher reads and updates Antigravity sessions in Windows Credential Manager. Changing the active account can affect both Antigravity and `agy` under the same Windows user. Review the [Antigravity FAQ](https://antigravity.google/docs/faq/) before using saved credentials outside the official app.

## Build and run

Use Windows x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Install [Antigravity and agy](https://antigravity.google/docs/install/) for the account you use on Windows. Interactive login and model tests require `agy`. The dedicated login browser supports Chrome and Edge.

```powershell
dotnet test -c Release
dotnet run --project app/app.csproj -c Release
```

To build a self-contained executable, run

```powershell
dotnet publish app/app.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o publish
```

Launch `publish/AntigravitySwitcher.exe`. Publish only the executable if you distribute a build. The output directory may also contain local files.

## Manage profiles

| Control | What it does |
| --- | --- |
| **Thêm Gmail** | Enter an email or the part before `@gmail.com`. Choose a browser and optional proxy, then click **Đăng nhập và lưu**. |
| **Lưu hiện tại** | Verify and save the active Antigravity session. Updating an existing profile keeps its group, notes, star and test history. |
| **Đổi sang** | Save the outgoing session, verify the destination email and switch the shared sign-in. Switcher may restart the current user's language server. |
| **Làm mới** | Refresh quota, plan and reset times. A missing quota window means no reading was available. |
| **Test model** | Check the active `agy` email and send a short prompt requesting an OK reply. Tests use model quota. The model list is cached for 24 hours per account and proxy. |
| **Xuất JSON** | Export only the selected profiles. Both export formats contain sensitive credentials. |

For a new login, copy the link from the `agy login --no-browser` console into the dedicated browser. Complete sign-in and enter the code directly in the console. Switcher checks that the requested email matches before saving. It asks for confirmation before signing out another account. Canceling after sign-out may require a new login.

Use **Ctrl+F** to find an account, group or note. Star frequently used accounts, group selected profiles, or use **Ẩn test lỗi** to hide failed tests. A successful retest clears the error label.

## Sessions and recovery

Each verified profile can have one recovery copy in Windows Credential Manager. Switcher checks the current session before switching. If it cannot save a new session, it stops the switch. It can leave an expired session whose grant is already stored.

When a saved session expires, Switcher tries OAuth renewal if configured, then checks a distinct recovery copy when available. It verifies the returned Google email before applying a session. A refresh can repair an inactive profile. To retry and activate a session, choose **Cần khôi phục → Khôi phục**. If the available sessions cannot be used, Switcher offers **Đăng nhập lại**.

Automatic renewal requires the authorized OAuth client settings for the session in the local environment variables `ANTIGRAVITY_SWITCHER_CLIENT_ID` and `ANTIGRAVITY_SWITCHER_CLIENT_SECRET`. The app ships without these values. If they are unavailable, use the interactive sign-in when an access token expires.

## Proxies and separate windows

1. Open **Mở phiên** on a profile, select Chrome or Edge, and enter an optional HTTP, HTTPS or SOCKS5 proxy such as `http://127.0.0.1:8080`. Use a single endpoint without credentials.
2. Choose **Kiểm tra proxy** to test HTTPS connectivity to the Google sign-in service. **Lưu cấu hình** saves the endpoint and browser. You can retest with **Test proxy** on the profile row. Clear the address and save to remove a proxy.
3. Use **OAuth**, **Mở CLI…** or **Antigravity** to launch a session. Close existing Antigravity and agy clients before switching a proxied account, then reopen through Switcher.
4. For concurrent sign-ins, use **Windows khác…** with another Windows user who has the required apps installed. Separate browser profiles alone still share the Windows sign-in.

Switcher routes its identity, renewal, plan and quota requests through the configured proxy. Conflicting routes and proxy failures stop those requests. Proxied accounts skip the local quota fallbacks. Switcher checks the proxy before launching external apps and passes proxy settings to them. Each external program controls its own network connections.

## Local data and privacy

- Windows Credential Manager stores profiles and recovery copies. Removing a profile in Switcher deletes both saved entries and leaves the active login alone.
- `%LOCALAPPDATA%\AntigravitySwitcher` holds profile settings, notes, test results, model caches and dedicated browser data. Removing a row leaves its browser data in place.
- Keep exports, OAuth settings, proxy details, browser data and logs private. Never attach them to a public issue. Use synthetic examples in tests. The repository ignores JSON files except the root `global.json` used by the test runner.

[MIT license](LICENSE)
