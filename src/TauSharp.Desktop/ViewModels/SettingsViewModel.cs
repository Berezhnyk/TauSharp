using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Extensions.ComputerUse;

namespace TauSharp.Desktop.ViewModels;

public sealed partial class ProviderRow : ObservableObject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required int ModelCount { get; init; }
    public required bool CanSignIn { get; init; }
    public required bool CanUseKey { get; init; }
    public required string SignInLabel { get; init; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsConnected), nameof(Status))] public partial string? Source { get; set; }
    /// <summary>True when the credential is stored here and not in an environment variable or models.json.</summary>
    [ObservableProperty] public partial bool CanSignOut { get; set; }
    /// <summary>New sessions start with a model of this provider.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanBeDefault), nameof(CanUseNow))] public partial bool IsDefault { get; set; }
    public bool CanBeDefault => !IsDefault && ModelCount > 0;
    public bool IsConnected => Source is not null;
    /// <summary>Set for a server on the user's own computer or network.</summary>
    public LocalServerInfo? Server { get; init; }
    /// <summary>Where the server is expected. Null when only the user can know.</summary>
    public string? Address { get; init; }
    /// <summary>Null until the first check.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LocalStatus), nameof(IsReady))] public partial bool? IsRunning { get; set; }
    /// <summary>Found, and only waits to be connected.</summary>
    public bool IsReady => IsRunning == true && !IsConnected;
    public bool CanUseNow => IsConnected && CanBeDefault;
    public string ConnectLabel => IsConnected ? "Change address" : "Connect";
    public string LocalStatus => (IsConnected, IsRunning, Address) switch
    {
        (_, _, null) => "vLLM, Jan, llamafile and others that speak the OpenAI protocol",
        (_, null, var a) => Short(a),
        (true, true, var a) when ModelCount == 0 => $"Running at {Short(a)}, but it offers no chat model. Load one there, then check again.",
        (true, true, var a) => $"Running at {Short(a)}, {ModelCount} {(ModelCount == 1 ? "model" : "models")}",
        (false, true, var a) => $"Running at {Short(a)}",
        (true, false, var a) => $"Not running at {Short(a)}. Start its server, then check again.",
        (false, false, var a) => $"Not found at {Short(a)}",
    };
    private static string Short(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "http" ? u.Authority : url;
    public string Status => Source switch
    {
        null when !CanSignIn && !CanUseKey => "Needs your own OAuth client in models.json",
        null => $"{ModelCount} {(ModelCount == 1 ? "model" : "models")}",
        "OAuth" => "Signed in",
        "stored credential" => "Key saved",
        "models.json" => "Key from models.json",
        "no key needed" => "No key needed",
        { } s when s.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_') => $"Key from {s}",
        _ => "Connected",
    };
}

public sealed partial class ResourceRow(ResourceEntry entry, Action changed) : ObservableObject
{
    public string Name => entry.Name;
    public string Title => entry.Title ?? entry.Name;
    public string Description => entry.Description is { } d ? ToolText.OneLine(d) : entry.Source;
    public string Key => $"{entry.Kind}:{entry.Name}:{entry.Source}";
    public string Source => entry.Source;
    public string Kind => entry.Kind;
    [ObservableProperty] public partial bool IsEnabled { get; set; } = entry.Enabled;
    partial void OnIsEnabledChanged(bool value) { entry.SetEnabled(value); changed(); }
}

public sealed record ResourceGroup(string Title, IReadOnlyList<ResourceRow> Rows);
public sealed record Choice(string Label, string Value) { public override string ToString() => Label; }

/// <summary>One shared harness setting that is on or off.</summary>
public sealed partial class ToggleSetting(IHarness harness, string path, string title, string description, bool fallback) : ObservableObject
{
    public string Title => title;
    public string Description => description;
    public bool IsOn
    {
        get => harness.GetSetting(path).Bool() ?? fallback;
        set { harness.SetSetting(path, JsonValue.Create(value)); OnPropertyChanged(); }
    }
}

public enum SettingsSection { Providers, Model, Appearance, Extensions, Mcp, Computer, Phone, Shortcuts, Updates, Logs, ExtensionPage }

public sealed partial class SettingsViewModel : ObservableObject, ILoginInteraction
{
    private readonly IHarness _harness;
    private readonly DesktopState _state;
    private readonly List<ProviderRow> _allProviders = [];
    private CancellationTokenSource? _login;
    private int _refreshing;

    public SettingsViewModel(IHarness harness, DesktopState state)
    {
        (_harness, _state) = (harness, state);
        Updates = new(harness);
        Logs = new(harness);
        Mcp = new(harness);
        Packages = new(harness);
        Packages.Changed += async () => { await LoadResourcesAsync(); CompareResources(); await LoadProvidersAsync(); };
        Mcp.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Mcp.NeedsReload)) OnPropertyChanged(nameof(NeedsReload)); };
        Behavior =
        [
            new(harness, "compaction.enabled", "Summarize long conversations", "Frees up context by itself when a conversation gets close to the model's limit.", true),
            new(harness, "retry.enabled", "Try failed requests again", "Repeats a request after a temporary error of the provider.", true),
            new(harness, "images.autoResize", "Shrink large images", "Makes images small enough for every provider before they are sent.", true),
            new(harness, "enableSkillCommands", "Offer skills as commands", "Lists skills when you type / in the message box.", true),
        ];
        harness.Models.Changed += () =>
        {
            // Loading extensions changes the registry many times in a row.
            if (Interlocked.Exchange(ref _refreshing, 1) == 0) Dispatcher.UIThread.Post(() => { _refreshing = 0; RefreshProviders(); RefreshModels(); });
        };
        RefreshProviders();
        RefreshModels();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsProviders), nameof(IsModel), nameof(IsAppearance), nameof(IsExtensions), nameof(IsMcp), nameof(NeedsReload), nameof(IsComputer), nameof(IsPhone), nameof(IsShortcuts), nameof(IsUpdates), nameof(IsLogs), nameof(IsExtensionPage))]
    public partial SettingsSection Section { get; set; }
    public bool IsProviders => Section == SettingsSection.Providers;
    public bool IsModel => Section == SettingsSection.Model;
    public bool IsAppearance => Section == SettingsSection.Appearance;
    public bool IsExtensions => Section == SettingsSection.Extensions;
    public bool IsMcp => Section == SettingsSection.Mcp;
    public bool IsComputer => Section == SettingsSection.Computer;
    public bool IsPhone => Section == SettingsSection.Phone;
    public bool IsShortcuts => Section == SettingsSection.Shortcuts;
    public bool IsUpdates => Section == SettingsSection.Updates;
    public bool IsLogs => Section == SettingsSection.Logs;
    public bool IsExtensionPage => Section == SettingsSection.ExtensionPage;
    public UpdateViewModel Updates { get; }
    public LogsViewModel Logs { get; }
    public McpViewModel Mcp { get; }
    public PackagesViewModel Packages { get; }
    public PhoneViewModel? Phone { get; internal set; }
    /// <summary>A code only stays valid while someone looks at it.</summary>
    partial void OnSectionChanged(SettingsSection value) 
    {
        if (value != SettingsSection.Phone) Phone?.HideCode();
        if (value != SettingsSection.ExtensionPage) Page = null;
    }

    [RelayCommand]
    private async Task Show(SettingsSection section)
    {
        Section = section;
        if (section == SettingsSection.Extensions) await LoadExtensionsAsync();
        if (section == SettingsSection.Mcp) await Mcp.LoadAsync();
        if (section == SettingsSection.Computer) ShowComputer();
        if (section == SettingsSection.Providers) await CheckLocalAsync();
        if (section == SettingsSection.Logs) await Logs.LoadAsync();
    }

    // ---- Pages of extensions ----

    public ObservableCollection<ExtensionPageViewModel> Pages { get; } = [];
    [ObservableProperty] public partial bool HasPages { get; set; }
    /// <summary>The page of an extension that shows now.</summary>
    [ObservableProperty] public partial ExtensionPageViewModel? Page { get; set; }
    partial void OnPageChanged(ExtensionPageViewModel? value) { foreach (var p in Pages) p.IsCurrent = p == value; }

    [RelayCommand]
    public Task ShowPage(ExtensionPageViewModel page)
    {
        (Page, Section) = (page, SettingsSection.ExtensionPage);
        return page.ShowAsync();
    }

    /// <summary>Takes over the pages of the extensions that are loaded now. Pages that stay keep what the user types there.</summary>
    private void RefreshPages()
    {
        var sources = _harness.ExtensionPages;
        foreach (var gone in Pages.Where(p => sources.All(s => s.Extension != p.Extension)).ToList())
        {
            Pages.Remove(gone);
            if (Page == gone) Section = SettingsSection.Extensions;
        }
        for (var i = 0; i < sources.Count; i++)
        {
            var at = Pages.ToList().FindIndex(p => p.Extension == sources[i].Extension);
            if (at < 0) { Pages.Insert(i, new(_harness, sources[i])); continue; }
            if (at != i) Pages.Move(at, i);
            Pages[i].Source = sources[i];
        }
        HasPages = Pages.Count > 0;
        if (Page is { } page) _ = page.RunAsync(null, null);
    }

    // ---- Providers ----

    [ObservableProperty] public partial string ProviderFilter { get; set; } = "";
    partial void OnProviderFilterChanged(string value) => FilterProviders();
    public ObservableCollection<ProviderRow> Connected { get; } = [];
    public ObservableCollection<ProviderRow> Others { get; } = [];
    [ObservableProperty] public partial bool HasConnected { get; set; }
    public ObservableCollection<ProviderRow> Local { get; } = [];
    [ObservableProperty] public partial bool HasLocal { get; set; }
    public event Action? ProvidersChanged;

    /// <summary>Shown above the list for people who start fresh.</summary>
    private static readonly string[] Popular = ["anthropic", "openai", "openai-codex", "google", "openrouter", "github-copilot", "mistral", "xai", "deepseek", "groq"];

    private void RefreshProviders()
    {
        var models = _harness.Models;
        var running = _allProviders.Where(p => p.Server is not null).ToDictionary(p => (p.Id, p.Address), p => p.IsRunning);
        _allProviders.Clear();
        foreach (var id in models.ProviderIds)
        {
            if (models.GetProvider(id) is not { } p) continue;
            var flow = models.GetOAuth(id);
            var stored = models.Credentials.Get(id);
            var address = p.LocalServer?.ResolveUrl(stored);
            _allProviders.Add(new()
            {
                Id = id, Name = models.ProviderName(id), ModelCount = models.GetModels(id).Count(m => m.Type == "chat"), CanSignIn = flow is not null, CanUseKey = p.CanLoginWithKey,
                SignInLabel = "Sign in", Source = models.AuthSource(id), CanSignOut = stored is not null,
                Server = p.LocalServer, Address = address, IsRunning = running.GetValueOrDefault((id, address)),
            });
        }
        FilterProviders();
    }

    private void FilterProviders()
    {
        Connected.Clear(); Others.Clear(); Local.Clear();
        foreach (var p in _allProviders.Where(p => p.Server is not null).OrderBy(p => p.Address is null).ThenBy(p => p.Name)) Local.Add(p);
        foreach (var p in _allProviders.Where(p => p.Server is null && p.IsConnected).OrderBy(p => p.Name)) Connected.Add(p);
        foreach (var p in _allProviders.Where(p => p.Server is null && !p.IsConnected && p.Name.Contains(ProviderFilter.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => Array.IndexOf(Popular, p.Id) is >= 0 and var i ? i : 99).ThenBy(p => p.Name)) Others.Add(p);
        HasConnected = Connected.Count > 0;
        HasLocal = Local.Count > 0;
        MarkDefault();
    }

    /// <summary>Finds the providers that extensions add, and what the connected local servers offer now.</summary>
    public async Task LoadProvidersAsync()
    {
        try { await Task.Run(_harness.LoadProvidersAsync); }
        catch (Exception e) { _harness.Log.Handled("Loading extensions", e); return; /* A session shows what does not load. */ }
        RefreshPages();
        RefreshProviders();
        await CheckLocalAsync();
    }

    /// <summary>Asks each local server whether it runs, and the connected ones for their models.</summary>
    [RelayCommand]
    private async Task CheckLocalAsync()
    {
        RefreshProviders(); // An address may be new.
        await Task.WhenAll(_allProviders.Where(p => p is { Server: not null, Address: not null }).Select(async p =>
        {
            var on = await Task.Run(() => p.Server!.IsRunningAsync(p.Address!, CancellationToken.None));
            // The rows may be new by now.
            foreach (var row in _allProviders.Where(r => r.Id == p.Id && r.Address == p.Address)) row.IsRunning = on;
            if (on && p.IsConnected) await Task.Run(() => _harness.Models.RefreshAsync([p.Id]));
        }));
        RefreshProviders();
        RefreshModels();
        ProvidersChanged?.Invoke();
    }

    private void MarkDefault()
    {
        // Finding the default reads the settings file, so once is enough.
        var id = DefaultModel?.Provider;
        foreach (var p in _allProviders) p.IsDefault = p.Id == id;
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSigningIn))] public partial string? LoginTitle { get; set; }
    [ObservableProperty] public partial string? LoginStatus { get; set; }
    [ObservableProperty] public partial string? LoginUrl { get; set; }
    [ObservableProperty] public partial string? LoginCode { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CancelLabel))] public partial string? LoginError { get; set; }
    public string CancelLabel => LoginError is null ? "Cancel" : "Close";
    [ObservableProperty] public partial DialogViewModel? LoginDialog { get; set; }
    public bool IsSigningIn => LoginTitle is not null;
    public event Action<string>? UrlRequested;

    [RelayCommand] private Task SignIn(ProviderRow p) => LoginAsync(p, false);
    [RelayCommand] private Task EnterKey(ProviderRow p) => LoginAsync(p, true);

    private async Task LoginAsync(ProviderRow p, bool apiKey)
    {
        _login?.Cancel();
        var login = _login = new();
        (LoginTitle, LoginStatus, LoginUrl, LoginCode, LoginError, LoginDialog) = (p.Name, null, null, null, null, null);
        try
        {
            await Task.Run(() => _harness.LoginAsync(p.Id, apiKey, this, login.Token));
            if (login != _login) return;
            if (p.Server is not null)
            {
                (LoginDialog, LoginStatus) = (null, "Asking the server for its models.");
                var errors = await Task.Run(() => _harness.Models.RefreshAsync([p.Id], login.Token));
                await CheckLocalAsync();
                if (login != _login) return;
                LoginStatus = null;
                // The address is saved, so the server can also start later.
                if (errors.TryGetValue(p.Id, out var error)) { LoginError = error; return; }
                LoginTitle = null;
                return;
            }
            LoginTitle = null;
            RefreshProviders();
            RefreshModels();
            ProvidersChanged?.Invoke();
            _ = _harness.Models.RefreshAsync([p.Id]);
        }
        catch (OperationCanceledException) { if (login == _login) LoginTitle = null; }
        catch (Exception e) { _harness.Log.Write(LogKind.Notice, e, $"Connecting {p.Name}"); if (login == _login) (LoginError, LoginDialog, LoginStatus) = (e.Message, null, null); }
    }

    [RelayCommand] private void CancelLogin() { LoginDialog?.Answer(null); _login?.Cancel(); LoginTitle = null; }

    [RelayCommand]
    private async Task SignOut(ProviderRow p)
    {
        await _harness.Models.Credentials.DeleteAsync(p.Id);
        _harness.Models.ForgetRefreshed(p.Id);
        RefreshProviders();
        ProvidersChanged?.Invoke();
    }

    async Task<string> ILoginInteraction.PromptAsync(LoginPrompt prompt, CancellationToken ct)
    {
        var dialog = prompt.Kind == LoginPromptKind.Select
            ? new DialogViewModel(DialogKind.Select, prompt.Message, choices: [.. (prompt.Options ?? []).Select(o => (o.Label, o.Id))])
            : new DialogViewModel(DialogKind.Input, prompt.Message, placeholder: prompt.Placeholder, secret: prompt.Kind == LoginPromptKind.Secret);
        using var _ = ct.Register(() => dialog.Answer(null));
        Dispatcher.UIThread.Post(() => LoginDialog = dialog);
        try { return await dialog.Result ?? throw new OperationCanceledException(ct); }
        finally { Dispatcher.UIThread.Post(() => { if (LoginDialog == dialog) LoginDialog = null; }); }
    }

    void ILoginInteraction.ShowUrl(string url, string? instructions) => Dispatcher.UIThread.Post(() =>
    {
        (LoginUrl, LoginStatus) = (url, instructions ?? "Finish signing in in your browser.");
        UrlRequested?.Invoke(url);
    });

    void ILoginInteraction.ShowDeviceCode(string userCode, string verificationUri, string? completeUri) => Dispatcher.UIThread.Post(() =>
    {
        (LoginUrl, LoginCode, LoginStatus) = (verificationUri, userCode, "Enter this code on the page that opened in your browser.");
        UrlRequested?.Invoke(completeUri ?? verificationUri);
    });

    void ILoginInteraction.Progress(string message) => Dispatcher.UIThread.Post(() => LoginStatus = message);
    [RelayCommand] private void OpenLoginUrl() { if (LoginUrl is { } u) UrlRequested?.Invoke(u); }

    // ---- Model and behavior ----

    /// <summary>Connected providers that have models.</summary>
    public ObservableCollection<Choice> ModelProviders { get; } = [];
    [ObservableProperty] public partial bool HasModels { get; set; }
    /// <summary>Asks the window to show the searchable list of a provider's models.</summary>
    public event Action<string>? ModelPickRequested;
    /// <summary>The default before and after a choice.</summary>
    public event Action<Model?, Model>? DefaultModelChanged;
    public IReadOnlyList<ToggleSetting> Behavior { get; }
    public static IReadOnlyList<Choice> ThinkingChoices { get; } = [.. Enum.GetValues<ThinkingLevel>().Select(l => new Choice(SessionViewModel.Name(l), l.Wire()))];
    public static IReadOnlyList<Choice> TrustChoices { get; } = [new("Ask each time", "ask"), new("Always trust", "always"), new("Never trust", "never")];

    private bool _loading;
    private void RefreshModels()
    {
        var ids = _harness.Models.Available.Select(m => m.Provider).Distinct().Select(id => new Choice(_harness.Models.ProviderName(id), id)).OrderBy(c => c.Label).ToList();
        if (!ModelProviders.SequenceEqual(ids))
        {
            // The box drops its selection while the list changes, which must not count as a choice.
            _loading = true;
            ModelProviders.Clear();
            foreach (var c in ids) ModelProviders.Add(c);
            _loading = false;
        }
        HasModels = ids.Count > 0;
        ShowDefault();
    }

    private void ShowDefault()
    {
        OnPropertyChanged(nameof(DefaultModel));
        OnPropertyChanged(nameof(DefaultProvider));
        OnPropertyChanged(nameof(DefaultModelName));
        OnPropertyChanged(nameof(DefaultNote));
        MarkDefault();
    }

    /// <summary>The model that new sessions start with, also when nobody chose one yet.</summary>
    public Model? DefaultModel => ModelResolver.Default(_harness.Models, _harness.GetSetting("defaultProvider").Str(), _harness.GetSetting("defaultModel").Str());
    public string DefaultModelName => DefaultModel is { } m ? Label(m) : "Connect a provider first";
    public string DefaultNote => DefaultModel is not { } m ? "" : _harness.GetSetting("defaultModel").Str() == m.Id && _harness.GetSetting("defaultProvider").Str() == m.Provider ? "Each session can still use another one." : "Picked for you until you choose one.";
    public string Label(Model model) => SessionViewModel.Label(model, _harness.Models);

    public Choice? DefaultProvider
    {
        get => DefaultModel is { } m ? ModelProviders.FirstOrDefault(c => c.Value == m.Provider) : null;
        set { if (value is not null && !_loading && value.Value != DefaultModel?.Provider) UseProvider(value.Value); }
    }

    /// <summary>Starts new sessions with the provider's own recommendation, which the model picker can then change.</summary>
    private void UseProvider(string id)
    {
        var models = _harness.Models.Available.Where(m => m.Provider == id).OrderBy(m => m.Rank ?? 0).ToList();
        if ((models.FirstOrDefault(m => m.Id == _harness.Models.GetProvider(id)?.DefaultModel) ?? models.FirstOrDefault()) is { } m) MakeDefault(m);
    }

    public void MakeDefault(Model model)
    {
        var before = DefaultModel;
        _harness.SetSetting("defaultProvider", model.Provider);
        _harness.SetSetting("defaultModel", model.Id);
        ShowDefault();
        DefaultModelChanged?.Invoke(before, model);
    }

    [RelayCommand] private void UseByDefault(ProviderRow p) => UseProvider(p.Id);
    [RelayCommand] private void PickDefaultModel() { if (DefaultModel is { } m) ModelPickRequested?.Invoke(m.Provider); }

    public Choice? DefaultThinking
    {
        get => ThinkingChoices.FirstOrDefault(c => c.Value == (_harness.GetSetting("defaultThinkingLevel").Str() ?? "medium"));
        set { if (value is not null) _harness.SetSetting("defaultThinkingLevel", value.Value); OnPropertyChanged(); }
    }

    public Choice? ProjectTrust
    {
        get => TrustChoices.FirstOrDefault(c => c.Value == (_harness.GetSetting("defaultProjectTrust").Str() ?? "ask"));
        set { if (value is not null) _harness.SetSetting("defaultProjectTrust", value.Value); OnPropertyChanged(); }
    }

    // ---- Computer use ----

    public static bool CanUseComputer => !OperatingSystem.IsMacOS();
    public static IReadOnlyList<Choice> ComputerChoices { get; } =
        [new("Ask first", nameof(ComputerUseMode.Off)), new("See the screen", nameof(ComputerUseMode.Look)), new("Use mouse and keyboard", nameof(ComputerUseMode.Control))];
    private ComputerUseConfig _computer = new();
    [ObservableProperty] public partial string? ComputerError { get; set; }
    public event Action? VisionModelPickRequested;

    private void ShowComputer()
    {
        ComputerError = null;
        try { _computer = ComputerUseConfig.Load(AgentDir); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { ComputerError = e.Message; }
        OnPropertyChanged(nameof(ComputerMode));
        OnPropertyChanged(nameof(VisionModelName));
        OnPropertyChanged(nameof(VisionModelNote));
    }

    private void SaveComputer(Func<ComputerUseConfig, ComputerUseConfig> change)
    {
        // A command can have changed the file since. One that cannot be read stays as it is, so that the user can repair it.
        try { change(ComputerUseConfig.Load(AgentDir)).Save(AgentDir); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { ComputerError = e.Message; return; }
        ShowComputer();
    }

    public Choice? ComputerMode
    {
        get => ComputerChoices.First(c => c.Value == _computer.Mode.ToString());
        set { if (value is not null && value.Value != _computer.Mode.ToString()) SaveComputer(c => c with { Mode = Enum.Parse<ComputerUseMode>(value.Value) }); }
    }

    /// <summary>Null when the model of the conversation sees the screen itself.</summary>
    public string? VisionModel => _computer.VisionModel;
    public string VisionModelName => VisionModel is not { } key ? "The conversation's model" : _harness.Models.Available.FirstOrDefault(m => m.Key == key) is { } m ? Label(m) : key;
    public string VisionModelNote => VisionModel is null ? "Screenshots go to the model you chat with."
        : _harness.Models.Available.Any(m => m.Key == VisionModel) ? "Screenshots go only to this model. The chat model gets its description in words." : "Not available now. Start its server or choose another one.";
    /// <summary>Models that take pictures. Local servers often do not say so, which is why all of theirs count.</summary>
    public IEnumerable<Model> VisionModels => _harness.Models.Available.Where(m => m.SupportsImages || IsLocal(m)).OrderBy(m => (!IsLocal(m), !m.SupportsImages));
    private bool IsLocal(Model m) => _harness.Models.GetProvider(m.Provider)?.LocalServer is not null;
    /// <summary>How the model states positions differs, so the next test or use has to find it out again.</summary>
    public void UseVisionModel(Model? model) => SaveComputer(c => c with { VisionModel = model?.Key, Coordinates = CoordinateStyle.Auto });
    [RelayCommand] private void PickVisionModel() => VisionModelPickRequested?.Invoke();

    // ---- Appearance ----

    public event Action? AppearanceChanged;
    public AppTheme Theme { get => _state.Theme; set { _state.Theme = value; Appearance(); } }
    public TextSize TextSize { get => _state.TextSize; set { _state.TextSize = value; Appearance(); } }
    [RelayCommand] private void SetTheme(AppTheme theme) => Theme = theme;
    [RelayCommand] private void SetTextSize(TextSize size) => TextSize = size;
    public event Action? HideStepsChanged;
    public bool HideSteps
    {
        get => _state.HideSteps;
        set { if (value == _state.HideSteps) return; _state.HideSteps = value; _state.Save(); OnPropertyChanged(); HideStepsChanged?.Invoke(); }
    }
    public bool KeepInTray
    {
        get => _state.KeepInTray;
        set { if (value == _state.KeepInTray) return; _state.KeepInTray = value; _state.Save(); OnPropertyChanged(); }
    }
    /// <summary>What the system calls the place of the icon.</summary>
    public static string TrayTitle => OperatingSystem.IsMacOS() ? "Keep running in the menu bar" : "Keep running in the tray";
    /// <summary>Null when the app does not offer its commands, because an installer or the user has put them on <c>PATH</c>.</summary>
    public TerminalCommands? Terminal { get; set { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTerminalCommands)); } } = TerminalCommands.Current;
    public bool HasTerminalCommands => Terminal is not null;
    [ObservableProperty] public partial string? TerminalError { get; set; }
    public bool InTerminal
    {
        get => Terminal?.IsOn == true;
        set
        {
            if (Terminal is null || value == InTerminal) return;
            TerminalError = null;
            try { Terminal.Set(value); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { TerminalError = $"{Terminal.Profile} could not be changed: {e.Message}"; }
            OnPropertyChanged();
        }
    }
    private void Appearance()
    {
        _state.Save();
        OnPropertyChanged(nameof(Theme));
        OnPropertyChanged(nameof(TextSize));
        AppearanceChanged?.Invoke();
    }

    // ---- Extensions ----

    public ObservableCollection<ResourceGroup> Resources { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsReload))] public partial bool ResourcesChanged { get; set; }
    /// <summary>Something on the page that shows now is not in use yet by the open sessions.</summary>
    public bool NeedsReload => IsExtensions && ResourcesChanged || IsMcp && Mcp.NeedsReload;
    [ObservableProperty] public partial string? ResourceError { get; set; }
    public string AgentDir => _harness.AgentDir;

    /// <summary>What open sessions have loaded, to tell whether a change here makes a difference for them.</summary>
    private HashSet<string>? _loaded;
    public Func<bool> HasOpenSessions { get; set => field = Mcp.HasOpenSessions = value; } = () => false;
    private HashSet<string> InUse() => [.. Resources.SelectMany(g => g.Rows).Where(r => r.IsEnabled).Select(r => r.Key), .. Packages.Installed.Select(p => $"{p.Source}@{p.Version}")];
    private void CompareResources() => ResourcesChanged = _loaded is not null && HasOpenSessions() && !_loaded.SetEquals(InUse());
    private void RememberResources() => _loaded = InUse();

    public async Task LoadExtensionsAsync()
    {
        await Packages.LoadAsync();
        await LoadResourcesAsync();
        if (_loaded is null) RememberResources();
        CompareResources();
    }

    private async Task LoadResourcesAsync()
    {
        ResourceError = null;
        try
        {
            var all = await Task.Run(_harness.ListResourcesAsync);
            Resources.Clear();
            foreach (var (kind, title) in new[] { ("extensions", "Extensions"), ("skills", "Skills"), ("prompts", "Prompt templates") })
                if (all.Where(r => r.Kind == kind).Select(r => new ResourceRow(r, () => { CompareResources(); if (r.Kind == "extensions") _ = LoadProvidersAsync(); })).ToList() is { Count: > 0 } rows) Resources.Add(new(title, rows));
        }
        catch (Exception e) { _harness.Log.Write(LogKind.Notice, e, "Listing extensions"); ResourceError = e.Message; }
    }

    public event Action? ReloadRequested;
    [RelayCommand] private void ReloadSessions() { RememberResources(); ResourcesChanged = false; Mcp.Remember(); ReloadRequested?.Invoke(); }

    public static IReadOnlyList<(string Keys, string What)> Shortcuts { get; } =
    [
        ("Ctrl K", "Search sessions and commands"), ("Ctrl N", "New session"), ("Ctrl Shift N", "New conversation without a folder"), ("Ctrl O", "Open a folder"), ("Ctrl Tab", "Next open session"), ("Ctrl E", "Complete the conversation, or move it back from Archived"), ("Ctrl B", "Show or hide the sidebar"),
        ("Ctrl J", "Show or hide the side panel"), ("Ctrl ,", "Settings"), ("Enter", "Send, or steer the running agent"), ("Alt Enter", "Send when the agent is done"), ("Shift Enter", "New line"),
        ("Esc", "Stop the agent"), ("Shift Tab", "Go from the message box to a question that waits"), ("Ctrl M", "Choose a model"), ("Ctrl T", "Next thinking level"), ("F2", "Rename the project or conversation that has the focus in the sidebar"), ("Alt ↑ ↓", "Move it"), ("Del", "Delete it"), ("F11", "Full screen on or off"), ("/", "Commands, at the start of a message"), ("@", "Mention a file"), ("!", "Run a shell command yourself"),
    ];
    public IReadOnlyList<ShortcutRow> ShortcutRows { get; } = [.. Shortcuts.Select(s => new ShortcutRow(OperatingSystem.IsMacOS() ? s.Keys.Replace("Ctrl", "⌘") : s.Keys, s.What))];
}

public sealed record ShortcutRow(string Keys, string What);
