using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

public enum PackageKind { NuGet, Npm, Git, Local }

/// <summary>Where a package comes from.</summary>
/// <param name="Location">Package id, clone URL or absolute path.</param>
/// <param name="Version">NuGet or npm version, or git ref.</param>
public sealed record PackageSource(PackageKind Kind, string Location, string? Version, string Text)
{
    /// <summary>Two sources with the same identity are the same package.</summary>
    public string Identity => Kind switch { PackageKind.Git => "git:" + GitPath, PackageKind.NuGet => "nuget:" + Location.ToLowerInvariant(), PackageKind.Npm => "npm:" + Location, _ => "local:" + Location };
    public bool Pinned => Version is not null;

    /// <summary>Host and path of a git URL, safe to use as a directory.</summary>
    public string GitPath
    {
        get
        {
            var s = Location;
            var i = s.IndexOf("://", StringComparison.Ordinal);
            s = i >= 0 ? s[(i + 3)..] : s.Replace(':', '/');
            if (s.IndexOf('@') is >= 0 and var at && at < (s.IndexOf('/') is >= 0 and var sl ? sl : s.Length)) s = s[(at + 1)..];
            if (s.EndsWith(".git")) s = s[..^4];
            var parts = s.Split('/', '\\').Where(p => p.Length > 0).ToArray();
            if (parts.Length == 0 || parts.Any(p => p is "." or "..")) throw new ArgumentException($"Invalid git source: {Location}");
            return string.Join('/', parts.Select(p => string.Concat(p.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'))));
        }
    }

    /// <param name="baseDir">Base of relative local paths.</param>
    public static PackageSource Parse(string text, string baseDir)
    {
        text = text.Trim();
        if (text.StartsWith("nuget:")) { var (id, v) = Split(text[6..], '@'); return Id(id) ? new(PackageKind.NuGet, id, v, text) : throw new ArgumentException($"Invalid package id: {id}"); }
        if (text.StartsWith("npm:"))
        {
            var (id, v) = Split(text[4..], '@');
            var name = id.StartsWith('@') ? id[1..].Split('/') : [id];
            return name.Length <= 2 && name.All(Id) ? new(PackageKind.Npm, id, v, text) : throw new ArgumentException($"Invalid package name: {id}");
        }
        if (text.StartsWith("git:") || text.Contains("://") || text.StartsWith("git@"))
        {
            var s = text.StartsWith("git:") && !text.StartsWith("git://") ? text[4..] : text;
            var scheme = s.IndexOf("://", StringComparison.Ordinal);
            // The ref follows the last @ after the path has begun.
            var path = s.IndexOf('/', scheme < 0 ? 0 : scheme + 3); var at = s.LastIndexOf('@');
            var (url, r) = path >= 0 && at > path ? (s[..at], s[(at + 1)..]) : (s, null);
            if (scheme < 0 && !url.Contains('@')) url = "https://" + url;
            if (url.StartsWith('-') || r?.StartsWith('-') == true || url.StartsWith("ext::")) throw new ArgumentException($"Invalid git source: {text}");
            var p = new PackageSource(PackageKind.Git, url, r, text); _ = p.GitPath;
            return p;
        }
        return new(PackageKind.Local, Path.GetFullPath(AppPaths.Expand(text, baseDir)), null, text);
        static (string, string?) Split(string s, char c) { var i = s.LastIndexOf(c); return i > 0 ? (s[..i], s[(i + 1)..]) : (s, null); }
        static bool Id(string s) => s.Length > 0 && !s.StartsWith('.') && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    }
}

/// <summary>A configured package.</summary>
/// <param name="Filters">Per resource kind, the entries of the object form in settings.</param>
public sealed record PackageEntry(PackageSource Source, SettingsScope Scope, IReadOnlyDictionary<string, List<string>> Filters, bool Autoload = true);

/// <summary>Installs packages from NuGet, npm and git, and finds the resources in them. Installation never runs package scripts.</summary>
public sealed class PackageManager(string agentDir, string cwd, HttpClient? http = null)
{
    public static readonly string[] Kinds = ["extensions", "skills", "prompts", "themes"];
    readonly HttpClient _http = http ?? ProviderHttp.Client();
    public Action<string>? Progress { get; set; }

    string Root(SettingsScope scope) => Path.Combine(scope == SettingsScope.Global ? agentDir : AppPaths.ProjectDir(cwd), "packages");
    public static string SettingsDir(Settings s, SettingsScope scope) => Path.GetDirectoryName(scope == SettingsScope.Global ? s.GlobalFile : s.ProjectFile)!;

    public string PathOf(PackageSource s, SettingsScope scope) => Within(Root(scope), s);
    static string Within(string root, PackageSource s) => s.Kind switch
    {
        PackageKind.NuGet => Path.Combine(root, "nuget", s.Location.ToLowerInvariant()), PackageKind.Npm => Path.Combine([root, "npm", .. s.Location.Split('/')]),
        PackageKind.Git => Path.Combine([root, "git", .. s.GitPath.Split('/')]), _ => s.Location,
    };

    // ---- Configuration ----

    public static List<PackageEntry> Configured(Settings s, SettingsScope scope)
    {
        var r = new List<PackageEntry>();
        if ((scope == SettingsScope.Global ? s.GlobalFile : s.ProjectFile) is null || s.Snapshot(scope)["packages"] is not JsonArray list) return r;
        var dir = SettingsDir(s, scope);
        foreach (var n in list)
            try
            {
                if ((n.Str() ?? n.Get("source").Str()) is not { } text) continue;
                r.Add(new(PackageSource.Parse(text, dir), scope, n is JsonObject o ? Kinds.Where(o.ContainsKey).ToDictionary(k => k, k => o[k] is JsonArray a ? a.Select(x => x.Str()).OfType<string>().ToList() : []) : new Dictionary<string, List<string>>(), n.Get("autoload").Bool() ?? true));
            }
            catch (ArgumentException e) { s.Errors.Add(e.Message); }
        return r;
    }

    public async Task<string> InstallAsync(Settings settings, string source, SettingsScope scope, string baseDir, CancellationToken ct = default)
    {
        var s = PackageSource.Parse(source, baseDir);
        if (s.Kind == PackageKind.Local && !Path.Exists(s.Location)) throw new FileNotFoundException($"Path does not exist: {s.Location}");
        var path = await EnsureAsync(s, scope, true, ct);
        var list = Without(settings, s, scope, out _);
        list.Add(s.Kind == PackageKind.Local ? JsonValue.Create(Path.GetRelativePath(SettingsDir(settings, scope), s.Location) is var rel && !Path.IsPathRooted(rel) && scope == SettingsScope.Project ? rel.Replace('\\', '/') : s.Location) : s.Text);
        settings.Set("packages", list, scope);
        return path;
    }

    public bool Remove(Settings settings, string source, SettingsScope scope, string baseDir)
    {
        var s = PackageSource.Parse(source, baseDir);
        var list = Without(settings, s, scope, out var found);
        if (!found) return false;
        settings.Set("packages", list.Count > 0 ? list : null, scope);
        if (s.Kind != PackageKind.Local) DeleteDirectory(PathOf(s, scope));
        return true;
    }

    static JsonArray Without(Settings settings, PackageSource s, SettingsScope scope, out bool found)
    {
        var r = new JsonArray(); found = false; var dir = SettingsDir(settings, scope);
        foreach (var n in settings.Snapshot(scope)["packages"] as JsonArray ?? [])
        {
            string? id = null;
            try { id = (n.Str() ?? n.Get("source").Str()) is { } t ? PackageSource.Parse(t, dir).Identity : null; } catch (ArgumentException) { }
            if (id == s.Identity) found = true; else r.Add(n?.DeepClone());
        }
        return r;
    }

    // ---- Installation ----

    /// <summary>Makes sure that the package is on disk and returns its directory.</summary>
    /// <param name="update">Also looks for a newer version when it is installed already.</param>
    public async Task<string> EnsureAsync(PackageSource s, SettingsScope scope, bool update, CancellationToken ct = default) => await EnsureAsync(s, PathOf(s, scope), update, ct);

    /// <summary>Fetches a package for one run only.</summary>
    public async Task<string> EnsureTemporaryAsync(PackageSource s, CancellationToken ct = default)
    {
        var dir = Within(Path.Combine(agentDir, "tmp", "extensions"), s);
        try { return await EnsureAsync(s, dir, true, ct); }
        catch (Exception e) when (e is not OperationCanceledException && s.Kind != PackageKind.Local && Directory.Exists(dir)) { return dir; }
    }

    async Task<string> EnsureAsync(PackageSource s, string dir, bool update, CancellationToken ct)
    {
        if (s.Kind == PackageKind.Local) return dir;
        var marker = Path.Combine(dir, ".version"); var have = File.Exists(marker) ? File.ReadAllText(marker) : null;
        if (s.Kind == PackageKind.Git) { if (!Directory.Exists(Path.Combine(dir, ".git")) || update && !AppPaths.Offline) await GitAsync(s, dir, ct); return dir; }
        if (have is not null && (!update || have == s.Version || AppPaths.Offline)) return dir;
        if (AppPaths.Offline) throw new InvalidOperationException($"{s.Text} is not installed, and offline mode is on");
        var version = s.Kind == PackageKind.Npm ? await NpmVersionAsync(s, ct) : (await NuGetVersionAsync(s.Location, s.Version, ct), null, null);
        if (have == version.Version) return dir;
        Progress?.Invoke($"Installing {s.Location} {version.Version}");
        var temp = dir + ".tmp-" + Guid.NewGuid().ToString("n")[..8];
        try
        {
            Directory.CreateDirectory(temp);
            if (s.Kind == PackageKind.Npm) await NpmAsync(version.Url!, version.Integrity, temp, ct); else await NuGetAsync(s.Location, version.Version, temp, ct);
            await File.WriteAllTextAsync(Path.Combine(temp, ".version"), version.Version, ct);
            DeleteDirectory(dir);
            Directory.Move(temp, dir);
        }
        finally { DeleteDirectory(temp); }
        return dir;
    }

    /// <summary>What is on disk: a version, or the start of a commit. Null when it is missing or used where it is.</summary>
    public async Task<string?> InstalledVersionAsync(PackageSource s, SettingsScope scope, CancellationToken ct = default)
    {
        var dir = PathOf(s, scope);
        if (s.Kind == PackageKind.Git) return Directory.Exists(Path.Combine(dir, ".git")) && await Exec.RunAsync("git", ["rev-parse", "HEAD"], dir, TimeSpan.FromSeconds(20), ct) is { ExitCode: 0 } r ? Commit(r.Stdout) : null;
        return s.Kind != PackageKind.Local && Path.Combine(dir, ".version") is var marker && File.Exists(marker) ? await File.ReadAllTextAsync(marker, ct) : null;
    }
    static string? Commit(string s) => s.Trim() is { Length: >= 7 } c ? c[..7] : null;

    /// <summary>The version that an update would bring, or null when there is none. A package with a fixed version has none.</summary>
    public async Task<string?> NewerVersionAsync(PackageSource s, SettingsScope scope, CancellationToken ct = default)
    {
        if (s.Pinned || s.Kind == PackageKind.Local || AppPaths.Offline || await InstalledVersionAsync(s, scope, ct) is not { } have) return null;
        var latest = s.Kind switch
        {
            PackageKind.NuGet => await NuGetVersionAsync(s.Location, null, ct),
            PackageKind.Npm => (await NpmVersionAsync(s, ct)).Version,
            // Nobody asked for this check, so it must not open a window to sign in.
            _ => await Exec.RunAsync("git", ["-c", "credential.interactive=false", "ls-remote", "origin", "HEAD"], PathOf(s, scope), TimeSpan.FromSeconds(20), ct) is { ExitCode: 0 } r ? Commit(r.Stdout) : null,
        };
        return latest == have ? null : latest;
    }

    static void DeleteDirectory(string d)
    {
        if (!Directory.Exists(d)) return;
        // Git marks its objects read-only, which stops deletion on Windows.
        foreach (var f in Directory.EnumerateFiles(d, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })) if (File.GetAttributes(f).HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(d, true);
    }

    async Task GitAsync(PackageSource s, string dir, CancellationToken ct)
    {
        async Task<string> Git(string where, params string[] a)
        {
            var r = await Exec.RunAsync("git", a, where, TimeSpan.FromMinutes(5), ct);
            return r.ExitCode == 0 ? r.Stdout.Trim() : throw new InvalidOperationException($"git {a[0]} failed: {r.Stderr.Trim()}");
        }
        if (!Directory.Exists(Path.Combine(dir, ".git")))
        {
            Progress?.Invoke($"Cloning {s.Location}");
            DeleteDirectory(dir);
            Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
            await Git(Path.GetDirectoryName(dir)!, "clone", "--quiet", "--", s.Location, dir);
        }
        else await Git(dir, "fetch", "--quiet", "--tags", "--force", "origin");
        if (s.Version is { } r)
        {
            var remote = await Exec.RunAsync("git", ["rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{r}"], dir, null, ct);
            await Git(dir, "checkout", "--quiet", "--force", "--detach", remote.ExitCode == 0 ? remote.Stdout.Trim() : r);
        }
        else { await Git(dir, "remote", "set-head", "origin", "--auto"); await Git(dir, "reset", "--quiet", "--hard", "origin/HEAD"); }
    }

    async Task<(string Version, string? Url, string? Integrity)> NpmVersionAsync(PackageSource s, CancellationToken ct)
    {
        var doc = await JsonAsync($"https://registry.npmjs.org/{s.Location.Replace("/", "%2f")}", ct);
        var v = s.Version is null ? doc["dist-tags"].Get("latest").Str() : doc["dist-tags"].Get(s.Version).Str() ?? s.Version;
        if (v is null || doc["versions"].Get(v) is not { } m)
        {
            // Not an exact version or tag, so a range such as ^1.2.
            var range = NpmRange(s.Version ?? "*");
            v = (doc["versions"] as JsonObject)?.Select(x => x.Key).Where(x => SemVer.TryParse(x, out var p) && !p.IsPrerelease && range(p)).MaxBy(x => SemVer.Parse(x)) ?? throw new InvalidOperationException($"No version of {s.Location} matches {s.Version}");
            m = doc["versions"].Get(v)!;
        }
        return (v, m.Get("dist").Get("tarball").Str(), m.Get("dist").Get("integrity").Str());
    }

    static Func<SemVer, bool> NpmRange(string r)
    {
        r = r.Trim();
        if (r is "*" or "" or "latest") return _ => true;
        var caret = r[0] == '^'; var tilde = r[0] == '~';
        var parts = r.TrimStart('^', '~', '=', 'v', '>').Split('.').TakeWhile(p => p is not ("x" or "*")).ToArray();
        if (!SemVer.TryParse(string.Join('.', parts.Concat(["0", "0", "0"]).Take(3)), out var min)) throw new ArgumentException($"Unsupported version range: {r}");
        if (r.StartsWith(">=")) return v => v.CompareTo(min) >= 0;
        var fixedParts = caret ? min.Major > 0 ? 1 : min.Minor > 0 ? 2 : 3 : tilde ? Math.Min(2, parts.Length) : parts.Length;
        return v => v.CompareTo(min) >= 0 && (fixedParts < 1 || v.Major == min.Major) && (fixedParts < 2 || v.Minor == min.Minor) && (fixedParts < 3 || v.Patch == min.Patch);
    }

    async Task NpmAsync(string url, string? integrity, string dir, CancellationToken ct)
    {
        var data = await _http.GetByteArrayAsync(url, ct);
        if (integrity?.Split(' ').FirstOrDefault(x => x.StartsWith("sha512-")) is { } want && Convert.ToBase64String(SHA512.HashData(data)) != want[7..]) throw new InvalidDataException("The downloaded package does not match its checksum");
        using var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } e)
        {
            // Everything is below one directory, normally "package". Links are not allowed in npm packages.
            if (e.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || e.Name.IndexOf('/') is not (> 0 and var i)) continue;
            var target = Path.GetFullPath(Path.Combine(dir, e.Name[(i + 1)..]));
            if (!AppPaths.IsInside(target, dir)) throw new InvalidDataException($"Unsafe path in package: {e.Name}");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await e.ExtractToFileAsync(target, true, ct);
        }
    }

    internal const string NuGetBase = "https://api.nuget.org/v3-flatcontainer";

    async Task<string> NuGetVersionAsync(string id, string? wanted, CancellationToken ct)
    {
        // Exact, or the minimum of a range as in a .nuspec: "1.2" or "[1.2, )".
        var min = wanted?.Trim('[', ']', '(', ')').Split(',')[0].Trim();
        var all = ((await JsonAsync($"{NuGetBase}/{id.ToLowerInvariant()}/index.json", ct))["versions"] as JsonArray)?.Select(x => x.Str()).OfType<string>().Select(v => (Text: v, Ok: SemVer.TryParse(v, out var p), Version: p)).Where(v => v.Ok).ToList() ?? [];
        if (string.IsNullOrEmpty(min)) return (all.Where(v => !v.Version.IsPrerelease).DefaultIfEmpty(all.LastOrDefault()).MaxBy(v => v.Version).Text) ?? throw new InvalidOperationException($"{id} has no versions");
        if (!SemVer.TryParse(min, out var m)) throw new ArgumentException($"Unsupported version: {wanted}");
        return all.Where(v => v.Version.CompareTo(m) >= 0).OrderBy(v => v.Version).Select(v => v.Text).FirstOrDefault() ?? throw new InvalidOperationException($"{id} {wanted} not found");
    }

    /// <summary>
    /// Unpacks a NuGet package. The assemblies for this runtime, with those of its dependencies that the host does not have,
    /// become the extension <c>extensions/&lt;id&gt;/</c> unless the package brings its own <c>extensions</c> directory or manifest.
    /// </summary>
    async Task NuGetAsync(string id, string version, string dir, CancellationToken ct)
    {
        using (var zip = await DownloadNuGet(id, version, ct)) zip.ExtractToDirectory(dir, true);
        if (Directory.Exists(Path.Combine(dir, "extensions")) || Manifest(dir) is not null) return;
        var target = Path.Combine(dir, "extensions", id); var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var todo = new Queue<(string Id, string Version)>([(id, version)]);
        while (todo.TryDequeue(out var p))
        {
            if (!done.Add(p.Id)) continue;
            using var zip = await DownloadNuGet(p.Id, p.Version, ct);
            var best = zip.Entries.Where(e => e.FullName.StartsWith("lib/")).Select(e => e.FullName.Split('/')[1]).Distinct().Select(f => (f, Score: Framework(f))).Where(x => x.Score >= 0).OrderByDescending(x => x.Score).Select(x => x.f).FirstOrDefault();
            foreach (var e in zip.Entries.Where(e => best is not null && e.FullName.StartsWith($"lib/{best}/") && e.FullName.Count(c => c == '/') == 2 && e.Name.EndsWith(".dll")))
            {
                Directory.CreateDirectory(target);
                e.ExtractToFile(Path.Combine(target, Path.GetFileName(e.Name)), true);
            }
            if (zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".nuspec") && !e.FullName.Contains('/')) is not { } spec) continue;
            using var stream = spec.Open();
            var groups = XDocument.Load(stream).Descendants().Where(x => x.Name.LocalName == "dependencies").SelectMany(x => x.Elements()).ToList();
            var deps = groups.Any(g => g.Name.LocalName == "group") ? groups.Where(g => g.Name.LocalName == "group").Select(g => (g, Score: Framework(NuGetShort(g.Attribute("targetFramework")?.Value)))).Where(x => x.Score >= 0).OrderByDescending(x => x.Score).FirstOrDefault().g?.Elements() ?? [] : groups;
            foreach (var d in deps)
                if (d.Attribute("id")?.Value is { } dep && !IsHost(dep)) todo.Enqueue((dep, await NuGetVersionAsync(dep, d.Attribute("version")?.Value, ct)));
        }
    }
    // The desktop app has libraries that the terminal version lacks, and both load the same package. So only what every TauSharp has counts.
    static readonly string[] HostPrefixes = ["TauSharp.", "System.", "Microsoft.", "SkiaSharp"];
    static readonly HashSet<string> HostAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator).Select(p => Path.GetFileNameWithoutExtension(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    static bool IsHost(string id) => HostAssemblies.Contains(id) && HostPrefixes.Any(p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase)) || id.StartsWith("NETStandard.") || id.StartsWith("Microsoft.NETCore.");

    static string NuGetShort(string? f) => f is null ? "any" : f.ToLowerInvariant().Replace(".netstandard", "netstandard").Replace(".netcoreapp", "net").TrimStart('.');
    /// <summary>How well assemblies for a framework fit this runtime; negative when they do not.</summary>
    static int Framework(string f)
    {
        if (f is "any" or "") return 0;
        if (f.StartsWith("netstandard") && System.Version.TryParse(f[11..], out var s)) return s <= new Version(2, 1) ? 100 + s.Major * 10 + s.Minor : -1;
        var t = f.StartsWith("netcoreapp") ? f[10..] : f.StartsWith("net") ? f[3..] : "";
        return !t.Contains('-') && t.Contains('.') && System.Version.TryParse(t, out var v) && v.Major <= Environment.Version.Major ? 1000 + v.Major * 10 + v.Minor : -1;
    }

    async Task<ZipArchive> DownloadNuGet(string id, string version, CancellationToken ct)
    {
        var (i, v) = (id.ToLowerInvariant(), version.ToLowerInvariant());
        return new(new MemoryStream(await _http.GetByteArrayAsync($"{NuGetBase}/{i}/{v}/{i}.{v}.nupkg", ct)));
    }

    async Task<JsonObject> JsonAsync(string url, CancellationToken ct)
    {
        using var r = await _http.GetAsync(url, ct);
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException(r.StatusCode == System.Net.HttpStatusCode.NotFound ? "Package not found" : $"{new Uri(url).Host} answered {(int)r.StatusCode}");
        return Json.ParseObject(await r.Content.ReadAsStringAsync(ct)) ?? throw new InvalidDataException("Unexpected answer from the package registry");
    }

    // ---- Contents ----

    /// <summary>The declaration of a package: <c>tausharp.json</c>, or the <c>tausharp</c> or <c>pi</c> key of <c>package.json</c>.</summary>
    static JsonObject? Manifest(string dir)
    {
        var own = Path.Combine(dir, AppPaths.AppName + ".json"); var npm = Path.Combine(dir, "package.json");
        if (File.Exists(own)) return Json.ParseObject(File.ReadAllText(own));
        if (!File.Exists(npm) || Json.ParseObject(File.ReadAllText(npm)) is not { } p) return null;
        return (p[AppPaths.AppName] ?? p["pi"]) as JsonObject;
    }

    /// <summary>The resources of a package as paths, by kind.</summary>
    public static Dictionary<string, List<string>> Contents(string dir)
    {
        var r = new Dictionary<string, List<string>>();
        var m = Manifest(dir);
        var any = Kinds.Any(k => Directory.Exists(Path.Combine(dir, k)));
        foreach (var k in Kinds)
        {
            var list = r[k] = [];
            if (m?[k] is JsonArray a)
            {
                var entries = a.Select(x => x.Str()).OfType<string>().ToList();
                foreach (var e in entries.Where(e => !e.StartsWith('!')))
                    if (e.Contains('*') || e.Contains('?')) { var g = new Glob(Clean(e), false); list.AddRange(FilesBelow(dir).Where(f => g.IsMatch(f)).Select(f => Path.Combine(dir, f))); }
                    else if (Path.GetFullPath(Path.Combine(dir, e)) is var p && AppPaths.IsInside(p, dir)) list.AddRange(Items(k, p));
                foreach (var e in entries.Where(e => e.StartsWith('!'))) { var g = new Glob(Clean(e[1..]), false); list.RemoveAll(f => g.IsMatch(Path.GetRelativePath(dir, f).Replace('\\', '/'))); }
            }
            else if (m is null && Directory.Exists(Path.Combine(dir, k))) list.AddRange(Items(k, Path.Combine(dir, k)));
        }
        // A directory without any structure is a single extension.
        if (m is null && !any && ExtensionLoader.IsExtensionDirectory(dir)) r["extensions"].Add(dir);
        return r;
        static string Clean(string s) => s.StartsWith("./") ? s[2..] : s;
    }

    static IEnumerable<string> FilesBelow(string dir) => Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true }).Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).Where(f => !f.StartsWith("node_modules/") && !f.StartsWith(".git/"));

    /// <summary>Single resources in a file or directory.</summary>
    public static IEnumerable<string> Items(string kind, string path)
    {
        if (File.Exists(path)) return [path];
        if (!Directory.Exists(path)) return [];
        switch (kind)
        {
            case "extensions": return ExtensionLoader.Discover(path) is var d && d.Any() ? d : ExtensionLoader.IsExtensionDirectory(path) ? [path] : [];
            case "skills": var s = new List<Skill>(); Skills.Load(path, new(""), s, []); return s.Select(x => x.FilePath);
            default: return Directory.GetFiles(path, kind == "themes" ? "*.json" : "*.md").Order(StringComparer.Ordinal);
        }
    }

    /// <summary>Applies the filters of a settings entry to one resource.</summary>
    /// <param name="enabled">What it is without a matching filter.</param>
    public static bool Filter(string path, string baseDir, IReadOnlyList<string> filters, bool enabled)
    {
        var rel = Path.GetRelativePath(baseDir, path).Replace('\\', '/'); var full = path.Replace('\\', '/');
        // A skill is named by its directory as well as by its file.
        var names = new List<string> { rel, full, Path.GetFileName(path) };
        if (Path.GetFileName(path) == "SKILL.md") { names.Add(Path.GetDirectoryName(rel)!.Replace('\\', '/')); names.Add(Path.GetDirectoryName(path)!.Replace('\\', '/')); names.Add(Path.GetFileName(Path.GetDirectoryName(path)!)); }
        bool Match(string pattern) { var g = new Glob(pattern.StartsWith("./") ? pattern[2..] : pattern, false); return names.Any(g.IsMatch); }
        bool Exact(string p) => names.Contains((p.StartsWith("./") ? p[2..] : p).TrimEnd('/')) || AppPaths.Expand(p, baseDir).Replace('\\', '/') == full;
        foreach (var f in filters.Where(f => f.StartsWith('!'))) if (Match(f[1..])) enabled = false;
        foreach (var f in filters.Where(f => f.StartsWith('+'))) if (Exact(f[1..])) enabled = true;
        foreach (var f in filters.Where(f => f.StartsWith('-'))) if (Exact(f[1..])) enabled = false;
        return enabled;
    }
}

/// <summary>A semantic version.</summary>
public readonly record struct SemVer(int Major, int Minor, int Patch, string Pre) : IComparable<SemVer>
{
    public bool IsPrerelease => Pre.Length > 0;
    public static SemVer Parse(string s) => TryParse(s, out var v) ? v : throw new FormatException($"Invalid version: {s}");
    public static bool TryParse(string s, out SemVer v)
    {
        v = default;
        s = s.TrimStart('v').Split('+')[0];
        var i = s.IndexOf('-'); var n = (i < 0 ? s : s[..i]).Split('.');
        if (n.Length is < 1 or > 4 || n.Any(x => !int.TryParse(x, out _))) return false;
        int At(int k) => k < n.Length ? int.Parse(n[k]) : 0;
        v = new(At(0), At(1), At(2), i < 0 ? "" : s[(i + 1)..]);
        return true;
    }
    public int CompareTo(SemVer o)
    {
        var c = (Major, Minor, Patch).CompareTo((o.Major, o.Minor, o.Patch));
        if (c != 0 || Pre == o.Pre) return c;
        if (Pre.Length == 0) return 1; if (o.Pre.Length == 0) return -1;
        var (a, b) = (Pre.Split('.'), o.Pre.Split('.'));
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var (x, y) = (int.TryParse(a[i], out var p), int.TryParse(b[i], out var q));
            c = x && y ? p.CompareTo(q) : x ? -1 : y ? 1 : string.CompareOrdinal(a[i], b[i]);
            if (c != 0) return c;
        }
        return a.Length.CompareTo(b.Length);
    }
    public override string ToString() => $"{Major}.{Minor}.{Patch}" + (Pre.Length > 0 ? "-" + Pre : "");
}
