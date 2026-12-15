using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace app;

internal static class UserProcesses
{
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    // Check both ends of the local IPv4 connection. Do not expose another user's
    // authenticated proxy to a different Windows login on the same computer.
    internal static bool IsLocalPeer(Socket socket, string sid)
    {
        if (socket.RemoteEndPoint is not IPEndPoint remote || socket.LocalEndPoint is not IPEndPoint local ||
            !remote.Address.Equals(IPAddress.Loopback) || !local.Address.Equals(IPAddress.Loopback)) return false;
        const int ipv4 = 2, ownerPidConnections = 4, rowSize = 24;
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, ipv4, ownerPidConnections, 0);
        if (size < 4) return false;
        size += 4096; // Other connections may appear between the two calls.
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, ipv4, ownerPidConnections, 0) != 0) return false;
            int count = Marshal.ReadInt32(buffer);
            if (count > (size - 4) / rowSize) return false;
            for (int i = 0; i < count; i++)
            {
                var row = buffer + 4 + i * rowSize;
                if (Marshal.ReadInt32(row, 4) != 0x0100007f || Marshal.ReadInt32(row, 12) != 0x0100007f ||
                    BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(row, 8)) != remote.Port ||
                    BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(row, 16)) != local.Port) continue;
                const uint queryLimitedInformation = 0x1000, tokenQuery = 8;
                using var process = OpenProcess(queryLimitedInformation, false, Marshal.ReadInt32(row, 20));
                if (process.IsInvalid || !OpenProcessToken(process, tokenQuery, out var token)) return false;
                using (token)
                using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                    return identity.User?.Value == sid;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public static bool HasSharedClient() => IsRunning("Antigravity") || IsRunning("agy") || IsRunning("language_server");

    // Chromium forwards new windows to the process owning this profile. Its
    // startup features cannot be changed by launching a second process.
    internal static void CheckBrowserReuse(ProcessStartInfo start)
    {
        const string prefix = "--user-data-dir=";
        string folder = start.ArgumentList.Single(arg => arg.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        if (!Directory.Exists(folder)) return;
        string profile = Path.GetFileName(folder);
        string exe = Path.GetFileName(start.FileName).ToLowerInvariant();
        if (exe is not ("chrome.exe" or "msedge.exe") || !Regex.IsMatch(profile, @"\A[A-F0-9]{64}\z"))
            throw new InvalidOperationException("Không xác nhận được hồ sơ trình duyệt riêng.");

        try
        {
            // Limit the query to this one Switcher profile. Never log command lines.
            using var search = new ManagementObjectSearcher(
                $"SELECT CommandLine FROM Win32_Process WHERE Name='{exe}' " +
                $"AND CommandLine LIKE '%--user-data-dir=%{profile}%' AND NOT CommandLine LIKE '%--type=%'");
            using var matches = search.Get();
            foreach (ManagementObject row in matches)
            {
                using (row)
                {
                    if (row["CommandLine"] is not string command || !HasBrowserProtection(command))
                        throw new InvalidOperationException("Hồ sơ này còn mở với cấu hình cũ. Hãy đóng cửa sổ trình duyệt riêng của tài khoản này rồi thử lại.");
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
            throw new InvalidOperationException("Không kiểm tra được phiên trình duyệt cũ. Đã dừng mở cửa sổ.");
        }
    }

    internal static bool HasBrowserProtection(string command)
    {
        var args = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return args.Contains(SessionLaunch.BrowserAutofillSwitch) && args.Contains(SessionLaunch.BrowserAuthSwitch);
    }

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
