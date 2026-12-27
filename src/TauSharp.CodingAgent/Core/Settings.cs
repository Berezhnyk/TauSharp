using System.Text.Json;
using System.Text.Json.Nodes;
using TauSharp.Ai;

namespace TauSharp.CodingAgent;

public enum SettingsScope { Global, Project }

public sealed record CompactionSettings(bool Enabled, long ReserveTokens, long KeepRecentTokens);
public sealed record RetrySettings(bool Enabled, int MaxRetries, int BaseDelayMs, int MaxDelayMs)
{
    public TimeSpan Delay(int attempt) => TimeSpan.FromMilliseconds(Math.Min(MaxDelayMs, BaseDelayMs * Math.Pow(2, Math.Max(0, attempt - 1))));
}

/// <summary>
/// Global settings (<c>~/.tausharp/agent/settings.json</c>) with project settings (<c>.tausharp/settings.json</c>, trusted projects only) on top.
/// Unknown keys are kept, so extensions can store their own settings.
/// </summary>
public sealed class Settings
{
    readonly string? _globalFile, _projectFile;
    readonly Lock _lock = new();
    JsonObject _global = [], _project = [], _overrides = [], _effective = [];
    readonly string? _cwd;
    bool _trusted, _trustedWhileEmpty;

    public List<string> Errors { get; } = [];
    public string? GlobalFile => _globalFile;
    public string? ProjectFile => _projectFile;
    public event Action? Changed;

    public Settings(string? agentDir, string? cwd, bool projectTrusted)
    {
        _globalFile = agentDir is null ? null : Path.Combine(agentDir, "settings.json");
        _projectFile = cwd is null ? null : Path.Combine(AppPaths.ProjectDir(cwd), "settings.json");
        // In the home directory both would be the same tree; the project file then does not apply.
        (_cwd, _trusted) = (cwd, projectTrusted);
        Reload();
    }

    public static Settings InMemory(JsonObject? values = null) { var s = new Settings(null, null, false); s._global = values ?? []; s.Rebuild(); return s; }

    /// <summary>Whether the project's own files may be loaded. Setting it is a decision about the files that are there now and later.</summary>
    public bool ProjectTrusted { get => _trusted && !TrustPending; set { (_trusted, _trustedWhileEmpty) = (value, false); Reload(); } }
    /// <summary>The project had nothing that needs trust when it was opened, and has now. Until the user decides, it is not trusted.</summary>
    public bool TrustPending => _trustedWhileEmpty && _cwd is not null && TrustStore.IsNeeded(_cwd);
    /// <summary>Trusts the project for as long as it has nothing that needs trust.</summary>
    internal void TrustWhileEmpty() { (_trusted, _trustedWhileEmpty) = (true, true); Reload(); }

    public void Reload()
    {
        lock (_lock)
        {
            Errors.Clear();
            if (_globalFile is not null) _global = Load(_globalFile, _global);
            _project = ProjectTrusted && _projectFile is not null ? Load(_projectFile, _project) : [];
            Rebuild();
        }
        Changed?.Invoke();
    }

    // A file with a syntax error keeps the values of the last good load.
    JsonObject Load(string file, JsonObject last)
    {
        try { return File.Exists(file) ? Migrate(Json.ParseObject(File.ReadAllText(file)) ?? throw new JsonException("expected an object")) : []; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { Errors.Add($"{AppPaths.Display(file)}: {e.Message}"); return last; }
    }

    static JsonObject Migrate(JsonObject o)
    {
        void Move(string from, params string[] to)
        {
            if (!o.TryGetPropertyValue(from, out var v) || v is null) return;
            o.Remove(from);
            var target = o;
            foreach (var p in to[..^1]) target = target[p] as JsonObject ?? (JsonObject)(target[p] = new JsonObject())!;
            target.TryAdd(to[^1], v);
        }
        Move("queueMode", "steeringMode");
        Move("showCacheMissNotices", "notices", "cacheMisses");
        if (o["skills"] is JsonObject s)
        {
            if (s["enableSkillCommands"] is { } e) o.TryAdd("enableSkillCommands", e.DeepClone());
            var dirs = s["customDirectories"]?.DeepClone();
            if (dirs is null) o.Remove("skills"); else o["skills"] = dirs;
        }
        return o;
    }

    void Rebuild()
    {
        var project = (JsonObject)_project.DeepClone();
        // These could be abused by a repository, so only the user's own file counts.
        foreach (var k in new[] { "defaultProjectTrust", "selfUpdateCommand", "cacheWarming", "deviceId" }) project.Remove(k);
        _effective = Json.Merge(Json.Merge((JsonObject)_global.DeepClone(), project), _overrides);
    }

    /// <summary>A copy of the effective settings.</summary>
    public JsonObject Snapshot() { lock (_lock) return (JsonObject)_effective.DeepClone(); }
    public JsonObject Snapshot(SettingsScope scope) { lock (_lock) return (JsonObject)(scope == SettingsScope.Global ? _global : _project).DeepClone(); }

    /// <summary>Value at a dotted path, such as <c>compaction.enabled</c>.</summary>
    public JsonNode? Get(string path) { lock (_lock) return Find(_effective, path); }
    static JsonNode? Find(JsonNode? n, string path) { foreach (var p in path.Split('.')) n = n.Get(p); return n; }

    public string? Str(string path) => Get(path).Str();
    public string Str(string path, string fallback) => Get(path).Str() ?? fallback;
    public bool Bool(string path, bool fallback = false) => Get(path).Bool() ?? fallback;
    public int Int(string path, int fallback) => Get(path).Int() ?? fallback;
    public List<string> List(string path) => (Get(path) as JsonArray)?.Select(x => x.Str()).OfType<string>().ToList() ?? [];

    /// <summary>Changes a value for this process only.</summary>
    public void Override(string path, JsonNode? value) { lock (_lock) { Put(_overrides, path, value); Rebuild(); } Changed?.Invoke(); }

    /// <summary>Writes a value; null removes it. Only this key changes in the file, so parallel processes keep each other's changes.</summary>
    public void Set(string path, JsonNode? value, SettingsScope scope = SettingsScope.Global)
    {
        lock (_lock)
        {
            var file = scope == SettingsScope.Global ? _globalFile : _projectFile;
            var memory = scope == SettingsScope.Global ? _global : _project;
            Put(memory, path, value);
            if (Find(_overrides, path) is not null) Put(_overrides, path, null);
            if (file is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using var l = FileLock.AcquireAsync(file + ".lock").GetAwaiter().GetResult();
                var disk = new JsonObject();
                if (File.Exists(file))
                    // Never overwrite a file that cannot be parsed: the user is probably editing it.
                    try { disk = Migrate(Json.ParseObject(File.ReadAllText(file)) ?? []); } catch (JsonException e) { throw new InvalidOperationException($"{file} has a syntax error, so the setting was not saved: {e.Message}"); }
                Put(disk, path, value);
                AtomicFile.WriteAllText(file, disk.ToJsonString(Json.Indented) + "\n");
            }
            Rebuild();
        }
        Changed?.Invoke();
    }

    static void Put(JsonObject o, string path, JsonNode? value)
    {
        var parts = path.Split('.');
        foreach (var p in parts[..^1]) { if (o[p] is not JsonObject n) { if (value is null) return; o[p] = n = []; } o = n; }
        if (value is null) o.Remove(parts[^1]); else o[parts[^1]] = value.DeepClone();
    }

    // ---- Typed settings ----
    public string? DefaultProvider => Str("defaultProvider");
    public string? DefaultModel => Str("defaultModel");
    public ThinkingLevel? DefaultThinking(Model? m)
    {
        // Model ids contain dots, so look the key up directly.
        if (m is not null && ThinkingLevels.TryParse(Get("modelThinkingLevels").Get(m.Key).Str(), out var own)) return own;
        return ThinkingLevels.TryParse(Str("defaultThinkingLevel"), out var l) ? l : null;
    }
    public CompactionSettings Compaction(Model? m)
    {
        var o = m is null ? null : Get("compaction.modelOverrides").Get(m.Key);
        long V(string n, long d) => o.Get(n) is { } v ? v.Long() : Get("compaction." + n) is { } g ? g.Long() : d;
        return new(Bool("compaction.enabled", true), V("reserveTokens", 16384), V("keepRecentTokens", 20000));
    }
    public RetrySettings Retry => new(Bool("retry.enabled", true), Int("retry.maxRetries", 3), Int("retry.baseDelayMs", 2000), Int("retry.maxAgentDelayMs", 60000));
    public bool OneAtATime(bool steering) => Str(steering ? "steeringMode" : "followUpMode", "one-at-a-time") != "all";
    public TimeSpan? IdleTimeout => Get("httpIdleTimeoutMs") switch { null => TimeSpan.FromMinutes(5), var n when n.Num() is > 0 and var ms => TimeSpan.FromMilliseconds(ms), _ => null };
    public IReadOnlyDictionary<ThinkingLevel, int>? ThinkingBudgets
    {
        get
        {
            if (Get("thinkingBudgets") is not JsonObject o) return null;
            var r = new Dictionary<ThinkingLevel, int>();
            foreach (var (k, v) in o) if (ThinkingLevels.TryParse(k, out var l) && v.Int() is { } n) r[l] = n;
            return r;
        }
    }

    /// <summary>Applies a <c>defaultTools</c> or <c>--tools</c> list of plain names, or of only <c>+name</c>/<c>-name</c> changes, to a selection.</summary>
    public static List<string> ApplyToolList(IEnumerable<string> current, IReadOnlyList<string> list)
    {
        if (list.Count == 0) return current.ToList();
        var deltas = list.Count(x => x.StartsWith('+') || x.StartsWith('-'));
        if (deltas == 0) return list.Distinct().ToList();
        if (deltas != list.Count) throw new ArgumentException("Plain tool names and +name/-name entries cannot be mixed");
        var r = current.ToList();
        foreach (var x in list) if (x[0] == '-') r.Remove(x[1..]); else if (!r.Contains(x[1..])) r.Add(x[1..]);
        return r;
    }
}
