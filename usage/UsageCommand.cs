using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using app;

namespace usage;

internal static class UsageCommand
{
    public static async Task<SummaryGroups> ReadAsync(CancellationToken cancellation)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? cli = new[] { Path.Combine(local, "agy", "bin", "agy.exe"), Path.Combine(home, ".gemini", "bin", "agy.exe") }
            .FirstOrDefault(File.Exists);
        if (cli == null) throw new InvalidOperationException("Không tìm thấy Antigravity CLI trên máy.");

        var start = new ProcessStartInfo(cli)
        {
            ArgumentList = { "usage", "--json" },
            WorkingDirectory = home,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("Không khởi động được Antigravity CLI.");
        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode != 0)
                throw new InvalidOperationException("CLI không trả được hạn mức. Kiểm tra đăng nhập trong Antigravity và phiên bản CLI.");
            using var doc = JsonDocument.Parse(await output);
            return QuotaParser.ParseCliSummary(doc.RootElement)
                ?? throw new InvalidOperationException("CLI chưa cung cấp hạn mức tuần hoặc 5 giờ.");
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            throw;
        }
    }
}
