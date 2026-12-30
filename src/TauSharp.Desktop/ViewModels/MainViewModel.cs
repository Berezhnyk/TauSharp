using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Remote;

namespace TauSharp.Desktop.ViewModels;

public sealed record PaletteItem(string Title, string? Detail, string Icon, string Group, Func<Task> Run);

/// <summary>The window: the sidebar, what is open, and the palette.</summary>
public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IHarness _harness;
    private readonly DispatcherTimer _projects = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Dictionary<string, SessionViewModel> _coordinators = [];
    private readonly Dictionary<SessionViewModel, ProjectViewModel> _sides = [];
    private readonly List<SessionViewModel> _open = [];
    private bool _reloading, _reloadAgain;

    public MainViewModel(IHarness harness, DesktopState state)
    {
        (_harness, State) = (harness, state);
        Conversations = new(harness.Conversations.FilesDirectory);
        Settings = new(harness, state);
        Settings.Updates.Interruption = Interruption;
        Settings.UrlRequested += u => UrlRequested?.Invoke(u);
        Settings.ProvidersChanged += OnProvidersChanged;
        Settings.HasOpenSessions = () => _open.Count > 0;
        Settings.Mcp.UrlRequested += u => UrlRequested?.Invoke(u);
        Settings.Mcp.Failed += text => Problem = text;
        Settings.Mcp.Confirm = (title, text) => Confirm?.Invoke(title, text) ?? Task.FromResult(true);
        Settings.Packages.UrlRequested += u => UrlRequested?.Invoke(u);
        Settings.Packages.Failed += text => Problem = text;
        Settings.Packages.Confirm = (title, text) => Confirm?.Invoke(title, text) ?? Task.FromResult(true);
        Settings.Mcp.Folders = () => [.. Folders.Select(f => f.Path)];
        Settings.Mcp.CurrentFolder = () => Session?.Cwd;
        Settings.ModelPickRequested += PickDefaultModel;
        Settings.VisionModelPickRequested += PickVisionModel;
        Settings.DefaultModelChanged += OnDefaultModelChanged;
        Settings.ReloadRequested += () => { foreach (var s in _open.Where(s => !s.IsRunning)) _ = s.RunAsync(() => s.Conversation?.ReloadAsync() ?? Task.CompletedTask); };
        Settings.HideStepsChanged += () => { foreach (var s in _open) s.HideSteps = state.HideSteps; };
        Phones = new(this, harness);
        Settings.Phone = new(Phones);
        PanelOpen = state.PanelOpen;
        _projects.Tick += (_, _) => RefreshProjects();
        _projects.Start();
        RefreshProjects();
        HasProvider = harness.Models.Available.Count > 0;
    }

    public DesktopState State { get; }
    internal EventLog Log => _harness.Log;
    public SettingsViewModel Settings { get; }
    public PhoneBridge Phones { get; }
    public ObservableCollection<FolderGroup> Folders { get; } = [];
    /// <summary>Sessions that were started without a folder.</summary>
    public FolderGroup Conversations { get; }
    /// <summary>All sessions in the sidebar.</summary>
    public IEnumerable<SessionRow> AllRows => Conversations.All.Concat(Folders.SelectMany(f => f.All)).Concat(Archived.All);
    public ObservableCollection<ProjectRow> Projects { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSession), nameof(IsStart), nameof(WindowTitle))] public partial SessionViewModel? Session { get; private set; }
    [ObservableProperty] public partial ProjectViewModel? Project { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSession), nameof(IsStart))] public partial bool IsSettings { get; set; }
    [ObservableProperty] public partial bool SidebarOpen { get; set; } = true;
    [ObservableProperty] public partial bool PanelOpen { get; set; }
    [ObservableProperty] public partial bool HasProvider { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; set; } = true;
    [ObservableProperty] public partial string? Problem { get; set; }
    /// <summary>The files that are open over the conversation.</summary>
    [ObservableProperty] public partial FileViewerViewModel? Viewer { get; private set; }
    [RelayCommand]
    private void OpenFile(ResultFile file)
    {
        var index = file.Siblings.ToList().IndexOf(file);
        Viewer = index < 0 ? new([file], 0) : new(file.Siblings, index);
    }
    /// <summary>Opens the target of a link in an answer, such as "docs/plan.md#goals" or "src/App.cs:12".</summary>
    [RelayCommand]
    private void OpenLink(string target)
    {
        var path = ResultFiles.PathOf(target);
        if (Session is { } s && ResultFiles.Find(path, s.Cwd) is { } found) OpenFile(new(found)); else Problem = $"There is no file {path}.";
    }
    [RelayCommand] private void CloseViewer() => Viewer = null;
    public bool HasSession => Session is not null && !IsSettings;
    public bool IsStart => Session is null && !IsSettings;
    public string WindowTitle => Session is { } s ? $"{s.Title} · TauSharp" : "TauSharp";
    public event Action<string>? UrlRequested;
    public void OpenUrl(string url) => UrlRequested?.Invoke(url);
    public event Action? PickFolderRequested;
    public event Action? QuitRequested;
    /// <summary>A session finished or asks something while the window is not in front.</summary>
    public event Action<SessionViewModel, string>? AttentionRequested;
    public Func<string, string, Task<bool>>? Confirm { get; set; }

    // ---- Widths of the sidebar and the side panel ----

    /// <summary>Below this width the sidebar and the side panel would squeeze the conversation, so only one of them stays open.</summary>
    private const double BothFit = 1080;
    private const double SidebarMin = 200, PanelMin = 280, ConversationMin = 400;
    private double _windowWidth = 1280;

    [ObservableProperty] public partial double SidebarWidth { get; private set; } = 272;
    [ObservableProperty] public partial double PanelWidth { get; private set; } = 348;

    public void FitTo(double windowWidth)
    {
        _windowWidth = windowWidth;
        IsNarrow = windowWidth < BothFit;
        Fit();
    }

    /// <summary>Shows the widths the user chose as far as the window has room for them. A small window does not change the choice.</summary>
    private void Fit()
    {
        SidebarWidth = Limit(State.SidebarWidth ?? 272, SidebarMin, PanelOpen ? PanelMin : 0);
        // A wide screen has room to spare beside the conversation, and thread texts read better with more of it.
        PanelWidth = Limit(State.PanelWidth ?? Math.Clamp(_windowWidth * 0.2, 348, 520), PanelMin, SidebarOpen ? SidebarWidth : 0);
    }

    private double Limit(double width, double min, double other) => Math.Clamp(width, min, Math.Max(min, _windowWidth - ConversationMin - other));

    /// <summary>Sets the width that the user drags to. The other side keeps its width, and null goes back to the automatic one.</summary>
    public void ResizeSidebar(double? width)
    {
        State.SidebarWidth = width is { } w ? Limit(w, SidebarMin, PanelOpen ? PanelWidth : 0) : null;
        Fit();
    }

    public void ResizePanel(double? width)
    {
        State.PanelWidth = width is { } w ? Limit(w, PanelMin, SidebarOpen ? SidebarWidth : 0) : null;
        Fit();
    }

    /// <summary>The window has room for the sidebar or the side panel, but not for both.</summary>
    [ObservableProperty] public partial bool IsNarrow { get; set; }
    partial void OnIsNarrowChanged(bool value) { if (value && SidebarOpen && PanelOpen) Yield(() => PanelOpen = false); else if (!value) Yield(() => PanelOpen = State.PanelOpen); }
    partial void OnSidebarOpenChanged(bool value) { if (value && IsNarrow) Yield(() => PanelOpen = false); Fit(); }
    private bool _yielding;
    /// <summary>Changes the panel because of the window size, which is not a choice of the user to remember.</summary>
    private void Yield(Action change) { _yielding = true; try { change(); } finally { _yielding = false; } }

    partial void OnPanelOpenChanged(bool value)
    {
        Fit();
        if (_yielding) return;
        if (value && IsNarrow) SidebarOpen = false;
        State.PanelOpen = value;
        State.Save();
    }

    /// <summary>What the window needs once it is open.</summary>
    public Task StartAsync() => Task.WhenAll(Phones.StartAsync(), LoadAsync(), Settings.LoadProvidersAsync(), Settings.Updates.StartAsync());

    /// <summary>What closing the app now would stop or lose.</summary>
    private string? Interruption()
    {
        var working = _open.Count(s => s.IsRunning && !_sides.ContainsKey(s)) + Projects.Count(p => p.IsWorking || _coordinators.GetValueOrDefault(p.Id)?.IsRunning == true);
        if (working > 0) return working == 1 ? "An agent is still working." : $"{working} agents are still working.";
        return _open.Any(s => s.Draft.Trim().Length > 0) ? "A message is not sent yet." : null;
    }

    // ---- Sidebar ----

    /// <summary>Ends when the list shows what is saved now.</summary>
    public Task LoadAsync()
    {
        // Several updates can ask at once; one more read afterwards covers them all.
        if (!_reloading) return _load = ReadAsync();
        _reloadAgain = true;
        return _load;
    }

    private Task _load = Task.CompletedTask;

    private async Task ReadAsync()
    {
        _reloading = true;
        try
        {
            do
            {
                _reloadAgain = false;
                Arrange(await Task.Run(() => _harness.ListSessions()));
            } while (_reloadAgain);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _harness.Log.Write(LogKind.Notice, e, "Reading the saved sessions"); Problem = $"The saved sessions could not be read: {e.Message}"; }
        finally { _reloading = false; IsLoading = false; }
    }

    /// <summary>What was read last.</summary>
    private IReadOnlyList<SavedSession> _saved = [];

    private void Arrange(IReadOnlyList<SavedSession> saved)
    {
        _saved = saved;
        var rows = AllRows.ToList();
        var coordinators = State.Coordinators.Values.ToHashSet();
        var folders = saved.Select(s => s.Cwd).Concat(_open.Select(s => s.Cwd)).Concat(State.Folders).Append(Conversations.Path).Distinct().ToList();
        var next = new List<(FolderGroup Group, DateTimeOffset Latest)>();
        SessionRow RowFor(SavedSession s, bool archived)
        {
            var open = _open.FirstOrDefault(o => o.File == s.File);
            var row = rows.FirstOrDefault(r => open is not null && r.Open == open || r.Saved?.File == s.File) ?? new SessionRow { Cwd = s.Cwd };
            row.Saved = s;
            if (open is not null && row.Open != open) { row.Open = open; Track(row); }
            row.Title = ToolText.OneLine(open?.Title ?? s.Title);
            row.When = ProjectViewModel.When(s.UpdatedAt);
            row.IsArchived = archived;
            if (open is not null) open.IsArchived = archived;
            return row;
        }
        var archived = saved.Where(s => IsArchived(s) && !coordinators.Contains(s.File)).OrderByDescending(s => State.Archived[s.File]).ToList();
        foreach (var folder in folders)
        {
            var outside = folder == Conversations.Path;
            var group = outside ? Conversations : Folders.FirstOrDefault(f => f.Path == folder) ?? new FolderGroup(folder);
            var all = new List<SessionRow>();
            foreach (var s in _open.Where(o => o.Cwd == folder && !_coordinators.ContainsValue(o) && !saved.Any(x => x.File == o.File)).Reverse())
                all.Add(rows.FirstOrDefault(r => r.Open == s) ?? Track(new SessionRow { Cwd = folder, Title = s.Title, When = "", Open = s }));
            all.AddRange(saved.Where(s => s.Cwd == folder && !coordinators.Contains(s.File) && !archived.Contains(s)).Select(s => RowFor(s, false)));
            // A folder whose sessions are gone stays only while the user has it open or picked it.
            if (all.Count == 0 && !outside && !State.Folders.Contains(folder)) continue;
            group.Show(all, State.SessionOrder.GetValueOrDefault(folder));
            if (outside) continue;
            next.Add((group, all.Any(r => r.Saved is null) ? DateTimeOffset.MaxValue : all.Max(r => r.Saved?.UpdatedAt) ?? DateTimeOffset.MinValue));
        }
        var sorted = next.OrderByDescending(n => n.Latest).Select(n => n.Group).ToList();
        if (!Folders.SequenceEqual(sorted)) { Folders.Clear(); foreach (var f in sorted) Folders.Add(f); }
        Archived.Show(archived.Select(s => RowFor(s, true)), null);
        MarkSelected();
    }

    private SessionRow Track(SessionRow row)
    {
        if (row.Open is not { } s) return row;
        void Update()
        {
            row.Title = ToolText.OneLine(s.Title);
            row.IsRunning = s.IsRunning;
            row.NeedsYou = s.NeedsYou;
        }
        s.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(s.Title) or nameof(s.IsRunning) or nameof(s.NeedsYou)) Update(); if (e.PropertyName == nameof(s.Title) && s == Session) OnPropertyChanged(nameof(WindowTitle)); };
        Update();
        return row;
    }

    private void MarkSelected()
    {
        foreach (var r in AllRows) { r.IsSelected = r.Open is not null && r.Open == Session && !IsSettings; if (r.IsSelected) r.IsUnread = false; }
        foreach (var p in Projects) p.IsSelected = Session is not null && _coordinators.GetValueOrDefault(p.Id) == Session && !IsSettings;
    }
    partial void OnIsSettingsChanged(bool value) => MarkSelected();

    private void RefreshProjects()
    {
        try
        {
            var all = _harness.Projects.List().Where(p => !_deleting.Contains(p.Id) && !p.Project.Archived).ToList();
            foreach (var gone in Projects.Where(r => all.All(p => p.Id != r.Id)).ToList()) Projects.Remove(gone);
            foreach (var p in all)
            {
                if (Projects.FirstOrDefault(r => r.Id == p.Id) is not { } row) Projects.Add(row = new() { Id = p.Id });
                var threads = p.ListThreads();
                var coordinator = _coordinators.GetValueOrDefault(p.Id);
                coordinator?.ShowAsProject(p.Project.Name, string.Join(", ", p.Project.Directories));
                (row.Name, row.Waiting, row.NeedsYou) = (p.Project.Name, threads.Count(t => t.State == TauSharp.Projects.ThreadState.WaitingOnYou), coordinator?.NeedsYou == true);
                row.Folder = string.Join(", ", p.Project.Directories);
                row.IsWorking = coordinator?.IsRunning == true || threads.Any(t => t.State == TauSharp.Projects.ThreadState.Working);
                if (coordinator is null && HasProvider && !p.Project.Paused && p.ReadEvents().Select(e => e.Event).LastOrDefault(e => e.Type == TauSharp.Projects.EventTypes.FromOutside) is { } mail && IsWaiting(p.Id, mail.At)) _ = OpenProjectAsync(row, false);
            }
            ArrangeProjects();
            if (!HasProvider) return;
            foreach (var c in _harness.Conversations.List())
                if (_harness.Conversations.ReadMail(c.Id) is [.., var last] && IsWaiting(c.Id, last.Mail.At) && AllRows.FirstOrDefault(r => r.Saved?.File == c.SessionFile) is { Open: null } closed) _ = OpenAsync(closed, false);
        }
        catch (Exception e) when (e is IOException or TauSharp.Projects.ProjectException or System.Text.Json.JsonException) { /* Being written; the next tick reads again. */ }
    }

    private readonly HashSet<(string Id, DateTimeOffset At)> _woken = [];

    /// <summary>
    /// Whether a message found nobody to take it. A conversation that is open in another program takes its messages
    /// at once, so one that lies for a while means that it is closed. Each message opens it at most once.
    /// </summary>
    private bool IsWaiting(string id, DateTimeOffset at) => DateTimeOffset.UtcNow - at > TimeSpan.FromSeconds(4) && _woken.Add((id, at));

    // ---- Opening ----

    private SessionViewModel Add(string cwd, string? file, string title, string? project = null, string? projectFolder = null)
    {
        var s = new SessionViewModel(_harness, cwd, file, title) { AppCommand = RunCommand, AppCommands = [.. Commands.Select(c => (c.Name, c.Description))], HideSteps = State.HideSteps };
        if (project is not null) s.ShowAsProject(project, projectFolder);
        s.UrlRequested += u => UrlRequested?.Invoke(u);
        s.Saved += () => _ = LoadAsync();
        s.Settled += x =>
        {
            if (x != Session) foreach (var r in AllRows.Where(r => r.Open == x)) r.IsUnread = true;
            AttentionRequested?.Invoke(x, "is done");
        };
        s.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(s.NeedsYou) && s.NeedsYou) AttentionRequested?.Invoke(s, "has a question for you"); };
        _open.Add(s);
        return s;
    }

    private void Show(SessionViewModel s)
    {
        Session = s;
        IsSettings = false;
        Project = _sides.GetValueOrDefault(s);
        MarkSelected();
    }

    /// <param name="show">False starts it in the background, for a phone.</param>
    /// <returns>The session, which may still be opening when <paramref name="show"/> is false.</returns>
    public async Task<SessionViewModel> NewSessionAsync(string cwd, bool show = true)
    {
        if (cwd == Conversations.Path) Directory.CreateDirectory(cwd);
        else State.Remember(cwd);
        // One empty session per folder is enough.
        var s = _open.FirstOrDefault(o => o.Cwd == cwd && o is { IsNew: true, IsTaken: false } && !_sides.ContainsKey(o)) ?? Add(cwd, null, cwd == Conversations.Path ? "New conversation" : "New session");
        if (show) Show(s);
        _ = LoadAsync();
        var opening = s.OpenAsync();
        if (show) await opening;
        return s;
    }

    // ---- For a phone, which looks at sessions without changing what is in front here ----

    internal SessionViewModel OpenInBackground(SessionRow row) { _ = OpenAsync(row, false); return row.Open!; }

    internal SessionViewModel? OpenInBackground(ProjectRow row) { _ = OpenProjectAsync(row, false); return _coordinators.GetValueOrDefault(row.Id); }

    internal bool IsOpen(SessionViewModel s) => _open.Contains(s);
    internal ProjectViewModel? ProjectOf(SessionViewModel s) => _sides.GetValueOrDefault(s);
    internal SidebarRow? RowOf(SessionViewModel s) => _coordinators.FirstOrDefault(c => c.Value == s).Key is { } id ? Projects.FirstOrDefault(p => p.Id == id) : AllRows.FirstOrDefault(r => r.Open == s);

    [RelayCommand]
    private Task New(string? cwd)
    {
        cwd ??= CurrentFolder;
        if (cwd is null || !Directory.Exists(cwd)) { PickFolderRequested?.Invoke(); return Task.CompletedTask; }
        return NewSessionAsync(cwd);
    }

    /// <summary>The folder that new sessions and projects start in.</summary>
    private string? CurrentFolder => Session is { IsConversation: false } s ? s.Cwd : Folders.FirstOrDefault()?.Path;

    [RelayCommand] private Task NewConversation() => NewSessionAsync(Conversations.Path);

    [RelayCommand] private void PickFolder() => PickFolderRequested?.Invoke();

    [RelayCommand]
    private Task Open(SessionRow row) => OpenAsync(row, true);

    /// <param name="show">False opens it in the background, to take a message.</param>
    private async Task OpenAsync(SessionRow row, bool show)
    {
        if (row.Open is null)
        {
            row.Open = Add(row.Cwd, row.Saved!.File, row.Title);
            // The next look at the saved sessions would say so too late: until then, the way back is missing.
            row.Open.IsArchived = row.IsArchived;
            Track(row);
        }
        if (show) Show(row.Open);
        await row.Open.OpenAsync();
    }

    [RelayCommand]
    private Task OpenProject(ProjectRow row) => OpenProjectAsync(row, true);

    private async Task OpenProjectAsync(ProjectRow row, bool show)
    {
        if (_coordinators.TryGetValue(row.Id, out var known)) { if (show) Show(known); return; }
        if (_harness.Projects.Find(row.Id) is not { } store) return;
        var file = State.Coordinators.GetValueOrDefault(row.Id) is { } f && File.Exists(f) ? f : null;
        if (store.Project.Directories.FirstOrDefault(Directory.Exists) is not { } cwd)
        {
            // Never fall back silently to the home folder: the project belongs to folders that are gone.
            Problem = $"The project “{store.Project.Name}” points to {(store.Project.Directories.Count == 0 ? "no folder" : string.Join(", ", store.Project.Directories))}, which no longer exists. Restore the folder, or create the project again in a folder that exists.";
            return;
        }
        var s = Add(cwd, file, store.Project.Name, store.Project.Name, string.Join(", ", store.Project.Directories));
        _coordinators[row.Id] = s;
        var side = _sides[s] = new(store, s);
        side.ThreadOpened += () => PanelOpen = true;
        if (show) { PanelOpen = true; Show(s); }
        await s.OpenAsync();
        // A saved coordinator session opens its project by itself.
        if (file is null && s.Conversation is { } c) await s.RunAsync(() => c.SubmitAsync($"/project open {store.Project.Name}", [], TauSharp.Extensibility.MessageDelivery.Steer));
        if (s.Conversation?.Session.SessionFile is { } saved) { State.Coordinators[row.Id] = saved; State.Save(); }
    }

    [ObservableProperty] public partial bool IsNamingProject { get; set; }
    [ObservableProperty] public partial string NewProjectName { get; set; } = "";
    /// <summary>The folder a new project will work in. Shown on the form and set from the current session or the most recent folder; change it with Browse.</summary>
    [ObservableProperty] public partial string NewProjectFolder { get; set; } = "";
    /// <summary>Set by the window: asks for a folder and returns its path, without opening a session in it.</summary>
    public Func<Task<string?>>? PickProjectFolder { get; set; }
    [RelayCommand] private void NameProject() { NewProjectName = ""; NewProjectFolder = CurrentFolder ?? ""; IsNamingProject = true; }
    [RelayCommand] private void CancelProject() => IsNamingProject = false;
    [RelayCommand]
    private async Task BrowseProjectFolder()
    {
        if (PickProjectFolder is { } pick && await pick() is { Length: > 0 } folder) NewProjectFolder = folder;
    }
    [RelayCommand]
    private async Task CreateProject()
    {
        if (NewProjectName.Trim() is not { Length: > 0 } name) return;
        var cwd = NewProjectFolder.Trim();
        if (cwd.Length == 0) { Problem = "Choose a folder for the project first, with Browse."; return; }
        if (!Directory.Exists(cwd)) { Problem = $"The folder {cwd} does not exist. Choose a folder that exists before creating the project."; return; }
        try
        {
            var store = _harness.Projects.Create(name, null, [cwd]);
            IsNamingProject = false;
            RefreshProjects();
            if (Projects.FirstOrDefault(p => p.Id == store.Id) is { } row) await OpenProject(row);
        }
        catch (TauSharp.Projects.ProjectException e) { Problem = e.Message; }
    }

    [RelayCommand] private void DismissProblem() => Problem = null;

    [RelayCommand]
    private async Task CloseSession(SessionRow row)
    {
        if (row.Open is not { } s) return;
        if (s.IsRunning && Confirm is not null && !await Confirm("Close this session?", "The agent is still working and stops. The conversation so far is kept.")) return;
        await CloseAsync(s);
        row.Open = null;
        (row.IsRunning, row.NeedsYou) = (false, false);
        await LoadAsync();
    }

    private async Task CloseAsync(SessionViewModel s)
    {
        _open.Remove(s);
        if (_sides.Remove(s, out var side)) side.Dispose();
        foreach (var k in _coordinators.Where(c => c.Value == s).Select(c => c.Key).ToList()) _coordinators.Remove(k);
        if (Session == s) { Session = null; Project = null; }
        await s.DisposeAsync();
    }

    public void ShowNext(int step)
    {
        if (_open.Count == 0) return;
        var i = Session is null ? -1 : _open.IndexOf(Session);
        Show(_open[((i + step) % _open.Count + _open.Count) % _open.Count]);
    }

    private void OnProvidersChanged()
    {
        HasProvider = _harness.Models.Available.Count > 0;
        // Sessions without a model take the first one that works now.
        foreach (var s in _open.Where(s => s is { HasModel: false, Conversation: not null }))
            if (ModelResolver.Default(_harness.Models, _harness.GetSetting("defaultProvider").Str(), _harness.GetSetting("defaultModel").Str()) is { } m) _ = s.SetModelAsync(m);
    }

    /// <summary>Sessions that have not started yet follow a new default, unless another model was chosen in them.</summary>
    private void OnDefaultModelChanged(Model? before, Model now)
    {
        foreach (var s in _open.Where(s => s is { IsNew: true, Conversation: not null }))
            if (s.Conversation!.Session.Model is not { } m || m.Key == before?.Key) _ = s.SetModelAsync(now);
    }

    [RelayCommand] private void ShowSettings() { if (Settings.IsLogs) _ = Settings.Logs.LoadAsync(); if (Settings.IsMcp) _ = Settings.Mcp.LoadAsync(); if (Settings.IsExtensions) _ = Settings.LoadExtensionsAsync(); if (Settings.Page is { } page) _ = page.ShowAsync(); IsSettings = true; }
    [RelayCommand] private Task ShowLogs() { IsSettings = true; return Settings.ShowCommand.ExecuteAsync(SettingsSection.Logs); }
    [RelayCommand] private Task ShowMcp() { IsSettings = true; return Settings.ShowCommand.ExecuteAsync(SettingsSection.Mcp); }
    [RelayCommand] private Task ShowExtensions() { IsSettings = true; Settings.Packages.IsFinding = true; return Settings.ShowCommand.ExecuteAsync(SettingsSection.Extensions); }
    [RelayCommand] private void CloseSettings() => IsSettings = false;
    [RelayCommand] private Task ShowProviders() { IsSettings = true; return Settings.ShowCommand.ExecuteAsync(SettingsSection.Providers); }
    [RelayCommand] private void ShowUpdates() { Settings.Section = SettingsSection.Updates; IsSettings = true; }
    [RelayCommand] private void ToggleSidebar() => SidebarOpen = !SidebarOpen;
    [RelayCommand] private void OpenThread(int? id) { if (id is { } thread) Project?.Open(thread); }
    [RelayCommand] private void TogglePanel() => PanelOpen = !PanelOpen;

    // ---- Commands and palette ----

    private sealed record Command(string Name, string Icon, string Description, Action<MainViewModel, SessionViewModel, string> Run);

    private static readonly Command[] Commands =
    [
        new("new", "plus", "Start a new session here", (m, s, a) => _ = m.NewSessionAsync(s.Cwd)),
        new("resume", "history", "Find an earlier session", (m, _, _) => m.OpenPalette()),
        new("model", "cpu", "Choose a model", (m, s, q) => m.OpenModels(q)),
        new("login", "log-in", "Connect a provider", (m, _, _) => _ = m.ShowProviders()),
        new("logout", "log-out", "Disconnect a provider", (m, _, _) => _ = m.ShowProviders()),
        new("settings", "settings", "Open settings", (m, _, _) => m.ShowSettings()),
        new("compact", "minimize-2", "Summarize the conversation to free up context", (m, s, a) => _ = s.RunAsync(() => s.Conversation!.CompactAsync(a.Length > 0 ? a : null))),
        new("tree", "undo-2", "Go back to an earlier point", (m, _, _) => m.OpenHistory(false)),
        new("fork", "git-fork", "Copy the conversation up to an earlier point", (m, _, _) => m.OpenHistory(true)),
        new("name", "pencil", "Rename this session", (m, s, a) => _ = m.RenameAsync(s, a)),
        new("reload", "refresh-cw", "Load extensions, skills and settings again", (_, s, _) => _ = s.RunAsync(() => s.Conversation!.ReloadAsync())),
        new("complete", "check", "Complete this conversation and move it to Archived", (m, s, a) => { if (!s.IsArchived) _ = m.CompleteSession(); }),
        new("export", "download", "Save the whole conversation as a file", (m, s, a) => _ = m.ExportAsync(s)),
        new("mcp", "plug", "Add and manage MCP servers", (m, _, _) => _ = m.ShowMcp()),
        new("extensions", "puzzle", "Find and install extensions", (m, _, _) => _ = m.ShowExtensions()),
        new("logs", "file-text", "Show what failed or took long, and export it", (m, _, _) => _ = m.ShowLogs()),
        new("hotkeys", "command", "Show keyboard shortcuts", (m, _, _) => { m.IsSettings = true; m.Settings.Section = SettingsSection.Shortcuts; }),
    ];

    private bool RunCommand(SessionViewModel s, string name, string args)
    {
        if (Commands.FirstOrDefault(c => c.Name == name) is not { } command) return false;
        // With arguments, such as /mcp reconnect docs, it is about the servers of this session.
        if (name == "mcp" && args.Length > 0) return false;
        command.Run(this, s, args);
        return true;
    }

    [ObservableProperty] public partial bool IsPalette { get; set; }
    [ObservableProperty] public partial string PaletteQuery { get; set; } = "";
    [ObservableProperty] public partial string PaletteHint { get; set; } = "";
    [ObservableProperty] public partial int PaletteIndex { get; set; }
    public ObservableCollection<PaletteItem> PaletteItems { get; } = [];
    private List<PaletteItem> _found = [];

    private void OpenPalette(string hint, IEnumerable<PaletteItem> items, string query = "")
    {
        // Collected once: describing hundreds of models again for each letter would hold up typing.
        (_found, PaletteHint) = ([.. items], hint);
        PaletteQuery = query;
        Filter();
        IsPalette = true;
    }

    [RelayCommand] public void OpenPalette() => OpenPalette("Search sessions and commands",
    [
        .. Commands.Where(_ => Session?.Conversation is not null).Select(c => new PaletteItem(c.Description, "/" + c.Name, c.Icon, "Commands", () => { c.Run(this, Session!, ""); return Task.CompletedTask; })),
        new("Start a conversation without a folder", null, "message-square", "Commands", NewConversation),
        new("Open a folder", null, "folder-open", "Commands", () => { PickFolderRequested?.Invoke(); return Task.CompletedTask; }),
        new("Quit TauSharp", null, "x", "Commands", () => { QuitRequested?.Invoke(); return Task.CompletedTask; }),
        .. Settings.Pages.Select(p => new PaletteItem($"Settings of {p.Title}", "Extension", "puzzle", "Commands", () => { IsSettings = true; return Settings.ShowPage(p); })),
        .. Projects.Select(p => new PaletteItem(p.Name, "Project", "layers", "Projects", () => OpenProject(p))),
        .. Conversations.All.Select(r => new PaletteItem(r.Title, "Conversation", "message-square", "Sessions", () => Open(r))),
        .. Folders.SelectMany(f => f.All.Select(r => new PaletteItem(r.Title, f.Name, "message-square", "Sessions", () => Open(r)))),
        .. Archived.All.Select(r => new PaletteItem(r.Title, "Archived", "archive", "Sessions", () => Open(r))),
    ]);

    [RelayCommand]
    private void OpenModels(string? query)
    {
        if (Session is not { Conversation: not null } s) return;
        if (_harness.Models.Available.Count == 0) { _ = ShowProviders(); return; }
        var (current, standard) = (s.Conversation.Session.Model, Settings.DefaultModel);
        var items = ModelItems(_harness.Models.Available, current, standard, m => s.SetModelAsync(m)).ToList();
        if (current is not null && current.Key != standard?.Key)
            items.Insert(Math.Min(1, items.Count), new($"Use {Settings.Label(current)} for new sessions too", "Make default", "star", "Models", () => { Settings.MakeDefault(current); return Task.CompletedTask; }));
        OpenPalette("Choose a model for this session", items, query ?? "");
    }

    private void PickDefaultModel(string provider)
    {
        var standard = Settings.DefaultModel;
        OpenPalette($"Choose the default {_harness.Models.ProviderName(provider)} model",
            ModelItems(_harness.Models.Available.Where(m => m.Provider == provider), standard, standard, m => { Settings.MakeDefault(m); return Task.CompletedTask; }));
    }

    private void PickVisionModel() => OpenPalette("Choose the model that reads the screen",
    [
        new("The conversation's model", "It gets the screenshots itself, if it takes pictures", Settings.VisionModel is null ? "check" : "message-square", "Models", () => { Settings.UseVisionModel(null); return Task.CompletedTask; }),
        .. Settings.VisionModels.Select(m => new PaletteItem(Settings.Label(m), $"{_harness.Models.ProviderName(m.Provider)}{(m.SupportsImages ? "" : ", may not take pictures")}", m.Key == Settings.VisionModel ? "check" : "cpu", "Models",
            () => { Settings.UseVisionModel(m); return Task.CompletedTask; })),
    ]);

    private IEnumerable<PaletteItem> ModelItems(IEnumerable<Model> models, Model? current, Model? standard, Func<Model, Task> pick) =>
        ModelOrder(models).OrderBy(m => m.Key != current?.Key)
            .Select(m => new PaletteItem(Settings.Label(m), $"{_harness.Models.ProviderName(m.Provider)}, {SessionViewModel.Tokens(m.ContextWindow)} context{(m.Label is { } l ? ", " + l : "")}{(m.Key == standard?.Key ? ", default" : "")}",
                m.Key == current?.Key ? "check" : "cpu", "Models", () => pick(m)));

    /// <summary>The same models in the same words, for a phone. Reads the settings file, so call it off the UI thread.</summary>
    internal ModelList ModelsForPhones()
    {
        var own = _harness.GetSetting("modelThinkingLevels");
        var usual = ThinkingLevels.TryParse(_harness.GetSetting("defaultThinkingLevel").Str(), out var set) ? set : ThinkingLevel.Medium;
        return new([.. ModelOrder(_harness.Models.Available).Select(m => new ModelOption(m.Key, Settings.Label(m), _harness.Models.ProviderName(m.Provider),
            $"{SessionViewModel.Tokens(m.ContextWindow)} context{(m.Label is { } l ? ", " + l : "")}", [.. m.SupportedThinkingLevels.Select(t => t.Wire())],
            m.Clamp(ThinkingLevels.TryParse(own.Get(m.Key).Str(), out var level) ? level : usual).Wire()))], Settings.DefaultModel?.Key);
    }

    internal Model? FindModel(string key) => _harness.Models.Available.FirstOrDefault(m => m.Key == key);
    private static IOrderedEnumerable<Model> ModelOrder(IEnumerable<Model> models) => models.OrderBy(m => m.Provider).ThenBy(m => m.Rank ?? 0).ThenBy(m => m.Name);

    [RelayCommand]
    private void OpenHistory(bool fork)
    {
        if (Session is not { Conversation: { } c } s) return;
        OpenPalette(fork ? "Copy the conversation up to…" : "Go back to…", c.History.Reverse()
            .Select(p => new PaletteItem(ToolText.OneLine(p.Text), p.IsCurrentBranch ? null : "Other branch", p.IsCurrentBranch ? "message-square" : "git-branch", "Messages", () => s.GoToAsync(p.EntryId, fork))));
    }

    partial void OnPaletteQueryChanged(string value) => Filter();

    private void Filter()
    {
        PaletteItems.Clear();
        foreach (var item in Search.Find(_found, PaletteQuery, i => (i.Title, i.Detail)).Take(60)) PaletteItems.Add(item);
        // The list drops its selection when it empties, so set it anew.
        PaletteIndex = -1;
        PaletteIndex = 0;
    }

    [RelayCommand]
    public async Task RunPalette(PaletteItem? item)
    {
        item ??= PaletteItems.ElementAtOrDefault(PaletteIndex);
        if (item is null) return;
        IsPalette = false;
        await item.Run();
    }
    [RelayCommand] private void ClosePalette() => IsPalette = false;

    public async ValueTask DisposeAsync()
    {
        _projects.Stop();
        Settings.Updates.Stop();
        await Phones.DisposeAsync();
        foreach (var s in _open.ToList()) await CloseAsync(s);
        await _harness.DisposeAsync();
    }
}
