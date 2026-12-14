using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

namespace app;

internal static class UserProcesses
{
    public static bool HasSharedClient() => IsRunning("Antigravity") || IsRunning("agy") || IsRunning("language_server");

    // Multiple Windows users can run the same app on one desktop. Do not inspect or
    // restart a language server unless its owner is known to be the current user.
    public static bool Owns(Process process, string sid)
    {
        try
        {
            using var instance = new ManagementObject($"Win32_Process.Handle='{process.Id}'");
            using var owner = instance.InvokeMethod("GetOwnerSid", null, null);
            return owner?["Sid"] is string value && value == sid;
        }
        catch (Exception ex) when (ex is ManagementException or COMException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    public static bool IsRunning(string name)
    {
        string sid = SessionLaunch.WindowsSid();
        var processes = Process.GetProcessesByName(name);
        try { return processes.Any(p => Owns(p, sid)); }
        finally { foreach (var p in processes) p.Dispose(); }
    }
}
