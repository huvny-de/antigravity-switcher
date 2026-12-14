using System.Diagnostics;
using System.Text.RegularExpressions;

namespace app;

internal sealed record TestModel(string Id, string Name)
{
    public static bool Valid(string? id, string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 256 && !name.Any(char.IsControl) &&
        id is { Length: > 0 and <= 256 } && Regex.IsMatch(id, @"\A[a-zA-Z0-9][a-zA-Z0-9._:/-]*\z");
}

internal sealed class ModelTestService(Func<string[], CancellationToken, Task<CliResponse>> run,
    ModelListCache? cache = null, string proxy = "")
{
    private readonly ModelListCache _cache = cache ?? new ModelListCache();
    public ModelList? Cached(string email) => _cache.Get(email, proxy);
    private const string Prompt = "Reply with exactly OK. Do not use tools, read files or run commands.";

    private async Task<CliResponse> RunAsync(string[] args, int seconds, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        return await run(args, timeout.Token);
    }

    private async Task CheckAccountAsync(string email, CancellationToken cancellation)
    {
        var status = await RunAsync(["login", "--status"], 10, cancellation);
        if (status.ExitCode != 0 ||
            !string.Equals(status.Output.Trim().TrimEnd('.'), $"Signed in as {email} (Google OAuth)",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Phiên agy không khớp với tài khoản này. Hãy bấm “Đổi sang” hoặc đăng nhập đúng email trong agy rồi thử lại.");
    }

    public async Task<TestModel[]> ListAsync(string email, CancellationToken cancellation, bool force = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!force && Cached(email) is { } list && list.IsFresh(DateTimeOffset.UtcNow))
            return list.Models;

        await CheckAccountAsync(email, cancellation);
        var response = await RunAsync(["models"], 15, cancellation);
        cancellation.ThrowIfCancellationRequested();
        // agy models prints one ID and display name per line. Skip progress messages.
        var models = response.Output.Split('\n')
            .Select(line => line.Trim().Split('\t', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2 && TestModel.Valid(parts[0], parts[1]))
            .DistinctBy(parts => parts[0])
            .Select(parts => new TestModel(parts[0], parts[1]))
            .ToArray();
        if (response.ExitCode != 0 || models.Length == 0)
            throw new InvalidOperationException("Không tải được danh sách model. Kiểm tra kết nối và phiên bản agy.");
        _cache.Store(email, proxy, new ModelList(DateTimeOffset.UtcNow, models));
        return models;
    }

    public async Task<ModelTestResult> TestAsync(string email, TestModel model, CancellationToken cancellation)
    {
        if (!TestModel.Valid(model.Id, model.Name))
            throw new InvalidOperationException("Model không hợp lệ. Hãy tải lại danh sách.");
        await CheckAccountAsync(email, cancellation);
        var timer = Stopwatch.StartNew();
        string? error;
        try
        {
            var response = await RunAsync(
                ["-p", Prompt, "--model", model.Id, "--output-format", "text",
                 "--disable-slash-commands", "--print-timeout", "30s", "--log-file", "NUL"], 35, cancellation);
            error = DescribeError(response);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            error = "Hết thời gian chờ phản hồi.";
        }

        var result = new ModelTestResult(model.Id, DateTimeOffset.UtcNow, timer.ElapsedMilliseconds, error);
        // A switch or sign-out while the prompt was running invalidates the result.
        await CheckAccountAsync(email, cancellation);
        return result;
    }

    // Only store fixed descriptions. CLI diagnostics can contain account data.
    private static string? DescribeError(CliResponse response)
    {
        if (response.ExitCode == 0)
            return string.Equals(response.Output.Trim(), "OK", StringComparison.OrdinalIgnoreCase)
                ? null : "Không nhận được câu trả lời “OK”.";

        string error = response.Diagnostics;
        if (error.Contains("RESOURCE_EXHAUSTED")) return "Model đang quá tải hoặc đã hết hạn mức.";
        if (error.Contains("PERMISSION_DENIED")) return "Yêu cầu bị từ chối. Kiểm tra quyền sử dụng model.";
        if (error.Contains("UNAUTHENTICATED")) return "Cần đăng nhập lại agy.";
        if (error.Contains("UNAVAILABLE")) return "Dịch vụ tạm thời không khả dụng.";
        if (error.Contains("DEADLINE_EXCEEDED") || error.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            return "Hết thời gian chờ phản hồi.";
        return response.ExitCode == 3 ? "Agent hoặc API model trả về lỗi (agy 3)."
            : $"agy trả về mã lỗi {response.ExitCode}.";
    }
}
