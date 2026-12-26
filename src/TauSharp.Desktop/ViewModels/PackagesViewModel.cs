using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;

namespace TauSharp.Desktop.ViewModels;

/// <summary>A package that the user has.</summary>
public sealed partial class PackageRow(InstalledPackage package) : ObservableObject
{
    public PackageSource Id => package.Source;
    public string Source => package.Source.Text;
    public string? Version => package.Version;
    public string Name => package.Source.Kind switch
    {
        PackageKind.Git => package.Source.GitPath,
        PackageKind.Local => AppPaths.Display(package.Source.Location),
        _ => package.Source.Location,
    };
    public string Status => string.Join(", ", new[]
    {
        package.IsMissing ? package.Source.Kind == PackageKind.Local ? "Not found" : "Downloaded when the next session starts" : null,
        package.Version, package.Source.Pinned ? "fixed version" : null,
        Count("extensions", "extension"), Count("skills", "skill"), Count("prompts", "prompt template"), Count("themes", "theme"),
    }.OfType<string>());
    private string? Count(string kind, string name) => package.Contents.GetValueOrDefault(kind) is > 0 and var n ? $"{n} {name}{(n == 1 ? "" : "s")}" : null;

    /// <summary>The version that an update would bring.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUpdate), nameof(UpdateLabel))] public partial string? Newer { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UpdateLabel))] public partial bool IsUpdating { get; set; }
    public bool CanUpdate => Newer is not null;
    public string UpdateLabel => IsUpdating ? "Updating…" : $"Update to {Newer}";
}

/// <summary>A package that the user could install.</summary>
public sealed partial class CatalogRow(CatalogPackage package) : ObservableObject
{
    public CatalogPackage Package => package;
    public string Name => package.Name;
    public string Description { get; } = ToolText.OneLine(package.Description);
    public bool HasDescription => Description.Length > 0;
    public string? Warning => package.Warning;
    public string? Website => package.Website;
    public string? Page { get; } = Try(package.Source) is { } s ? PackageCatalog.PageOf(s) : null;
    public string? Identity { get; } = Try(package.Source)?.Identity;
    public string About => string.Join(", ", new[]
    {
        package.Owner is { } o ? $"by {o}" : null, package.Version,
        package.Downloads is { } n ? $"{n:N0} {(n == 1 ? "download" : "downloads")}" : null, package.Version is null ? package.Source : null,
    }.OfType<string>());

    // The button stays the same one through all of this, so that it keeps the keyboard.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label))] public partial bool IsInstalled { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label))] public partial bool IsBusy { get; set; }
    public string Label => IsBusy ? IsInstalled ? "Removing…" : "Installing…" : IsInstalled ? "Remove" : "Install";

    private static PackageSource? Try(string source) { try { return PackageStore.Parse(source); } catch (ArgumentException) { return null; } }
}

/// <summary>Settings > Extensions: the installed packages, and finding more on nuget.org.</summary>
public sealed partial class PackagesViewModel(IHarness harness) : ObservableObject
{
    private const int PageSize = 20;
    /// <summary>How long to wait for the next letter before asking nuget.org.</summary>
    internal static TimeSpan Pause { get; set; } = TimeSpan.FromMilliseconds(350);

    private PackageStore Store => harness.Packages;
    public Func<string, string, Task<bool>> Confirm { get; set; } = (_, _) => Task.FromResult(true);
    public event Action<string>? UrlRequested;
    /// <summary>Something the user asked for did not work.</summary>
    public event Action<string>? Failed;
    /// <summary>Packages came, went or changed.</summary>
    public event Action? Changed;
    /// <summary>A row went, and with it maybe the keyboard.</summary>
    public event Action? Rearranged;

    [ObservableProperty] public partial bool IsFinding { get; set; }
    partial void OnIsFindingChanged(bool value) { if (value && !_searched) _ = FindAsync(TimeSpan.Zero); }
    [RelayCommand] private void Find() => IsFinding = true;
    [RelayCommand] private void ShowInstalled() => IsFinding = false;
    [RelayCommand] private void Open(string? url) { if (url is not null) UrlRequested?.Invoke(url); }

    private void Fail(string text, Exception e)
    {
        harness.Log.Write(LogKind.Notice, e, text);
        Failed?.Invoke($"{text}: {e.Message}");
    }

    // ---- Installed ----

    public ObservableCollection<PackageRow> Installed { get; } = [];
    [ObservableProperty] public partial bool HasInstalled { get; private set; }

    /// <summary>Reads the settings, and then looks for newer versions without waiting for them.</summary>
    public async Task LoadAsync()
    {
        await ReadAsync();
        _ = CheckAsync();
    }

    private async Task ReadAsync()
    {
        IReadOnlyList<InstalledPackage> now;
        try { now = await Task.Run(Store.ListAsync); }
        catch (Exception e) when (e is not OperationCanceledException) { Fail("The packages could not be read", e); return; }
        var newer = Installed.Where(r => r.Newer is not null && r.Newer != r.Version).ToDictionary(r => (r.Source, r.Version), r => r.Newer);
        Installed.Clear();
        foreach (var p in now) Installed.Add(new(p) { Newer = newer.GetValueOrDefault((p.Source.Text, p.Version)) });
        HasInstalled = Installed.Count > 0;
        Mark();
        Rearranged?.Invoke();
    }

    private Task CheckAsync() => Task.WhenAll(Installed.ToList().Select(async row =>
    {
        try { row.Newer = await Task.Run(() => Store.NewerAsync(row.Id, CancellationToken.None)); }
        // Nobody asked for this, so being offline is not worth a message.
        catch (Exception e) { harness.Log.Handled($"Looking for a newer version of {row.Name}", e); }
    }));

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task Update(PackageRow row)
    {
        if (row.IsUpdating || !row.CanUpdate) return;
        row.IsUpdating = true;
        try
        {
            if (await Task.Run(() => Store.UpdateAsync(row.Id, CancellationToken.None)) is { } problem) Failed?.Invoke($"{row.Name} was updated. {problem}");
        }
        catch (Exception e) { Fail($"{row.Name} could not be updated", e); return; }
        finally { row.IsUpdating = false; }
        await ReadAsync();
        Changed?.Invoke();
    }

    [RelayCommand] private Task Remove(PackageRow row) => RemoveAsync(row.Id, row.Name);

    private async Task RemoveAsync(PackageSource source, string name)
    {
        var text = source.Kind == PackageKind.Local ? "Its extensions, skills, prompt templates and themes are no longer used. The files stay where they are."
            : "Its extensions, skills, prompt templates and themes are deleted from this computer. You can install it again later.";
        if (!await Confirm($"Remove {name}?", text)) return;
        try { await Task.Run(() => Store.RemoveAsync(source)); }
        catch (Exception e) { Fail($"{name} could not be removed", e); return; }
        await ReadAsync();
        Changed?.Invoke();
    }

    // ---- Find ----

    private bool _searched;
    private CancellationTokenSource? _search;
    [ObservableProperty] public partial string Query { get; set; } = "";
    partial void OnQueryChanged(string value) => _ = FindAsync(Pause);
    public ObservableCollection<CatalogRow> Recommended { get; } = [];
    public ObservableCollection<CatalogRow> Results { get; } = [];
    [ObservableProperty] public partial bool HasRecommended { get; private set; }
    [ObservableProperty] public partial bool HasMore { get; private set; }
    /// <summary>What to say instead of results.</summary>
    [ObservableProperty] public partial string? Note { get; private set; } = "Searching…";
    [ObservableProperty] public partial bool IsFailed { get; private set; }

    [RelayCommand] private Task Again() => FindAsync(TimeSpan.Zero);
    [RelayCommand] private Task More() => FindAsync(TimeSpan.Zero, true);

    /// <summary>A newer search takes the place of one that is under way.</summary>
    private async Task FindAsync(TimeSpan pause, bool more = false)
    {
        _searched = true;
        _search?.Cancel();
        using var mine = _search = new();
        var (text, skip) = (Query, more ? Results.Count : 0);
        try
        {
            if (pause > TimeSpan.Zero) await Task.Delay(pause, mine.Token);
            // The last results stay until there are new ones, so that the page does not flicker.
            if (Results.Count == 0) (Note, IsFailed) = ("Searching…", false);
            if (Recommended.Count == 0) _ = RecommendAsync();
            var page = await Task.Run(() => Store.Catalog.SearchAsync(text, skip, PageSize, mine.Token));
            if (_search != mine) return;
            if (!more) Results.Clear();
            foreach (var p in page.Packages) if (Results.All(r => r.Package.Source != p.Source)) Results.Add(new(p));
            HasMore = page.Packages.Count > 0 && skip + page.Packages.Count < page.Total;
            HasRecommended = Recommended.Count > 0 && text.Trim().Length == 0;
            (Note, IsFailed) = (Results.Count > 0 ? null : text.Trim().Length > 0 ? "Nothing on nuget.org matches." : "Nobody has published an extension on nuget.org yet.", false);
            Mark();
        }
        catch (OperationCanceledException) { /* A newer search goes on. */ }
        catch (Exception e)
        {
            harness.Log.Write(LogKind.Notice, e, "Searching for extensions");
            if (_search != mine) return;
            Results.Clear();
            (HasMore, Note, IsFailed) = (false, $"nuget.org could not be searched: {e.Message}", true);
        }
        finally { if (_search == mine) _search = null; }
    }

    private async Task RecommendAsync()
    {
        try
        {
            var list = await Task.Run(() => Store.Catalog.RecommendedAsync());
            if (Recommended.Count > 0) return;
            foreach (var p in list) Recommended.Add(new(p));
            HasRecommended = Recommended.Count > 0 && Query.Trim().Length == 0;
            Mark();
        }
        catch (Exception e) { harness.Log.Handled("Reading the list of recommended extensions", e); }
    }

    /// <summary>Shows which of the found packages are there already.</summary>
    private void Mark()
    {
        var have = Installed.Select(r => r.Id.Identity).ToHashSet();
        foreach (var r in Results.Concat(Recommended)) r.IsInstalled = r.Identity is { } id && have.Contains(id);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task InstallOrRemove(CatalogRow row)
    {
        if (row.IsBusy) return;
        row.IsBusy = true;
        try
        {
            if (row.IsInstalled) { if (Installed.FirstOrDefault(r => r.Id.Identity == row.Identity) is { } there) await RemoveAsync(there.Id, row.Name); }
            else if (await InstallAsync(row.Package) is { } error) Failed?.Invoke(error);
        }
        finally { row.IsBusy = false; }
    }

    // ---- From elsewhere ----

    [ObservableProperty] public partial string Other { get; set; } = "";
    partial void OnOtherChanged(string value) => OtherError = null;
    [ObservableProperty] public partial string? OtherError { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OtherLabel))] public partial bool IsOtherBusy { get; private set; }
    public string OtherLabel => IsOtherBusy ? "Installing…" : "Install";

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task InstallOther()
    {
        var source = Other.Trim();
        if (IsOtherBusy || source.Length == 0) return;
        (IsOtherBusy, OtherError) = (true, null);
        try
        {
            OtherError = await InstallAsync(new(source, source, ""));
            if (OtherError is null && Installed.Any(r => r.Source == source || r.Id.Kind == PackageKind.Local)) Other = "";
        }
        finally { IsOtherBusy = false; }
    }

    /// <summary>Asks and installs. Returns what went wrong, or null also when the user said no.</summary>
    private async Task<string?> InstallAsync(CatalogPackage package)
    {
        try
        {
            var source = PackageStore.Parse(package.Source);
            if (!await Confirm($"Install {package.Name}?", await AboutAsync(package, source))) return null;
            await Task.Run(() => Store.InstallAsync(package.Source, CancellationToken.None));
        }
        catch (Exception e)
        {
            harness.Log.Write(LogKind.Notice, e, $"Installing {package.Source}");
            return $"{package.Name} could not be installed: {e.Message}";
        }
        await ReadAsync();
        Changed?.Invoke();
        return null;
    }

    /// <summary>What one should know before running somebody's program.</summary>
    private async Task<string> AboutAsync(CatalogPackage package, PackageSource source)
    {
        var where = package.Website;
        if (source.Kind == PackageKind.NuGet && package.Version is { } version)
            try { where = await Task.Run(() => Store.Catalog.RepositoryAsync(source.Location, version)); }
            catch (Exception e) { harness.Log.Handled($"Reading about {package.Source}", e); }
        var from = source.Kind switch { PackageKind.NuGet => "nuget.org", PackageKind.Npm => "npm", PackageKind.Git => source.GitPath, _ => AppPaths.Display(source.Location) };
        return $"""
            {(package.Owner is { } owner && source.Kind == PackageKind.NuGet ? $"Published by {owner} on {from}." : $"From {from}.")}{(package.Warning is { } w ? " " + w : "")}

            Extensions are programs with your permissions. They can read your files, use your sign-ins and go online, and nobody checks what they do. Install only what you trust.{(source.Kind != PackageKind.NuGet ? "" : where is null ? "\n\nIt does not say where its source code is." : $"\n\nSource code, as the author states it: {where}")}
            """;
    }
}
