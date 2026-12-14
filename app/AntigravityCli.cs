using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace app;

internal sealed record CliResponse(int ExitCode, string Output, string Diagnostics = "");

/// <summary>Non-interactive agy commands for the Desktop switcher.</summary>
internal sealed class AntigravityCli(string executable, string directory, string proxy = "")
{
    internal static string FindExecutable()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] paths = [
            Path.Combine(local, "agy", "bin", "agy.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "bin", "agy.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "antigravity-cli", "agy.exe")
        ];
        return paths.FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("Không tìm thấy agy.exe. Hãy cài Antigravity CLI rồi thử lại.");
    }

    public static AntigravityCli ForModelTest(string proxy = "")
    {
        // Keep the test prompt out of the user's current project.
        var folder = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "AntigravitySwitcher", "model-test"));
        return new(FindExecutable(), folder.FullName, proxy);
    }

    public async Task<CliResponse> RunAsync(string[] args, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        await AccountNetwork.RequireProxyAsync(proxy, cancellation);
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        SessionLaunch.ConfigureEnvironment(start, proxy);

        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException("Không khởi động được agy.");
        using var stop = cancellation.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
        });
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(cancellation);
        var errors = process.StandardError.ReadToEndAsync(cancellation);
        await Task.WhenAll(process.WaitForExitAsync(cancellation), output, errors);
        cancellation.ThrowIfCancellationRequested();
        return new(process.ExitCode, await output, await errors);
    }
}
