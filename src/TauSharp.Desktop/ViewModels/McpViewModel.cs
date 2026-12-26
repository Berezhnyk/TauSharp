using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Mcp;

namespace TauSharp.Desktop.ViewModels;

/// <summary>A tool of a server, which the user can keep from the agent.</summary>
public sealed class McpToolRow(McpServerRow server, McpToolInfo tool) : ObservableObject
{
    public string Name => tool.Name;
    public string Description { get; } = ToolText.OneLine(tool.Description ?? "");
    public bool IsOn
    {
        get => server.Entry.Config.ExposureOf(tool.Name) != McpExposure.Hidden;
        set { if (value != IsOn) server.Allow(tool.Name, value); }
    }
    public void Refresh() => OnPropertyChanged(nameof(IsOn));
}

public sealed partial class McpServerRow : ObservableObject
{
    private readonly McpViewModel _page;
    private CancellationTokenSource? _run;

    public McpServerRow(McpViewModel page, McpServerEntry entry, bool trusted) => (_page, Entry, IsTrusted) = (page, entry, trusted);

    public McpServerEntry Entry { get; private set; }
    public bool IsTrusted { get; private set; }
    public string Name => Entry.Name;
    /// <summary>The command line as the form takes it, or the address.</summary>
    public string Transport => Entry.Config is McpStdioServerConfig p ? McpInput.Join(p.Args.Prepend(p.Command)) : Entry.Config.Transport;
    public string? About => Entry.Config.Description is { Length: > 0 } d ? d : null;
    public bool IsOverride => Entry.Override is not null;
    /// <summary>A folder can change settings of a server for all folders, but its program is not the folder's.</summary>
    public bool CanEdit => !IsOverride;
    public string RemoveLabel => IsOverride ? "Use the settings for all folders" : "Remove";

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status), nameof(IsFailed), nameof(CanSignIn), nameof(CanSignOut), nameof(Error), nameof(HasTools))] public partial McpCheck? Check { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status), nameof(IsFailed), nameof(CanSignIn))] public partial bool IsBusy { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status), nameof(CanSignIn))] public partial bool IsSigningIn { get; private set; }
    /// <summary>The page to sign in on, for when the browser did not open.</summary>
    [ObservableProperty] public partial string? SignInUrl { get; private set; }
    public ObservableCollection<McpToolRow> Tools { get; } = [];

    /// <summary>It would start in a session now.</summary>
    private bool Runs => Entry.Config.Enabled && IsTrusted && _page.IsOn;
    public bool CanCheck => Runs;
    public bool HasTools => Tools.Count > 0;
    public bool IsFailed => Runs && !IsBusy && Check?.State is McpServerState.Failed or McpServerState.Disconnected;
    public string? Error => Runs ? Check?.Error : null;
    public bool CanSignIn => Runs && !IsBusy && !IsSigningIn && Check?.State == McpServerState.NeedsAuth && Entry.Config is McpHttpServerConfig { UsesOAuth: true };
    public bool CanSignOut => Check?.SignedIn == true;
    public string Status => (this, Check) switch
    {
        ({ Entry.Config.Enabled: false }, _) => "Off",
        ({ IsTrusted: false }, _) => "Off until you trust this folder",
        ({ Runs: false }, _) => "Off",
        ({ IsSigningIn: true }, _) => "Finish signing in in your browser",
        ({ IsBusy: true }, _) => "Connecting…",
        (_, null) => "Not checked yet",
        (_, { State: McpServerState.Connected, Tools.Count: var n }) => $"Works, {n} {(n == 1 ? "tool" : "tools")}{(Entry.Config.Exposure == McpExposure.Hidden ? ", hidden from the agent" : "")}",
        (_, { State: McpServerState.NeedsAuth }) => Entry.Config is McpHttpServerConfig { AuthProvider: { } p } ? $"Connect {p} under Providers first" : "Needs you to sign in",
        (_, { Error: { } e }) => $"Does not work: {ToolText.OneLine(e.Split('\n')[0])}",
        _ => "Does not work",
    };

    public bool IsEnabled
    {
        get => Entry.Config.Enabled;
        set { if (value != IsEnabled) _page.Change(this, _ => new(Enabled: value)); }
    }

    public Choice? Exposure
    {
        get => McpViewModel.ExposureChoices.First(c => c.Value == Entry.Config.Exposure.ToName());
        set { if (value is not null && McpExposures.TryParse(value.Value, out var e) && e != Entry.Config.Exposure) _page.Change(this, _ => new(Exposure: e)); }
    }

    public string ExposureNote => Entry.Config.Exposure switch
    {
        McpExposure.Deferred => "The agent looks them up when it needs them.",
        McpExposure.Direct => "Every request lists them, which takes room in the context.",
        McpExposure.Hidden => "The agent does not see them.",
        _ => "The agent calls them from scripts. They take almost no room in the context.",
    };

    public void Allow(string tool, bool on) => _page.Change(this, config =>
    {
        var own = config.ToolExposure.Where(t => t.Key != tool).ToList();
        if (!on) own.Add(new(tool, McpExposure.Hidden));
        else if ((config with { ToolExposure = own }).ExposureOf(tool) == McpExposure.Hidden)
            // A pattern or the server hides it as well, so it needs a line that says otherwise.
            own.Add(new(tool, config.Exposure == McpExposure.Hidden ? McpExposure.Codemode : config.Exposure));
        return new(ToolExposure: own);
    });

    /// <summary>Takes over what the file says now. Returns whether the server has to be tried again.</summary>
    internal bool Take(McpServerEntry entry, bool trusted)
    {
        var ran = Runs;
        // What only decides who may use the tools does not change how the server runs.
        var same = Core(entry) == Core(Entry);
        (Entry, IsTrusted) = (entry, trusted);
        Refresh();
        if (!same || !Runs) { _run?.Cancel(); Show(null); }
        return Runs && (!same || !ran || Check is null && !IsBusy);

        static string Core(McpServerEntry e)
        {
            var raw = (JsonObject)e.Config.Raw.DeepClone();
            foreach (var key in new[] { "enabled", "exposure", "toolExposure", "description" }) raw.Remove(key);
            return e.Name + raw.ToJsonString();
        }
    }

    internal void Refresh()
    {
        OnPropertyChanged(string.Empty);
        foreach (var t in Tools) t.Refresh();
    }

    private void Show(McpCheck? check)
    {
        if (check is null || !check.Tools.Select(t => t.Name).SequenceEqual(Tools.Select(t => t.Name)))
        {
            Tools.Clear();
            foreach (var t in check?.Tools ?? []) Tools.Add(new(this, t));
        }
        Check = check;
    }

    [RelayCommand] private void Toggle() => IsOpen = !IsOpen;
    [RelayCommand] public Task CheckNowAsync() => Runs ? RunAsync(ct => _page.Servers.CheckAsync(Entry, _page.Cwd(this), ct), false) : Task.CompletedTask;
    [RelayCommand] private Task SignInAsync() => RunAsync(async ct =>
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(10));
        return await _page.Servers.SignInAsync(Entry, _page.Cwd(this), url => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (IsSigningIn) { SignInUrl = url.AbsoluteUri; _page.OpenUrl(SignInUrl); } }), limit.Token);
    }, true);
    [RelayCommand] private void OpenSignIn() { if (SignInUrl is { } url) _page.OpenUrl(url); }
    [RelayCommand] public void Cancel() => _run?.Cancel();

    [RelayCommand]
    private async Task SignOutAsync()
    {
        try { await Task.Run(() => _page.Servers.SignOutAsync(Entry)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { _page.Fail($"Signing out of {Name} did not work", e); return; }
        await CheckNowAsync();
    }

    /// <summary>A newer run, or a change of the server, takes the place of one that is under way.</summary>
    private async Task RunAsync(Func<CancellationToken, Task<McpCheck>> run, bool signIn)
    {
        _run?.Cancel();
        using var mine = _run = new();
        var before = Check;
        (IsBusy, IsSigningIn, SignInUrl) = (true, signIn, null);
        _page.Rearrange();
        try
        {
            var check = await run(mine.Token);
            if (_run == mine) Show(check);
        }
        catch (OperationCanceledException) { if (_run == mine && Runs) Show(signIn ? before : null); }
        catch (Exception e)
        {
            _page.Log(e, $"{(signIn ? "Signing in to" : "Checking")} the MCP server {Name}");
            if (_run == mine) Show(new(McpServerState.Failed, [], e.Message));
        }
        finally { if (_run == mine) { (_run, IsBusy, IsSigningIn, SignInUrl) = (null, false, false, null); _page.Rearrange(); } }
    }
}

/// <summary>The servers of one file.</summary>
public sealed partial class McpGroup(string? folder, string path) : ObservableObject
{
    public string? Folder => folder;
    public string Path => path;
    public string Title => folder is null ? "In all folders" : $"Only in {System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(folder))}";
    public ObservableCollection<McpServerRow> Rows { get; } = [];
    [ObservableProperty] public partial string? Errors { get; set; }
    [ObservableProperty] public partial bool IsUntrusted { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; set; }
}

public enum McpKind { Program, Web, Paste }

/// <summary>Where a new server goes. Null means all folders.</summary>
public sealed record McpPlace(string Label, string? Folder) { public override string ToString() => Label; }

/// <summary>The form that adds or changes a server.</summary>
public sealed partial class McpForm : ObservableObject
{
    private readonly McpViewModel _page;
    private readonly McpServerRow? _row;
    /// <summary>Texts as the form showed them first. What the user leaves alone stays in the file as it is, also when a text cannot show all of it.</summary>
    private readonly (string Command, string Env, string Headers) _shown;

    public McpForm(McpViewModel page, IReadOnlyList<McpPlace> places, McpServerRow? row = null)
    {
        (_page, _row, Places) = (page, row, places);
        Place = places[0];
        if (row is null) return;
        Name = row.Name;
        Description = row.Entry.Config.Description ?? "";
        if (row.Entry.Config is McpStdioServerConfig program)
            (Command, Env, Directory) = (McpInput.Join(program.Args.Prepend(program.Command)), string.Join('\n', program.Env.Select(e => $"{e.Key}={e.Value}")), program.Cwd ?? "");
        else if (row.Entry.Config is McpHttpServerConfig http)
            (Kind, Url, Headers) = (McpKind.Web, http.Url.OriginalString, string.Join('\n', http.Headers.Select(h => $"{h.Key}: {h.Value}")));
        _shown = (Command, Env, Headers);
    }

    public McpServerRow? Row => _row;
    public bool IsNew => _row is null;
    public string Title => _row is null ? "Add an MCP server" : $"Edit {_row.Name}";
    public string SaveLabel => (_row, Kind) switch { (null, McpKind.Paste) => "Add servers", (null, _) => "Add server", _ => "Save" };
    public IReadOnlyList<McpPlace> Places { get; }
    [ObservableProperty] public partial McpPlace? Place { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsProgram), nameof(IsWeb), nameof(IsPaste), nameof(SaveLabel), nameof(NameHint))] public partial McpKind Kind { get; set; }
    public bool IsProgram => Kind == McpKind.Program;
    public bool IsWeb => Kind == McpKind.Web;
    public bool IsPaste => Kind == McpKind.Paste;
    public string NameHint => IsPaste ? "Only needed for a single server without a name in the text." : "Letters, digits, - and _. The agent sees it in the names of the tools.";
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Command { get; set; } = "";
    [ObservableProperty] public partial string Directory { get; set; } = "";
    [ObservableProperty] public partial string Env { get; set; } = "";
    [ObservableProperty] public partial string Url { get; set; } = "";
    [ObservableProperty] public partial string Headers { get; set; } = "";
    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial string Json { get; set; } = "";
    [ObservableProperty] public partial string? Error { get; private set; }

    [RelayCommand] private void Use(McpKind kind) => (Kind, Error) = (kind, null);
    [RelayCommand] private void Cancel() => _page.Close(this);

    [RelayCommand]
    private async Task SaveAsync()
    {
        Error = null;
        try
        {
            IReadOnlyList<KeyValuePair<string, JsonObject>> servers = IsPaste ? McpInput.Servers(Json, Name.Trim()) : [new(Name.Trim(), Entry())];
            if (servers.Any(s => s.Key.Length == 0)) throw new McpConfigException("Give this server a name.");
            var folder = Place?.Folder;
            await Task.Run(() => { if (_row is null) _page.Servers.Add(folder, servers); else _page.Servers.Replace(_row.Entry, folder, servers[0].Key, servers[0].Value); });
            await _page.SavedAsync(this, folder, [.. servers.Select(s => s.Key)]);
        }
        catch (Exception e) when (e is McpConfigException or IOException or UnauthorizedAccessException or JsonException)
        {
            if (e is not McpConfigException) _page.Log(e, "Saving an MCP server");
            Error = char.ToUpperInvariant(e.Message[0]) + e.Message[1..];
        }
    }

    /// <summary>The entry for the file. Settings that the form does not have, such as an OAuth client, stay.</summary>
    private JsonObject Entry()
    {
        var entry = _row is null ? [] : (JsonObject)_row.Entry.Config.Raw.DeepClone();
        var switched = _row is not null && IsProgram != _row.Entry.Config is McpStdioServerConfig;
        foreach (var key in IsProgram ? ["url", "headers", "oauth", "auth"] : new[] { "command", "args", "env", "cwd" }) entry.Remove(key);
        if (switched) entry.Remove("type");
        if (IsProgram)
        {
            if (_row is null || switched || Command != _shown.Command)
            {
                var parts = McpInput.Split(Command);
                if (parts.Count == 0) throw new McpConfigException("Enter the command that starts the server.");
                entry["command"] = parts[0];
                Set("args", parts.Count > 1 ? new JsonArray([.. parts.Skip(1).Select(p => (JsonNode)p)]) : null);
            }
            if (Env != _shown.Env) Set("env", McpInput.Pairs(Env, '=') is { Count: > 0 } env ? env : null);
            Set("cwd", Text(Directory));
        }
        else
        {
            if (Url.Trim().Length == 0) throw new McpConfigException("Enter the address of the server.");
            entry["url"] = Url.Trim();
            if (Headers != _shown.Headers) Set("headers", McpInput.Pairs(Headers, ':', '=') is { Count: > 0 } headers ? headers : null);
        }
        Set("description", Text(Description));
        return entry;

        void Set(string key, JsonNode? value) { if (value is null) entry.Remove(key); else entry[key] = value; }
        static JsonNode? Text(string text) => text.Trim() is { Length: > 0 } t ? JsonValue.Create(t) : null;
    }
}

/// <summary>Settings > MCP servers: the servers of the user and of the folders in the sidebar.</summary>
public sealed partial class McpViewModel(IHarness harness) : ObservableObject
{
    public static IReadOnlyList<Choice> ExposureChoices { get; } = [new("In scripts", "codemode"), new("When it looks for them", "deferred"), new("Always", "direct"), new("Never", "hidden")];

    public McpServers Servers => harness.Mcp;
    public ObservableCollection<McpGroup> Groups { get; } = [];
    [ObservableProperty] public partial McpForm? Form { get; private set; }
    public Func<string, string, Task<bool>> Confirm { get; set; } = (_, _) => Task.FromResult(true);
    /// <summary>The folders that the sidebar knows.</summary>
    public Func<IReadOnlyList<string>> Folders { get; set; } = () => [];
    /// <summary>The folder of the open session, where a server for all folders is tried.</summary>
    public Func<string?> CurrentFolder { get; set; } = () => null;
    public Func<bool> HasOpenSessions { get; set; } = () => false;
    public event Action<string>? UrlRequested;
    /// <summary>Something the user asked for did not work.</summary>
    public event Action<string>? Failed;
    /// <summary>Rows or buttons came or went, and with them maybe the one that had the keyboard.</summary>
    public event Action? Rearranged;
    internal void Rearrange() => Rearranged?.Invoke();

    internal void OpenUrl(string url) => UrlRequested?.Invoke(url);
    internal void Log(Exception e, string doing) => harness.Log.Write(LogKind.Notice, e, doing);
    internal void Fail(string text, Exception e) { Log(e, text); Failed?.Invoke($"{text}: {e.Message}"); }
    internal string Cwd(McpServerRow row) =>
        Groups.FirstOrDefault(g => g.Rows.Contains(row))?.Folder ?? (CurrentFolder() is { } now && Directory.Exists(now) ? now : AppPaths.Home);

    // ---- The extension as a whole ----

    private ResourceEntry? _extension;
    private bool _on = true;
    public bool IsOn
    {
        get => _on;
        set
        {
            if (value == _on || _extension is null) return;
            try { _extension.SetEnabled(value); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Fail("The settings could not be saved", e); OnPropertyChanged(); return; }
            _on = value;
            OnPropertyChanged();
            foreach (var row in Groups.SelectMany(g => g.Rows)) { if (!value) row.Cancel(); row.Refresh(); }
            Compare();
            if (value) _ = CheckAsync(false);
        }
    }

    // ---- What open sessions use ----

    private string? _loaded;
    [ObservableProperty] public partial bool NeedsReload { get; private set; }
    /// <summary>Everything that a session reads from the files.</summary>
    private string State() => _on + string.Concat(Groups.SelectMany(g => g.Rows.Select(r => $"\n{g.Path}\n{r.Name}\n{r.Entry.Config.Raw.ToJsonString()}")));
    private void Compare() => NeedsReload = _loaded is not null && HasOpenSessions() && _loaded != State();
    /// <summary>Open sessions load everything again now.</summary>
    public void Remember() { if (_loaded is not null) _loaded = State(); NeedsReload = false; }

    // ---- List ----

    /// <summary>Reads the files and tries the servers that are new or changed.</summary>
    public async Task LoadAsync()
    {
        try
        {
            _extension = (await Task.Run(harness.ListResourcesAsync)).FirstOrDefault(r => r is { Kind: "extensions", Name: "mcp" });
            _on = _extension?.Enabled ?? true;
            OnPropertyChanged(nameof(IsOn));
        }
        catch (Exception e) { Fail("The extensions could not be read", e); }
        await ReadAsync();
        if (_loaded is null) Remember(State());
        Compare();
        await CheckAsync(false);
    }

    private void Remember(string state) => _loaded = state;
    private readonly HashSet<McpServerRow> _changed = [];
    private readonly SemaphoreSlim _changing = new(1, 1);
    private int _reading;

    private async Task ReadAsync()
    {
        var (folders, reading) = (Folders(), ++_reading);
        List<McpFile> files;
        try { files = await Task.Run(() => folders.Where(Servers.HasFile).Order().Prepend(null).Select(Servers.Load).ToList()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { Fail("The list of MCP servers could not be read", e); return; }
        // A later read knows more.
        if (reading != _reading) return;
        var rearranged = false;
        foreach (var gone in Groups.Where(g => files.All(f => f.Path != g.Path)).ToList()) { Groups.Remove(gone); rearranged = true; }
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (Groups.FirstOrDefault(g => g.Path == file.Path) is not { } group) Groups.Insert(i, group = new(file.Folder, file.Path));
            var rows = file.Servers.Select(s => (Row: group.Rows.FirstOrDefault(r => r.Name == s.Name), Entry: s)).Select(s =>
            {
                if (s.Row is null) { var added = new McpServerRow(this, s.Entry, file.Trusted); _changed.Add(added); return added; }
                if (s.Row.Take(s.Entry, file.Trusted)) _changed.Add(s.Row);
                return s.Row;
            }).ToList();
            if (!group.Rows.SequenceEqual(rows))
            {
                foreach (var row in group.Rows.Except(rows)) row.Cancel();
                // Rows that stay keep their place on the screen and the keyboard.
                foreach (var row in group.Rows.Except(rows).ToList()) group.Rows.Remove(row);
                for (var r = 0; r < rows.Count; r++)
                    if (group.Rows.IndexOf(rows[r]) is var at && at < 0) group.Rows.Insert(r, rows[r]);
                    else if (at != r) group.Rows.Move(at, r);
                rearranged = true;
            }
            group.Errors = file.Errors.Count > 0 ? string.Join('\n', file.Errors) : null;
            group.IsUntrusted = !file.Trusted;
            group.IsEmpty = file.Folder is null && rows.Count == 0 && file.Errors.Count == 0;
        }
        if (rearranged) Rearrange();
    }

    private Task CheckAsync(bool all)
    {
        var rows = Groups.SelectMany(g => g.Rows).Where(r => all || _changed.Contains(r) || r is { Check: null, IsBusy: false }).ToList();
        _changed.Clear();
        return Task.WhenAll(rows.Select(r => r.CheckNowAsync()));
    }

    [RelayCommand]
    private async Task CheckAllAsync()
    {
        await ReadAsync();
        Compare();
        await CheckAsync(true);
    }

    /// <summary>Saves a change to the file and shows what the file says then.</summary>
    /// <param name="patch">Gets the settings as they are when its turn comes, because switches can be pressed faster than files are written.</param>
    internal async void Change(McpServerRow row, Func<McpServerConfig, McpServerPatch> patch)
    {
        await _changing.WaitAsync();
        try
        {
            await Task.Run(() => Servers.Update(row.Entry, patch(row.Entry.Config)));
            await ReadAsync();
        }
        catch (Exception e) when (e is McpConfigException or IOException or UnauthorizedAccessException or JsonException) { Fail($"{row.Name} could not be changed", e); row.Refresh(); return; }
        finally { _changing.Release(); }
        Compare();
        await CheckAsync(false);
    }

    [RelayCommand]
    private async Task Remove(McpServerRow row)
    {
        var (title, text) = row.IsOverride
            ? ($"Reset {row.Name} in this folder?", "The folder's own settings for this server are deleted. The server itself stays, with the settings it has for all folders.")
            : ($"Remove {row.Name}?", row.CanSignOut ? "The agent loses its tools, and your sign-in is deleted. The program or service itself stays as it is." : "The agent loses its tools. The program or service itself stays as it is.");
        if (!await Confirm(title, text)) return;
        try
        {
            await Task.Run(async () =>
            {
                Servers.Remove(row.Entry);
                if (!row.IsOverride) await Servers.SignOutAsync(row.Entry);
            });
        }
        catch (Exception e) when (e is McpConfigException or IOException or UnauthorizedAccessException or JsonException) { Fail($"{row.Name} could not be removed", e); }
        await ReadAsync();
        Compare();
        await CheckAsync(false);
    }

    // ---- Form ----

    [RelayCommand]
    private void Add()
    {
        var folders = Folders();
        // Two folders can have the same name.
        string Label(string f) => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(f)) is { Length: > 0 } n && folders.Count(o => o.EndsWith(System.IO.Path.DirectorySeparatorChar + n, StringComparison.Ordinal)) == 1 ? n : f;
        Form = new(this, [new("All folders", null), .. folders.Select(f => new McpPlace($"Only {Label(f)}", f))]);
    }

    [RelayCommand]
    private void Edit(McpServerRow row)
    {
        var group = Groups.First(g => g.Rows.Contains(row));
        Form = new(this, [new(group.Folder is null ? "All folders" : group.Title, group.Folder)], row);
    }

    internal void Close(McpForm form) { if (Form == form) Form = null; }

    internal async Task SavedAsync(McpForm form, string? folder, IReadOnlyList<string> names)
    {
        // Under another name or address, the saved sign-in is of no use any more.
        if (form.Row is { Entry.Config: McpHttpServerConfig before } old && !(names[0] == old.Name && form.IsWeb && form.Url.Trim() == before.Url.OriginalString))
            try { await Task.Run(() => Servers.SignOutAsync(old.Entry)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { Log(e, $"Deleting the sign-in of {old.Name}"); }
        await ReadAsync();
        // The result of the first try is what one wants to see next.
        foreach (var row in Groups.FirstOrDefault(g => g.Folder == folder)?.Rows.Where(r => names.Contains(r.Name)) ?? []) row.IsOpen = true;
        Close(form);
        Compare();
        _ = CheckAsync(false);
    }
}
