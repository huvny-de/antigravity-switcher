using System.IO;
using System.Text.Json;

namespace app;

internal sealed record ModelList(DateTimeOffset FetchedAt, TestModel[] Models)
{
    public bool IsFresh(DateTimeOffset now) => FetchedAt <= now && now - FetchedAt < TimeSpan.FromHours(24);
}

// One small file per account and proxy. Never store the email, proxy or raw CLI output.
internal sealed class ModelListCache(string? directory = null)
{
    private readonly Dictionary<string, ModelList> _memory = [];
    private static string Key(string email, string proxy) =>
        SessionLaunch.AccountKey(email.Trim() + "\n" + proxy);

    public ModelList? Get(string email, string proxy)
    {
        var key = Key(email, proxy);
        if (_memory.TryGetValue(key, out var cached)) return cached;
        if (directory == null) return null;
        try
        {
            var file = new FileInfo(Path.Combine(directory, key + ".json"));
            if (!file.Exists || file.Length > 512 * 1024) return null;
            var data = JsonSerializer.Deserialize<ModelList>(File.ReadAllText(file.FullName));
            if (data is not { Models.Length: > 0 } || data.FetchedAt == default ||
                data.Models.Any(m => m == null || !TestModel.Valid(m.Id, m.Name))) return null;
            return _memory[key] = data;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Store(string email, string proxy, ModelList list)
    {
        var key = Key(email, proxy);
        _memory[key] = list;
        if (directory == null) return;
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, key + ".json");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(list));
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only cache still works in this app session.
        }
    }
}
