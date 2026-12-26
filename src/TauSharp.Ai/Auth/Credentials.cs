using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TauSharp.Ai;

/// <summary>A stored credential: an API key (<c>type: api_key</c>) or OAuth tokens (<c>type: oauth</c>). Same JSON as pi's <c>auth.json</c>.</summary>
public sealed class Credential
{
    public string Type { get; set; } = "api_key";
    /// <summary>API key. May be a <see cref="ConfigValue"/>, such as <c>!pass show key</c>.</summary>
    public string? Key { get; set; }
    /// <summary>Provider-scoped settings that win over environment variables.</summary>
    public Dictionary<string, string>? Env { get; set; }
    public string? Access { get; set; }
    public string? Refresh { get; set; }
    /// <summary>Expiry of <see cref="Access"/> in Unix milliseconds.</summary>
    public long? Expires { get; set; }
    /// <summary>Flow-specific fields.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    [JsonIgnore] public bool IsOAuth => Type == "oauth";
    public string? GetExtra(string name) => Extra is not null && Extra.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    public void SetExtra(string name, string value) => (Extra ??= [])[name] = JsonSerializer.SerializeToElement(value);

    public static Credential ApiKey(string key, Dictionary<string, string>? env = null) => new() { Key = key, Env = env };
    public static Credential OAuth(string access, string? refresh, DateTimeOffset? expires) =>
        new() { Type = "oauth", Access = access, Refresh = refresh, Expires = expires?.ToUnixTimeMilliseconds() };
}

/// <summary>Credential storage keyed by an id: a provider id, or for example <c>mcp:&lt;server&gt;</c>.</summary>
public interface ICredentialStore
{
    /// <summary>The stored credential, possibly expired.</summary>
    Credential? Get(string id);
    /// <summary>Stored ids and their credential types.</summary>
    IReadOnlyDictionary<string, string> List();
    /// <summary>
    /// The only write path: a read-modify-write that is exclusive across threads and processes, so a rotating refresh
    /// token cannot be used twice. Return null from <paramref name="change"/> to keep the current value.
    /// </summary>
    Task<Credential?> ModifyAsync(string id, Func<Credential?, Task<Credential?>> change, CancellationToken ct = default);
    Task DeleteAsync(string id, CancellationToken ct = default);
}

public sealed class MemoryCredentialStore : ICredentialStore
{
    readonly ConcurrentDictionary<string, Credential> _items = [];
    readonly SemaphoreSlim _gate = new(1);
    public Credential? Get(string id) => _items.GetValueOrDefault(id);
    public IReadOnlyDictionary<string, string> List() => _items.ToDictionary(i => i.Key, i => i.Value.Type);
    public async Task<Credential?> ModifyAsync(string id, Func<Credential?, Task<Credential?>> change, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { if (await change(Get(id)) is { } next) _items[id] = next; return Get(id); }
        finally { _gate.Release(); }
    }
    public Task DeleteAsync(string id, CancellationToken ct = default) { _items.TryRemove(id, out _); return Task.CompletedTask; }
}

/// <summary>Stores credentials in one JSON file that only the current user can read.</summary>
public sealed class FileCredentialStore(string path) : ICredentialStore
{
    readonly SemaphoreSlim _gate = new(1);
    readonly Lock _cacheLock = new();
    (DateTime Stamp, long Size, JsonObject Data)? _cache;

    JsonObject Load()
    {
        lock (_cacheLock)
        {
            var f = new FileInfo(path);
            if (!f.Exists) return [];
            if (_cache is { } c && c.Stamp == f.LastWriteTimeUtc && c.Size == f.Length) return c.Data;
            var text = AtomicFile.ReadAllText(path);
            JsonObject data;
            try { data = string.IsNullOrWhiteSpace(text) ? [] : Json.ParseObject(text) ?? []; }
            catch (JsonException e) { throw new InvalidDataException($"{path} is not valid JSON: {e.Message}"); }
            _cache = (f.LastWriteTimeUtc, f.Length, data);
            return data;
        }
    }

    public Credential? Get(string id) => Load()[id] is JsonObject o ? Json.FromNode<Credential>(o) : null;
    public IReadOnlyDictionary<string, string> List() => Load().Where(e => e.Value is JsonObject).ToDictionary(e => e.Key, e => e.Value.Get("type").Str() ?? "api_key");

    public async Task<Credential?> ModifyAsync(string id, Func<Credential?, Task<Credential?>> change, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var _ = await FileLock.AcquireAsync(path + ".lock", ct);
            var next = await change(Get(id));
            if (next is not null) Save(id, Json.ToNode(next));
            return next ?? Get(id);
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var _ = await FileLock.AcquireAsync(path + ".lock", ct);
            if (Load().ContainsKey(id)) Save(id, null);
        }
        finally { _gate.Release(); }
    }

    void Save(string id, JsonNode? value)
    {
        lock (_cacheLock)
        {
            var data = (JsonObject)Load().DeepClone();
            if (value is null) data.Remove(id); else data[id] = value;
            AtomicFile.WriteAllText(path, data.ToJsonString(Json.Indented) + "\n", secret: true);
            _cache = null;
        }
    }
}

/// <summary>A lock file that other processes honor. Released when disposed or when the process dies.</summary>
public static class FileLock
{
    public static async Task<IDisposable> AcquireAsync(string path, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { await Task.Delay(50, ct).ConfigureAwait(false); }
        }
    }
}

public static class AtomicFile
{
    public static string ReadAllText(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>Writes a temporary file and renames it, so readers never see a partial file.</summary>
    public static void WriteAllText(string path, string text, bool secret = false) => WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes(text), secret);

    /// <inheritdoc cref="WriteAllText"/>
    public static void WriteAllBytes(string path, ReadOnlySpan<byte> content, bool secret = false)
    {
        // Follow links so that a linked dotfile keeps being a link.
        if (new FileInfo(path) is { LinkTarget: not null } link && link.ResolveLinkTarget(true) is { } target) path = target.FullName;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var o = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                o.UnixCreateMode = secret ? UnixFileMode.UserRead | UnixFileMode.UserWrite
                    : File.Exists(path) ? File.GetUnixFileMode(path) : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            using (var w = new FileStream(tmp, o)) w.Write(content);
            Replace(tmp, path);
        }
        catch { try { File.Delete(tmp); } catch (IOException) { } throw; }
    }

    static void Replace(string from, string to)
    {
        for (var attempt = 0; ; attempt++)
            try { File.Move(from, to, true); return; }
            // On Windows a reader or a virus scanner that has the file open for a moment makes the replace fail.
            catch (Exception e) when (OperatingSystem.IsWindows() && attempt < 50 && e is (IOException or UnauthorizedAccessException)) { Thread.Sleep(20); }
    }
}
