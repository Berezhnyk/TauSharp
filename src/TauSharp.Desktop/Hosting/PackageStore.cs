using TauSharp.CodingAgent;
using TauSharp.Extensibility;

namespace TauSharp.Desktop.Hosting;

/// <summary>A package that the user's settings name.</summary>
/// <param name="Version">Null when the package is used where it is, or when its files are missing.</param>
/// <param name="Contents">How many extensions, skills, prompts and themes it has.</param>
public sealed record InstalledPackage(PackageSource Source, string? Version, bool IsMissing, IReadOnlyDictionary<string, int> Contents);

/// <summary>
/// Installs, updates and removes the user's packages, which the terminal version shares. Sessions take over a change when they
/// reload. The methods read files and unpack archives, so call them off the UI thread.
/// </summary>
public sealed class PackageStore(AgentServices services, Action settingsChanged)
{
    private readonly SemaphoreSlim _changing = new(1, 1);

    /// <summary>Null uses the client that all requests share.</summary>
    public HttpClient? Http { get; set => (field, Catalog) = (value, new(value)); }
    public PackageCatalog Catalog { get; private set; } = new();

    // Relative paths and the settings of a project mean nothing here.
    private PackageManager Manager() => new(services.AgentDir, AppPaths.Home, Http);
    private Settings Settings() => new(services.AgentDir, null, false);

    public static PackageSource Parse(string source) => PackageSource.Parse(source, AppPaths.Home);

    public async Task<IReadOnlyList<InstalledPackage>> ListAsync()
    {
        var (manager, found) = (Manager(), new List<InstalledPackage>());
        foreach (var p in PackageManager.Configured(Settings(), SettingsScope.Global))
        {
            var path = manager.PathOf(p.Source, SettingsScope.Global);
            var items = Items(path);
            found.Add(new(p.Source, await manager.InstalledVersionAsync(p.Source, SettingsScope.Global), !Path.Exists(path), items.ToDictionary(i => i.Key, i => i.Value.Count)));
        }
        return found;
    }

    private static Dictionary<string, List<string>> Items(string path) => File.Exists(path) ? new() { ["extensions"] = [path] } : Directory.Exists(path) ? PackageManager.Contents(path) : [];

    /// <summary>The version that an update would bring, or null.</summary>
    public Task<string?> NewerAsync(PackageSource source, CancellationToken ct) => Manager().NewerVersionAsync(source, SettingsScope.Global, ct);

    /// <summary>Downloads a package and adds it to the settings. One that TauSharp cannot use is removed again, and the reason is thrown.</summary>
    public async Task InstallAsync(string source, CancellationToken ct)
    {
        await _changing.WaitAsync(ct);
        try
        {
            var settings = Settings();
            var path = await Manager().InstallAsync(settings, source, SettingsScope.Global, AppPaths.Home, ct);
            if (Problem(path, source) is { } problem)
            {
                Manager().Remove(settings, source, SettingsScope.Global, AppPaths.Home);
                throw new InvalidOperationException(problem);
            }
        }
        finally { _changing.Release(); }
        settingsChanged();
    }

    /// <summary>Replaces a package with its newest version. Returns what is wrong with that one, or null.</summary>
    public async Task<string?> UpdateAsync(PackageSource source, CancellationToken ct)
    {
        await _changing.WaitAsync(ct);
        try { return Problem(await Manager().EnsureAsync(source, SettingsScope.Global, true, ct), source.Text); }
        finally { _changing.Release(); }
    }

    public async Task RemoveAsync(PackageSource source)
    {
        await _changing.WaitAsync();
        try { Manager().Remove(Settings(), source.Text, SettingsScope.Global, Path.GetDirectoryName(Settings().GlobalFile)!); }
        finally { _changing.Release(); }
        settingsChanged();
    }

    private string? Problem(string path, string source)
    {
        var items = Items(path);
        if (items.Values.All(i => i.Count == 0)) return "It has no extension, skill, prompt template or theme for TauSharp.";
        foreach (var extension in items["extensions"])
            try { services.Loader.Load(extension, new ResourceSource("user", source)); }
            catch (Exception e) { return $"{Path.GetFileName(extension)} does not work with this version of TauSharp. {e.Message}"; }
        return null;
    }
}
