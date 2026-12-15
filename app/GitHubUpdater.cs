using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace app;

// The main window owns this client. It never receives a profile, a login or a proxy credential.
internal sealed class GitHubUpdater(HttpClient client)
{
    internal const string Releases = "https://github.com/huvny-de/antigravity-switcher/releases";
    internal const string Package = "AntigravitySwitcher-win-x64.zip";
    private const int SizeLimit = 256 * 1024 * 1024;
    private const string TagPrefix = Releases + "/tag/v";
    internal static readonly Version Current = Version.Parse(typeof(App).Assembly.GetName().Version!.ToString(3));
    internal static readonly GitHubUpdater Default = new(new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
    }) { Timeout = TimeSpan.FromSeconds(30) });

    // .NET returns an empty Location for assemblies embedded in a single-file app.
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Detect bundled builds only")]
    internal static bool CanInstall() => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64
        && Environment.ProcessPath != null && string.IsNullOrEmpty(typeof(App).Assembly.Location);

    internal async Task<Version> LatestAsync(CancellationToken token)
    {
        // The public release redirect also works when the anonymous REST API is rate limited.
        using var response = await GetAsync(new Uri(Releases + "/latest"), token);
        var tag = response.Headers.Location?.OriginalString;
        if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently)
            || tag == null || !tag.StartsWith(TagPrefix, StringComparison.Ordinal)
            || !Version.TryParse(tag.AsSpan(TagPrefix.Length), out var version)
            || version.Build < 0 || version.Revision != -1 || tag != TagPrefix + version)
            throw new InvalidDataException("GitHub chưa có bản ổn định hợp lệ.");
        return version;
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd($"AntigravitySwitcher/{Current}");
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }

    private async Task<HttpResponseMessage> AssetAsync(Version version, string suffix, CancellationToken token)
    {
        var url = new Uri($"{Releases}/download/v{version}/{Package}{suffix}");
        var response = await GetAsync(url, token);
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            using (var redirect = response)
            {
                var next = redirect.Headers.Location;
                if (next is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true,
                        Host: "release-assets.githubusercontent.com", UserInfo: "" })
                    throw new InvalidDataException("Địa chỉ tải xuống nằm ngoài GitHub Releases.");
                response = await GetAsync(next, token);
            }
        }
        if (response.StatusCode == HttpStatusCode.OK) return response;
        response.Dispose();
        throw new HttpRequestException("Thiếu tệp phát hành trên GitHub.");
    }

    private async Task<byte[]> ChecksumAsync(Version version, CancellationToken token)
    {
        using var response = await AssetAsync(version, ".sha256", token);
        await response.Content.LoadIntoBufferAsync(256, token);
        var hex = Encoding.ASCII.GetString(await response.Content.ReadAsByteArrayAsync(token)).Trim();
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit))
            throw new InvalidDataException("Mã SHA-256 của bản phát hành không hợp lệ.");
        return Convert.FromHexString(hex);
    }

    internal async Task InstallAsync(Version version, string target, IProgress<int>? progress, CancellationToken token)
    {
        var installed = ReadVersion(target);
        if (version <= installed) throw new InvalidDataException("Đã có phiên bản này hoặc mới hơn trên máy. Hãy mở lại Switcher.");
        var checksum = await ChecksumAsync(version, token);
        using var response = await AssetAsync(version, "", token);
        long? size = response.Content.Headers.ContentLength;
        if (size is <= 0 or > SizeLimit) throw new InvalidDataException("Kích thước gói cập nhật không hợp lệ.");
        string directory = Path.GetDirectoryName(target)!;
        await using var zip = new FileStream(Path.Combine(directory, Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var source = await response.Content.ReadAsStreamAsync(token);
        byte[] buffer = new byte[81920];
        int percent = -1;
        int count;
        while ((count = await source.ReadAsync(buffer, token)) > 0)
        {
            if (zip.Position + count > SizeLimit) throw new InvalidDataException("Gói cập nhật quá lớn.");
            hash.AppendData(buffer, 0, count);
            await zip.WriteAsync(buffer.AsMemory(0, count), token);
            if (size is long length && zip.Position * 100 / length > percent)
                progress?.Report(percent = (int)(zip.Position * 100 / length));
        }
        if ((size != null && zip.Length != size) || !CryptographicOperations.FixedTimeEquals(checksum, hash.GetHashAndReset()))
            throw new InvalidDataException("Gói tải về không khớp SHA-256. Đã dừng cập nhật.");

        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count != 1 || archive.Entries[0] is not { FullName: "AntigravitySwitcher.exe", Length: > 0 and <= SizeLimit } entry)
            throw new InvalidDataException("Gói cập nhật không đúng định dạng Switcher.");
        string pending = Path.Combine(directory, Path.GetRandomFileName());
        bool created = false;
        try
        {
            // Never extract any path supplied by the archive. Bound the actual decompressed data too.
            await using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                created = true;
                await using var input = entry.Open();
                while ((count = await input.ReadAsync(buffer, token)) > 0)
                {
                    if (file.Position + count > entry.Length) throw new InvalidDataException("Tệp giải nén quá lớn.");
                    await file.WriteAsync(buffer.AsMemory(0, count), token);
                }
                if (file.Length != entry.Length) throw new InvalidDataException("Tệp giải nén chưa đầy đủ.");
                file.Flush(flushToDisk: true);
            }

            // Serialize competing instances. The running image and its proxy relays stay alive.
            using var guard = new FileStream(target + ".update.lock", FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            if (ReadVersion(target) != installed) throw new IOException("Phiên khác đã thay đổi Switcher.");
            using (var candidate = File.OpenRead(pending))
            using (var pe = new PEReader(candidate))
            {
                if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || pe.PEHeaders.IsDll || ReadVersion(pending) != version)
                    throw new InvalidDataException("Tệp Switcher không khớp phiên bản Windows x64.");
            }
            string backup = target + ".previous.bak";
            if (File.Exists(backup)) _ = ReadVersion(backup);
            token.ThrowIfCancellationRequested();
            try
            {
                File.Replace(pending, target, backup, ignoreMetadataErrors: false);
            }
            catch (IOException) when (!File.Exists(target) && File.Exists(backup))
            {
                // Windows can move the original to backup before the final rename fails.
                if (ReadVersion(backup) == installed) File.Move(backup, target);
                throw;
            }
            created = false;
        }
        finally
        {
            if (created) File.Delete(pending);
        }
    }

    internal static Version ReadVersion(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Không thể cập nhật qua liên kết tệp.");
        var info = FileVersionInfo.GetVersionInfo(path);
        if (info.ProductName != "AntigravitySwitcher" || info.OriginalFilename != "AntigravitySwitcher.dll")
            throw new InvalidDataException("Không nhận diện được tệp Switcher.");
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }
}
