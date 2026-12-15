using System.Diagnostics;
using System.IO;
using System.Xml.Linq;

namespace app;

internal enum LoginPortal { Cli, Desktop }
internal enum LoginHost { Sandbox, OtherWindowsUser }

// The parent can request a sign-in, but never receives the child's credentials.
// No fallback to the parent's keyring when isolation is unavailable.
internal static class AuthorizationHost
{
    internal const string GuestRoot = @"C:\SwitcherLogin";
    internal const string GuestDesktop = @"C:\SwitcherDesktop";
    private static string SandboxExecutable => Path.Combine(Environment.SystemDirectory, "WindowsSandbox.exe");
    public static bool SandboxAvailable => File.Exists(SandboxExecutable);

    public static string[] Arguments(string key, SessionPreferences options, LoginPortal portal, LoginHost host)
    {
        var args = SessionLaunch.AnotherUser(key, options).ArgumentList;
        return [.. args, portal == LoginPortal.Desktop ? "desktop" : "cli",
            host == LoginHost.Sandbox ? "sandbox" : "other-user"];
    }

    public static (string Key, SessionPreferences Options, LoginPortal Portal, LoginHost Host) Parse(
        string[] args, string sid, bool inSandbox)
    {
        if (args.Length != 7 || args[5] is not ("cli" or "desktop") || args[6] is not ("sandbox" or "other-user"))
            throw new InvalidOperationException("Yêu cầu đăng nhập riêng không hợp lệ.");
        if (args[6] == "sandbox" && !inSandbox)
            throw new InvalidOperationException("Chưa xác nhận được Windows Sandbox. Đã dừng đăng nhập.");
        var (key, options) = SessionLaunch.ParseSecondary(args[..5], sid);
        return (key, options, args[5] == "desktop" ? LoginPortal.Desktop : LoginPortal.Cli,
            args[6] == "sandbox" ? LoginHost.Sandbox : LoginHost.OtherWindowsUser);
    }

    public static ProcessStartInfo Prepare(string key, SessionPreferences options, LoginPortal portal, LoginHost host)
    {
        if (host == LoginHost.OtherWindowsUser)
        {
            var start = SessionLaunch.AnotherUser(key, options);
            start.ArgumentList.Add(portal == LoginPortal.Desktop ? "desktop" : "cli");
            start.ArgumentList.Add("other-user");
            return start;
        }
        if (!SandboxAvailable)
            throw new InvalidOperationException("Windows Sandbox đang tắt hoặc chưa cài. Bật Windows Sandbox trong Windows Features rồi thử lại. Chưa đăng nhập trên máy chính.");

        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Thiếu đường dẫn Switcher.");
        if (File.Exists(Path.ChangeExtension(exe, ".runtimeconfig.json")))
            throw new InvalidOperationException("Hãy chạy bản Switcher đóng gói một tệp để mở Windows Sandbox.");
        string? desktop = portal == LoginPortal.Desktop ? Path.GetDirectoryName(SessionLaunch.FindDesktop()) : null;
        string? cli = portal == LoginPortal.Cli ? AntigravityCli.FindExecutable() : null;
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravitySwitcher", "Sandbox", Guid.NewGuid().ToString("N"));
        // Only a fresh directory of runtime files is mapped into the guest. Never map
        // the workspace, the user's profile, or the folder containing account exports.
        var runtime = Directory.CreateDirectory(Path.Combine(path, "Runtime")).FullName;
        File.Copy(exe, Path.Combine(runtime, "Switcher.exe"));
        if (cli != null) File.Copy(cli, Path.Combine(runtime, "agy.exe"));
        string config = Path.Combine(path, "SignIn.wsb");
        BuildSandbox(runtime, desktop, Arguments(key, options, portal, host)).Save(config);
        var sandbox = new ProcessStartInfo(SandboxExecutable) { UseShellExecute = false };
        sandbox.ArgumentList.Add(config);
        return sandbox;
    }

    internal static XDocument BuildSandbox(string runtime, string? desktop, string[] args)
    {
        // All arguments use a restricted alphabet validated by the session parser.
        var request = Parse(args, "", inSandbox: true);
        if (request.Host != LoginHost.Sandbox || (request.Portal == LoginPortal.Desktop) != (desktop != null))
            throw new InvalidOperationException("Cấu hình máy ảo không khớp cổng đăng nhập.");
        static XElement Map(string source, string destination) => new("MappedFolder",
            new XElement("HostFolder", source), new XElement("SandboxFolder", destination), new XElement("ReadOnly", true));
        return new XDocument(new XElement("Configuration",
            new XElement("ClipboardRedirection", "Disable"),
            new XElement("AudioInput", "Disable"),
            new XElement("VideoInput", "Disable"),
            new XElement("PrinterRedirection", "Disable"),
            new XElement("MappedFolders", Map(runtime, GuestRoot), desktop == null ? null : Map(desktop, GuestDesktop)),
            new XElement("LogonCommand", new XElement("Command",
                GuestRoot + @"\Switcher.exe " + string.Join(" ", args)))));
    }
}
