using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

/// <summary>What to do right after the start.</summary>
sealed record InteractiveStart(string Version, IReadOnlyList<PromptInput> Prompts, IReadOnlyList<string> Warnings, bool Verbose = false);

/// <summary>
/// The terminal application. Everything here runs on the dispatcher's thread; work of the session runs in the background and reports
/// back through events.
/// </summary>
sealed partial class InteractiveApp
{
    readonly AgentRuntime _runtime;
    readonly InteractiveStart _start;
    readonly UiDispatcher _ui;
    readonly ITerminal _terminal;
    readonly Look _look = new();
    readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // From top to bottom. The document scrolls in fullscreen mode, the rest stays.
    readonly Container _header = new(), _chat = new(), _document, _pending = new(), _status = new(), _above = new(), _slot = new(), _below = new(), _footerSlot = new();
    TuiBase _tui = null!;
    PromptEditor _editor = null!;
    ScrollView? _scroll;
    readonly Footer _footer;
    Loader? _loader;
    TerminalColors? _colors;

    AssistantView? _answer;
    readonly Dictionary<string, ToolView> _tools = [];
    readonly List<BashView> _heldBash = [];
    BashView? _bash;
    IReadOnlyList<string> _steering = [], _followUps = [];
    readonly List<string> _submitting = [];
    string? _workingMessage;
    long _lastEscape, _lastClear;
    bool _leaving;

    AgentSession Session => _runtime.Session;
    Settings Settings => Session.Settings;

    InteractiveApp(AgentRuntime runtime, InteractiveStart start, UiDispatcher ui, ITerminal terminal)
    {
        (_runtime, _start, _ui, _terminal) = (runtime, start, ui, terminal);
        _document = new(_header, _chat);
        _footer = new(this);
        _footerSlot.AddChild(_footer);
    }

    public static async Task RunAsync(AgentRuntime runtime, InteractiveStart start)
    {
        using var ui = new UiDispatcher();
        var app = await ui.InvokeAsync(() => new InteractiveApp(runtime, start, ui, new ProcessTerminal(ui)));
        ui.UnhandledException += e => app.Error("Internal error: " + (AppPaths.EnvFlag("DEBUG") ? e.ToString() : e.Message));
        ui.Post(() => _ = app.StartAsync());
        _ = runtime.ShutdownRequested.ContinueWith(_ => ui.Post(() => _ = app.CloseAsync()), TaskScheduler.Default);
        s_running = app;
        await app._closed.Task;
        s_running = null;
    }

    static volatile InteractiveApp? s_running;
    /// <summary>Asks whether to trust a project, in the application when it runs already.</summary>
    public static async Task<bool> AskTrustAsync(AgentServices services, Settings settings, string cwd)
    {
        if (s_running is not { } app) return await StartDialogs.TrustAsync(services, settings, cwd);
        var c = await await app._ui.InvokeAsync(() => app.PickAsync(TrustPrompt.Question(app._look, cwd), TrustPrompt.Choices(cwd, true)));
        return c is not null && TrustPrompt.Save(new(services.AgentDir), cwd, c.Id);
    }

    // ---- Start and end ----

    async Task StartAsync()
    {
        try
        {
            _look.Read(Settings);
            _look.Transform = t => Session.Extensions.TransformMarkdown(t);
            var problems = AppKeys.Load(_runtime.Services.AgentDir);
            Mount(Settings.Str("tuiMode", "fullscreen") != "regular");
            _runtime.UI = this;
            _runtime.Subscribe(OnEvent);
            _runtime.SessionChanged += s => _ui.Post(() => OnSessionChanged());
            _look.Theme.Current = ThemeChoice.Pick(Settings.Str("theme", "system"), Session.Resources.Themes, null);
            await ApplyThemeAsync();
            BuildHeader();
            foreach (var w in _start.Warnings.Concat(problems)) Warn(w);
            RebuildChat();
            await Task.Run(_runtime.StartAsync);
            RefreshCommands(); BuildHeader(); UpdateTitle(); UpdateBorder();
            if (Session.TakeStartNotice() is { } notice) Warn(notice);
            if (_runtime.Services.Models.Available.Count == 0 && Session.Model is null) Warn("No models available. Use /login to sign in to a provider or enter an API key.");
            foreach (var p in _start.Prompts) await SubmitAsync(p.Text, p.Images, MessageDelivery.FollowUp);
            _ = BackgroundAsync();
        }
        catch (Exception e) { Error(e.Message); }
    }

    async Task BackgroundAsync()
    {
        Installation.Current?.TakeResult();
        if (AppPaths.Offline) return;
        var models = _runtime.Services.Models;
        await Task.Run(async () => { try { await models.RefreshAsync(models.ProviderIds.Where(models.HasAuth).ToList()); } catch (Exception e) when (e is HttpRequestException or IOException or ProviderException or OperationCanceledException) { } });
        if (!Updates.Automatic(Settings.Get)) return;
        try
        {
            if (await Task.Run(() => Updates.CheckAsync(_start.Version, Updates.Previews(Settings.Get, _start.Version))) is { } r)
                Add(new Note(_look, () => _look.Fg("warning", _look.Bold("Update available: ")) + $"{r.Version} (this is {_start.Version})\n" + _look.Muted(Installation.Current is null ? r.Url : $"Close TauSharp and run: tau update\n{r.Url}")));
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException) { }
    }

    /// <summary>Creates the renderer and mounts the components. Also switches between fullscreen and regular mode.</summary>
    void Mount(bool fullscreen)
    {
        var text = _editor?.GetExpandedText();
        if (_tui is not null) { StopLoader(); _tui.Stop(preserveScreen: true); }
        var s = Settings; var cursor = s.Bool("showHardwareCursor");
        TerminalCapabilities.SetOverrides(
            s.Get("terminal.images") switch { null => null, var n when n.Str() == "kitty" => ImageProtocol.Kitty, var n when n.Str() == "iterm2" => ImageProtocol.ITerm2, var n when n.Bool() == false => ImageProtocol.None, _ => null },
            s.Get("terminal.trueColor").Bool(), s.Get("terminal.hyperlinks").Bool());
        _scroll = null;
        if (fullscreen)
        {
            var tui = new AltScreenTui(_terminal, _ui, new()
            {
                WheelScrollLines = s.Get("fullscreenWheelScrollLines").Int() is { } n ? Math.Clamp(n, 1, 100) : OperatingSystem.IsMacOS() ? 1 : null,
                SearchMatchStyle = t => _look.Theme.Bg("searchMatchBg", _look.Fg("searchMatchText", t)), SearchCurrentMatchStyle = t => $"\x1b[7m{t}\x1b[27m", SearchButtonStyle = (t, over) => over ? _look.Accent(t) : _look.Muted(t),
                ScrollToEndIndicator = () => _look.Theme.Bg("selectedBg", $" ↓ {AppKeys.Text(TuiKeybindings.AltScreenBottom)} "), OpenUrl = u => { if (!OpenUrl(u)) Status("Could not open " + u); },
                OnRightClickPaste = () => _ = PasteAsync(false), CopyOnSelect = s.Bool("fullscreenCopyOnSelect", true), CopySelection = t => Clipboard.CopyAsync(t, _terminal.Write),
            }, cursor);
            _scroll = new(_document, new() { FollowEnd = true, Primary = true, Scrollbar = Scrollbar(), ScrollbarTrackStyle = _look.Fg("scrollbarTrack"), ScrollbarThumbStyle = _look.Fg("scrollbarThumb") });
            var dock = new VStack(new StackEntry[] { new(_pending), new(_status), new(_above), new(_slot, MinSize: 3), new(_below), new(_footerSlot) });
            tui.LayoutRoot = new VStack(new StackEntry[] { new(_scroll, Basis: 0, Grow: 1, MinSize: 1), new(dock, MinSize: 1) });
            _tui = tui;
        }
        else
        {
            _tui = new MainScreenTui(_terminal, _ui, cursor);
            foreach (var c in new IComponent[] { _document, _pending, _status, _above, _slot, _below, _footerSlot }) _tui.AddChild(c);
        }
        _tui.ClearOnShrink = s.Bool("terminal.clearOnShrink", AppPaths.EnvFlag("CLEAR_ON_SHRINK"));
        _tui.OnDebug = () => WriteDebug();
        if (!OperatingSystem.IsWindows()) _tui.SetSuspendHandler(Suspend);
        _tui.ColorSchemeChanged += scheme => _ = ApplyThemeAsync();

        _tui.AddInputListener(k => _keyHandlers.ToArray().Any(h => h(k)));
        BuildEditor(text);
        RefreshCommands();
        ShowTop();
        _tui.Start();
        _tui.SetColorSchemeNotifications(true);
        if (Session.IsStreaming) StartLoader();
    }

    /// <summary>Creates the prompt editor, which an extension may have replaced.</summary>
    void BuildEditor(string? text)
    {
        var s = Settings;
        var context = new PromptEditorContext(_tui, new() { Border = _look.Fg("borderMuted"), SelectList = _look.SelectList }, new() { PaddingX = Math.Clamp(s.Int("editorPaddingX", 0), 0, 3), AutocompleteMaxVisible = s.Int("autocompleteMaxVisible", 5) }, _look.Theme, OnEditorKey);
        PromptEditor? own = null;
        try { own = _editorFactory?.Invoke(context); } catch (Exception e) { _editorFactory = null; Error("An extension's editor failed: " + e.Message); }
        _editor = own ?? new(context);
        _editor.OnSubmit = t => _ = OnSubmitAsync(t); _editor.OnChange = _ => UpdateBorder();
        if (text is not null) _editor.SetText(text);
        foreach (var u in Session.UserMessages.Take(100)) _editor.AddToHistory(u.Text);
    }

    ScrollbarMode Scrollbar() => Settings.Str("fullscreenScrollbar", "auto") switch { "always" => ScrollbarMode.Always, "hidden" => ScrollbarMode.Hidden, _ => ScrollbarMode.Auto };

    async Task ApplyThemeAsync()
    {
        var setting = Settings.Str("theme", "system");
        if (setting == "system" || setting.Contains('/')) _colors = await _tui.QueryTerminalColorsAsync(TimeSpan.FromMilliseconds(150), late => { _colors = late; SetTheme(setting); });
        SetTheme(setting);
    }
    void SetTheme(string setting)
    {
        if (setting != "system" && !setting.Contains('/') && Session.Resources.Themes.All(t => t.Name != setting)) Warn($"Theme \"{setting}\" not found");
        _look.Theme.Current = ThemeChoice.Pick(setting, Session.Resources.Themes, _colors);
        _look.Theme.Current.TrueColor = TerminalCapabilities.Current.TrueColor;
        _tui.Invalidate(); UpdateBorder();
        _tui.RequestRender();
    }

    async Task CloseAsync()
    {
        if (_leaving) return;
        _leaving = true;
        StopLoader();
        _terminal.SetProgress(false);
        try { await _terminal.DrainInputAsync(); } catch (IOException) { }
        var (file, id) = (Session.SessionFile, Session.SessionId);
        _tui.Stop(preserveScreen: _scroll is not null && Settings.Str("fullscreenExitOutput", "transcript") == "resume-hint");
        try { await Task.Run(async () => { await Session.AbortAsync(); await _runtime.DisposeAsync(); }).WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
        if (file is not null && File.Exists(file)) Console.WriteLine(_look.Dim($"To continue this session: {AppPaths.AppName} --session {id}"));
        _closed.TrySetResult();
    }

    [LibraryImport("libc", EntryPoint = "kill")] private static partial int SendSignal(int pid, int signal);
    void Suspend()
    {
        if (OperatingSystem.IsWindows()) return;
        _tui.Stop(preserveScreen: true);
        SendSignal(0, OperatingSystem.IsMacOS() ? 18 : 20); // SIGTSTP for the whole job. The next line runs after the shell continues it.
        _tui.Start(); _tui.RequestFullRender();
    }

    // ---- Helpers ----

    void Add(IComponent c) { _chat.AddChild(c); _tui.RequestRender(); }
    public void Error(string message) => _ui.Run(() => Add(new Note(_look, () => _look.Lines("error", "Error: " + message))));
    void Warn(string message) => Add(new Note(_look, () => _look.Lines("warning", "Warning: " + message)));

    Note? _lastStatus; string _statusText = "";
    /// <summary>A short remark. Several in a row replace each other.</summary>
    void Status(string text)
    {
        _statusText = text;
        if (_lastStatus is not null && _chat.Children.LastOrDefault() == _lastStatus) { _lastStatus.Refresh(); _tui.RequestRender(); }
        else Add(_lastStatus = new(_look, () => _look.Dim(_statusText)));
    }

    /// <summary>Runs work of the session in the background and shows its errors.</summary>
    async Task Work(Func<Task> work)
    {
        try { await Task.Run(work); }
        catch (OperationCanceledException) { }
        catch (Exception e) { Error(AppPaths.EnvFlag("DEBUG") ? e.ToString() : e.Message); }
    }

    void StartLoader(string? message = null)
    {
        StopLoader();
        _status.AddChild(_loader = new(_tui, _look.Fg("accent"), _look.Fg("muted"), message ?? _workingMessage ?? "Working...", message is null ? _indicator : null));
        if (message is null && !_workingVisible) _status.Clear();
        if (Settings.Bool("terminal.showTerminalProgress")) _terminal.SetProgress(true);
    }
    void StopLoader()
    {
        _loader?.Dispose(); _loader = null; _status.Clear();
        _terminal.SetProgress(false);
        _tui.RequestRender();
    }
    void Working(string message) { if (_loader is null) StartLoader(message); else _loader.SetMessage(message); }

    void UpdateTitle()
    {
        var name = Session.Name; var dir = Path.GetFileName(Path.TrimEndingDirectorySeparator(Session.Cwd));
        _terminal.SetTitle($"τ {(name is null ? dir : $"{name} - {dir}")}");
    }

    void UpdateBorder()
    {
        if (_editor is null) return;
        var color = _editor.GetText().TrimStart().StartsWith('!') ? "bashMode" : "thinking" + Session.ThinkingLevel;
        _editor.BorderColor = _look.Fg(color);
    }

    // ---- Header ----

    void BuildHeader()
    {
        _header.Clear();
        var quiet = Settings.Get("quietStartup");
        if (quiet.Bool() == true && !_start.Verbose) return;
        _header.AddChild(new HeaderView(_look, _start.Version, quiet.Str() == "header" ? null : Resources));
        if (quiet.Str() == "header") return;
        var problems = Session.Resources.Diagnostics.Concat(Session.Extensions.Errors).ToList();
        if (problems.Count > 0) _header.AddChild(new Note(_look, () => string.Join('\n', problems.Select(d => _look.Fg(d.IsError ? "error" : "warning", d.ToString())))));
    }

    IEnumerable<(string Title, IReadOnlyList<(string Name, string Detail)> Items)> Resources()
    {
        var s = Session; var r = s.Resources;
        if (s.ScopedModels.Count > 0) yield return ("Model scope", [.. s.ScopedModels.Select(m => (m.Model.Id + (m.Thinking is { } t ? ":" + t.Wire() : ""), m.Model.Key))]);
        yield return ("Context", [.. r.ContextFiles.Select(f => (AppPaths.Display(f.Path, s.Cwd), f.Path))]);
        yield return ("Skills", [.. r.Skills.Select(x => (x.Name, AppPaths.Display(x.FilePath)))]);
        yield return ("Prompts", [.. r.Prompts.Select(x => ("/" + x.Name, AppPaths.Display(x.FilePath)))]);
        yield return ("Extensions", [.. s.Extensions.Extensions.Where(e => e.Factory.Path is not null).Select(e => (e.Name, AppPaths.Display(e.Factory.Path!)))]);
        yield return ("Themes", [.. r.Themes.Where(t => t.FilePath is not null).Select(t => (t.Name, AppPaths.Display(t.FilePath!)))]);
    }

    // ---- Transcript ----

    void OnSessionChanged()
    {
        _look.Read(Settings);
        _bash = null; _heldBash.Clear(); _steering = _followUps = []; _answer = null; _tools.Clear(); _workingMessage = null;
        foreach (var key in _statuses.Keys.ToList()) _statuses.Remove(key);
        ClearWidgets(); ResetTerminalUI();
        StopLoader(); RebuildChat(); BuildHeader(); RefreshCommands(); UpdatePending(); UpdateTitle(); UpdateBorder(); _footer.Changed();
    }

    /// <summary>Draws the conversation from the session.</summary>
    void RebuildChat()
    {
        _chat.Clear(); _tools.Clear(); _answer = null; _lastStatus = null;
        var entries = Session.Store.Project();
        // A long conversation starts with its end. The rest follows when the user scrolls up. The terminal's own scrollback needs everything at once.
        var first = _scroll is not { IsFollowingEnd: true } || entries.Count <= RecentEntries * 2 ? 0 : entries.FindLastIndex(entries.Count - RecentEntries, e => e.Messages is [UserMessage]);
        if (_scroll is not null) _scroll.LoadEarlier = first > 0 ? () => AddEarlier(entries[..first]) : null;
        AddEntries(first > 0 ? entries[first..] : entries);
        // A run may still be going on, for example after a mode switch; its open calls are not finished.
        if (!Session.IsStreaming) EndOpenCalls();
        _footer.Changed(); _tui.RequestRender();
    }
    const int RecentEntries = 60;

    void AddEntries(List<ProjectedEntry> entries)
    {
        foreach (var (e, messages) in entries)
        {
            foreach (var m in messages) AddMessage(m);
            if (e.Type == "custom") AddEntry(e);
        }
    }

    void EndOpenCalls() { foreach (var t in _tools.Values.Where(t => !t.IsDone)) t.Set(ToolResult.Error("No result"), false); }

    /// <summary>Puts older entries above what the transcript shows now.</summary>
    void AddEarlier(List<ProjectedEntry> entries)
    {
        var (shown, tools, answer, status) = (_chat.Children.ToList(), _tools.ToList(), _answer, _lastStatus);
        _chat.Clear(); _tools.Clear(); _answer = null;
        AddEntries(entries);
        EndOpenCalls();
        foreach (var c in shown) _chat.AddChild(c);
        foreach (var (id, view) in tools) _tools[id] = view;
        (_answer, _lastStatus) = (answer, status);
    }

    void AddEntry(SessionEntry e)
    {
        if (e["customType"] is { } type && Session.Extensions.EntryRenderer(type) is { } render) Add(new EntryView(_look, e.Raw["data"], render));
    }

    void AddMessage(Message m)
    {
        switch (m)
        {
            case UserMessage u: Add(new UserView(_look, u.Content.PlainText(), u.Content.OfType<ImageContent>().Count())); break;
            case AssistantMessage a: ShowAnswer([.. a.Content], a.StopReason, a.ErrorMessage, a.StopReason is StopReason.Error or StopReason.Aborted); _answer = null; break;
            case ToolResultMessage t: if (_tools.TryGetValue(t.ToolCallId, out var v)) v.Set(new() { Content = t.Content, Details = t.Details, IsError = t.IsError }, false, t.DurationMs); break;
            case BashExecutionMessage b: { var x = new BashView(_look, b.Command, b.ExcludeFromContext == true); x.Finish(b); Add(x); break; }
            case CustomMessage { Display: true } c: Add(new CustomView(_look, c, Session.Extensions.MessageRenderer(c.CustomType))); break;
            case CompactionSummaryMessage s: Add(new SummaryView(_look, "compaction", $"Compacted from {s.TokensBefore:N0} tokens", s.Summary)); break;
            case BranchSummaryMessage s: Add(new SummaryView(_look, "branch", "Branch summary", s.Summary)); break;
        }
    }

    ToolView Tool(string id, string name)
    {
        if (_tools.TryGetValue(id, out var v)) return v;
        var info = Session.AllTools.FirstOrDefault(t => t.Definition.Name == name);
        Add(v = _tools[id] = new(_look, name, info?.Definition, info is null || info.Source == "builtin", Session.Cwd, Session.Extensions.ToolRenderer(name)));
        return v;
    }

    void ShowAnswer(IReadOnlyList<ContentBlock> content, StopReason stop, string? error, bool failed)
    {
        if (_answer is null) Add(_answer = new(_look));
        _answer.Set(content, stop, error);
        foreach (var c in content.OfType<ToolCall>())
        {
            var v = Tool(c.Id, c.Name); v.SetArguments(c.Arguments);
            if (failed && !v.IsDone) v.Set(ToolResult.Error(stop == StopReason.Aborted ? "Operation aborted" : error ?? "Error"), false);
        }
        _tui.RequestRender();
    }

    // ---- Events ----

    // The newest state of the streaming answer. Deltas that arrive faster than the screen is drawn replace each other.
    AssistantMessage? _live; int _livePosted;

    void OnEvent(ExtensionEvent e)
    {
        if (e is MessageUpdateEvent u)
        {
            _live = u.Message;
            if (Interlocked.Exchange(ref _livePosted, 1) == 0) _ui.Schedule(TimeSpan.FromMilliseconds(30), () => { _livePosted = 0; if (_answer is not null && _live is { } m) ShowAnswer(Copy(m), StopReason.Pending, null, false); });
            return;
        }
        if (e is ProviderStreamEvent or ContextEvent) return;
        _ui.Post(() => { if (!_leaving) Handle(e); });
    }

    // The message grows on another thread. Its texts are replaced as a whole, so copying the blocks is enough.
    static IReadOnlyList<ContentBlock> Copy(AssistantMessage m)
    {
        for (var i = 0; ; i++)
            try { return [.. m.Content.ToArray().Select(c => c switch { TextContent t => new TextContent(t.Text), ThinkingContent t => new ThinkingContent { Thinking = t.Thinking }, ToolCall t => new ToolCall { Id = t.Id, Name = t.Name, Arguments = t.Arguments }, _ => c })]; }
            catch (Exception e) when (i < 5 && e is ArgumentException or InvalidOperationException) { }
    }

    void Handle(ExtensionEvent e)
    {
        switch (e)
        {
            case AgentStartEvent: StartLoader(); SetProgram(ProgramState.Working); break;
            case AgentSettledEvent s:
                StopLoader(); _live = null; _answer = null;
                foreach (var t in _tools.Values.Where(t => !t.IsDone)) t.Set(ToolResult.Error("No result"), false);
                foreach (var b in _heldBash) Add(b);
                _heldBash.Clear(); UpdatePending(); _footer.Changed(); SetProgram(s.Aborted ? ProgramState.Idle : ProgramState.Done);
                break;
            case MessageStartEvent { Message: AssistantMessage }: _live = null; _answer = null; ShowAnswer([], StopReason.Pending, null, false); break;
            case MessageStartEvent { Message: BashExecutionMessage b }:
                // The view that showed the output while the command ran becomes part of the transcript.
                if (_heldBash.Count > 0) { Add(_heldBash[0]); _heldBash.RemoveAt(0); UpdatePending(); } else if (_bash is null) AddMessage(b);
                break;
            case MessageStartEvent { Message: not ToolResultMessage and var m }: AddMessage(m); break;
            case MessageEndEvent { Message: AssistantMessage a }:
                _live = null; ShowAnswer([.. a.Content], a.StopReason, a.ErrorMessage, a.StopReason is StopReason.Error or StopReason.Aborted); _answer = null; NoticeCost(a); _footer.Changed(); break;
            case MessageEndEvent { Message: ToolResultMessage t }: AddMessage(t); _footer.Changed(); break;
            case ToolExecutionStartEvent t: if (_tools.TryGetValue(t.ToolCallId, out var started)) { started.SetArguments(t.Args); started.Start(); Tick(); } break;
            case ToolExecutionUpdateEvent t: if (_tools.TryGetValue(t.ToolCallId, out var running) && !running.IsDone) running.Set(t.Partial, true); break;
            case ToolExecutionEndEvent t: if (_tools.TryGetValue(t.ToolCallId, out var ended)) { t.Result.IsError |= t.IsError; ended.Set(t.Result, false, t.DurationMs); } break;
            case QueueUpdateEvent q: (_steering, _followUps) = (q.Steering, q.FollowUp); UpdatePending(); break;
            case BashOutputEvent b: _bash?.Append(b.Chunk); break;
            case EntryAppendedEvent x: AddEntry(x.Entry); break;
            case NoticeEvent n: if (n.Level == NotifyLevel.Error) Error(n.Message); else if (n.Level == NotifyLevel.Warning) Warn(n.Message); else Status(n.Message); break;
            case CompactionStartEvent c: StartLoader((c.Reason switch { CompactionReason.Manual => "Compacting context", CompactionReason.Overflow => "Context overflow detected, compacting", _ => "Auto-compacting" }) + $"... ({AppKeys.Text("app.interrupt")} to cancel)"); break;
            case CompactionEndEvent c:
                if (Session.IsStreaming) StartLoader(); else StopLoader();
                if (c.Result is { } result)
                {
                    RebuildChat();
                    if (Settings.Bool("notices.compactionCosts") && result.Usage is { } cost) Status($"Compaction cost ${cost.Cost.Total:0.000}");
                }
                else if (c.Aborted) Status("Compaction cancelled"); else if (c.Error is not null && c.Reason != CompactionReason.Manual) Error("Compaction failed: " + c.Error);
                break;
            case RetryStartEvent r: _ = CountdownAsync(r); break;
            case RetryEndEvent r: _retry++; if (!r.Success && r.Error is not null) Error($"Retry failed after {r.Attempt} attempts: {r.Error}"); else if (Session.IsStreaming) StartLoader(); break;
            case SessionInfoChangedEvent: UpdateTitle(); _footer.Changed(); break;
            case SessionTreeEvent: RebuildChat(); break;
            case ModelSelectEvent or ThinkingLevelSelectEvent: UpdateBorder(); _footer.Changed(); break;
            case CapabilitiesChangedEvent: RefreshCommands(); break;
        }
        _tui.RequestRender();
    }

    int _retry;
    async Task CountdownAsync(RetryStartEvent r)
    {
        var mine = ++_retry; var until = Environment.TickCount64 + (long)r.Delay.TotalMilliseconds;
        while (mine == _retry && Session.IsRetrying && Environment.TickCount64 is var now && now < until)
        {
            Working($"Retrying ({r.Attempt}/{r.MaxAttempts}) in {(until - now + 999) / 1000}s... ({AppKeys.Text("app.interrupt")} to cancel)");
            await Task.Delay(500);
        }
        if (mine == _retry && _loader is not null) Working(_workingMessage ?? "Working...");
    }

    bool _ticking;
    async void Tick()
    {
        if (_ticking) return;
        _ticking = true;
        while (!_leaving && _tools.Values.Any(t => t.HasClock)) { foreach (var t in _tools.Values.Where(t => t.HasClock)) t.Refresh(); _tui.RequestRender(); await Task.Delay(1000); }
        _ticking = false;
    }

    void SetProgram(ProgramState state) => _terminal.SetProgramStatus(new(state, AppPaths.AppName));

    long _lastPrompt;
    void NoticeCost(AssistantMessage a)
    {
        var prompt = a.Usage.Input + a.Usage.CacheRead + a.Usage.CacheWrite;
        if (prompt == 0) return;
        var missed = Math.Min(_lastPrompt, prompt) - a.Usage.CacheRead;
        if (_lastPrompt > 20_000 && a.Usage.CacheRead + a.Usage.CacheWrite > 0 && missed > _lastPrompt / 2 && Settings.Bool("notices.cacheMisses")) Status($"Cache miss: {Look.Tokens(missed)} tokens were billed again");
        _lastPrompt = prompt;
    }

    // ---- Input ----

    void UpdatePending()
    {
        _pending.Clear();
        foreach (var b in _heldBash) _pending.AddChild(b);
        var lines = _submitting.Select(t => "Waiting: " + t).Concat(_steering.Select(t => "Steering: " + t)).Concat(_followUps.Select(t => "Follow-up: " + t)).ToList();
        if (lines.Count > 0)
        {
            _pending.AddChild(new Spacer(1));
            foreach (var l in lines) _pending.AddChild(new TruncatedText(_look.Dim(l.ReplaceLineEndings(" ")), 1));
            if (_steering.Count + _followUps.Count > 0) _pending.AddChild(new TruncatedText(_look.Dim($"↳ {AppKeys.Text("app.message.dequeue")} to edit all queued messages"), 1));
        }
        _tui.RequestRender();
    }

    async Task OnSubmitAsync(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        _editor.AddToHistory(text);
        try { if (text.StartsWith('/') && await CommandAsync(text)) return; }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { Error(e.Message); return; }
        if (text.StartsWith('!') && text.TrimStart('!').Trim() is { Length: > 0 } command) { await RunBashAsync(command, text.StartsWith("!!")); return; }
        await SubmitAsync(text, [], MessageDelivery.Steer);
    }

    async Task SubmitAsync(string text, IReadOnlyList<ImageContent> images, MessageDelivery delivery)
    {
        _scroll?.ScrollToEnd();
        // While a compaction runs, the message waits. It shows until the session has taken it.
        var waiting = Session.IsCompacting;
        if (waiting) { _submitting.Add(text); UpdatePending(); }
        var accepted = false;
        void Taken() { accepted = true; if (waiting) _ui.Post(() => { _submitting.Remove(text); UpdatePending(); }); }
        try { await Task.Run(() => Session.SubmitAsync(text, images, delivery, "interactive", _ => Taken())); }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Error(e.Message);
            if (!accepted) { if (waiting) { _submitting.Remove(text); UpdatePending(); } if (_editor.GetText().Length == 0) _editor.SetText(text); }
        }
    }

    async Task RunBashAsync(string command, bool exclude)
    {
        if (Session.IsBashRunning) { Warn($"A command is already running. Press {AppKeys.Text("app.interrupt")} to cancel it first."); _editor.SetText((exclude ? "!!" : "!") + command); return; }
        var view = _bash = new(_look, command, exclude);
        if (Session.IsStreaming) { _heldBash.Add(view); UpdatePending(); } else Add(view);
        try { view.Finish(await Task.Run(() => Session.ExecuteBashAsync(command, exclude))); }
        catch (Exception e) { view.Finish(new() { Command = command, Output = e.Message, ExitCode = 1 }); }
        await Task.Yield(); // The event of the finished message comes first.
        _bash = null; _footer.Changed(); _tui.RequestRender();
    }

    int RestoreQueue()
    {
        var (a, b) = Session.ClearQueue();
        string[] all = [.. a, .. b];
        if (all.Length > 0) _editor.SetText(string.Join("\n\n", all.Append(_editor.GetExpandedText()).Where(t => t.Trim().Length > 0)));
        return all.Length;
    }

    /// <summary>Keys of the application, before the editor sees them.</summary>
    internal bool OnEditorKey(KeyEvent k)
    {
        if (k.IsPaste) return false;
        var empty = _editor.GetText().Length == 0;
        if (Session.Extensions.Shortcuts.Values.FirstOrDefault(s => k.Matches(s.Key)) is { } shortcut) _ = Work(() => shortcut.Handler(Session.Extensions.Context));
        else if (k.Is("app.clipboard.pasteImage")) _ = PasteAsync(true);
        else if (k.Is("app.interrupt")) return !_editor.IsShowingAutocomplete && Interrupt();
        else if (k.Is("app.clear") && (_tui as AltScreenTui)?.HasSelection != true)
        {
            var now = Environment.TickCount64;
            if (now - _lastClear < 500) _ = CloseAsync(); else { _editor.SetText(""); _lastClear = now; }
        }
        else if (empty && k.Is("app.exit")) _ = CloseAsync();
        else if (k.Is("app.suspend")) Suspend();
        else if (k.Is("app.thinking.cycle")) Status(Session.CycleThinking() is { } l ? $"Thinking level: {l.Wire()}" : "Current model does not support thinking");
        else if (k.Is("app.model.cycleForward")) _ = CycleModelAsync(1);
        else if (k.Is("app.model.cycleBackward")) _ = CycleModelAsync(-1);
        else if (k.Is("app.model.select")) _ = Run(() => ModelCommand(""));
        else if (k.Is("app.tools.expand")) { _look.Expanded = !_look.Expanded; Everything(); }
        else if (k.Is("app.thinking.toggle")) { _look.HideThinking = !_look.HideThinking; Settings.Set("hideThinkingBlock", _look.HideThinking); foreach (var a in _chat.Children.OfType<AssistantView>()) a.ShowThinking(); Status("Thinking blocks: " + (_look.HideThinking ? "hidden" : "visible")); }
        else if (k.Is("app.editor.external")) _ = ExternalAsync();
        else if (k.Is("app.message.copy")) _ = Run(CopyCommand);
        else if (k.Is("app.message.followUp")) _ = FollowUpAsync();
        else if (k.Is("app.message.dequeue")) { var n = RestoreQueue(); Status(n == 0 ? "No queued messages to restore" : $"Restored {n} queued message{(n == 1 ? "" : "s")} to editor"); }
        else if (k.Is("app.session.new")) _ = Run(NewCommand);
        else if (k.Is("app.session.tree")) _ = Run(() => TreeCommand(null));
        else if (k.Is("app.session.fork")) _ = Run(ForkCommand);
        else if (k.Is("app.session.resume")) _ = Run(ResumeCommand);
        else return false;
        return true;
    }

    void Everything() { foreach (var v in _chat.Children.Concat(_header.Children).Concat(_heldBash).OfType<View>()) v.Reset(); _tui.RequestRender(); }

    bool Interrupt()
    {
        if (Session.IsStreaming) { RestoreQueue(); _ = Work(Session.AbortAsync); }
        else if (Session.IsCompacting) _ = Work(Session.AbortAsync);
        else if (Session.IsBashRunning) Session.AbortBash();
        else if (_editor.GetText().TrimStart().StartsWith('!')) _editor.SetText("");
        else if (_editor.GetText().Trim().Length == 0)
        {
            var action = Settings.Str("doubleEscapeAction", "tree"); var now = Environment.TickCount64;
            if (action == "none") return true;
            if (now - _lastEscape < 500) { _lastEscape = 0; _ = Run(action == "fork" ? ForkCommand : () => TreeCommand(null)); } else _lastEscape = now;
        }
        else return false;
        return true;
    }

    async Task FollowUpAsync()
    {
        var text = _editor.GetExpandedText().Trim();
        if (text.Length == 0) return;
        _editor.SetText("");
        if (!Session.IsStreaming) { await OnSubmitAsync(text); return; }
        _editor.AddToHistory(text);
        await SubmitAsync(text, [], MessageDelivery.FollowUp);
    }

    async Task PasteAsync(bool files)
    {
        try
        {
            if (files && await Task.Run(Clipboard.FilesAsync) is { Count: > 0 } paths) _editor.InsertText(string.Join(' ', paths.Select(p => p.Contains(' ') ? $"\"{p}\"" : p)) + " ");
            else if (await Task.Run(Clipboard.TextAsync) is { Length: > 0 } text) _tui.SendKey(KeyEvent.Paste(text));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error("Paste failed: " + e.Message); }
    }

    async Task CycleModelAsync(int step)
    {
        try { var m = await Task.Run(() => Session.CycleModelAsync(step)); Status(m is null ? (Session.ScopedModels.Count > 0 ? "Only one model in scope" : "Only one model available") : $"Switched to {m.Name}{(m.Reasoning ? $" (thinking: {Session.ThinkingLevel.Wire()})" : "")}"); }
        catch (Exception e) { Error(e.Message); }
    }

    async Task ExternalAsync() { if (await EditExternallyAsync(_editor.GetExpandedText()) is { } t) _editor.SetText(t); }

    /// <summary>Lets the user edit text in another program. Null when that failed.</summary>
    async Task<string?> EditExternallyAsync(string text)
    {
        static string? Env(string n) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } v ? v : null;
        var command = Settings.Str("externalEditor") ?? Env("VISUAL") ?? Env("EDITOR") ?? (OperatingSystem.IsWindows() ? "notepad" : "nano");
        var file = Path.Combine(Path.GetTempPath(), $"tausharp-editor-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(file, text);
        _tui.Stop(preserveScreen: true);
        string? problem = null;
        try
        {
            var parts = PromptTemplates.SplitArgs(command); // A path with spaces has to be in quotes.
            var start = new System.Diagnostics.ProcessStartInfo(parts[0]) { UseShellExecute = false }; foreach (var a in parts.Skip(1).Append(file)) start.ArgumentList.Add(a);
            // "code" and others are scripts on Windows, which only the shell can start.
            if (OperatingSystem.IsWindows() && !parts[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && parts[0] != "notepad") { start = new("cmd.exe") { UseShellExecute = false }; foreach (var a in new[] { "/c" }.Concat(parts).Append(file)) start.ArgumentList.Add(a); }
            using var p = System.Diagnostics.Process.Start(start)!;
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) problem = $"{parts[0]} ended with code {p.ExitCode}";
            else return (await File.ReadAllTextAsync(file)).ReplaceLineEndings("\n").TrimEnd('\n');
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { problem = $"Could not start {command}: {e.Message}. Set \"externalEditor\" in settings.json."; }
        finally { try { File.Delete(file); } catch (IOException) { } _tui.Start(); _tui.RequestFullRender(); if (problem is not null) Warn(problem); }
        return null;
    }

    void WriteDebug()
    {
        var file = Path.Combine(_runtime.Services.AgentDir, "debug.log");
        File.WriteAllText(file, $"{DateTime.Now:O} {_terminal.Columns}x{_terminal.Rows}\n" + string.Join('\n', _document.Render(_terminal.Columns).Select(l => System.Text.Json.JsonSerializer.Serialize(l))) + "\n\n" + string.Join('\n', Session.Messages.Select(m => Json.ToNode(m)?.ToJsonString())));
        Status("Wrote " + AppPaths.Display(file));
    }
}

/// <summary>The prompt editor, which offers its keys to the application first.</summary>
/// <summary>Name, version, keys and what was loaded.</summary>
sealed class HeaderView(Look look, string version, Func<IEnumerable<(string Title, IReadOnlyList<(string Name, string Detail)> Items)>>? resources) : View(look)
{
    protected override bool CanExpand => true;
    protected override IComponent? Build()
    {
        string K(string id, string t) => Look.Hint(id, t); string name = Look.Bold(Look.Accent("τ TauSharp")) + " " + Look.Dim("v" + version);
        var help = Expanded
            ? string.Join('\n', K("app.interrupt", "to interrupt"), K("app.clear", "to clear, twice to exit"), K("app.exit", "to exit (empty)"), K("app.thinking.cycle", "to cycle thinking level"), Look.Key($"{AppKeys.Text("app.model.cycleForward")}/{AppKeys.Text("app.model.cycleBackward")}", "to cycle models"),
                K("app.model.select", "to select model"), K("app.tools.expand", "to expand tools"), K("app.thinking.toggle", "to expand thinking"), K("app.editor.external", "for external editor"), Look.Key("/", "for commands"), Look.Key("@", "for files"), Look.Key("!", "to run a shell command"), Look.Key("!!", "to run a shell command that the model does not see"),
                K("app.message.followUp", "to queue follow-up"), K("app.message.dequeue", "to edit all queued messages"), K("app.clipboard.pasteImage", "to paste files, images or text"))
            : string.Join(Look.Muted(" · "), K("app.interrupt", "interrupt"), Look.Key($"{AppKeys.Text("app.clear")}/{AppKeys.Text("app.exit")}", "clear/exit"), Look.Key("/", "commands"), Look.Key("!", "shell"), K("app.tools.expand", "more"));
        var parts = new List<IComponent?> { new Spacer(1), new Text(name + "\n" + help, 1, 0) };
        foreach (var (title, items) in resources?.Invoke() ?? [])
            if (items.Count > 0) parts.Add(new Text("\n" + Look.Fg("mdHeading", $"[{title}]") + "\n" + (Expanded ? string.Join('\n', items.Select(i => Look.Dim("  " + i.Detail))) : Look.Dim("  " + string.Join(", ", items.Select(i => i.Name)))), 1, 0));
        return Stack(parts);
    }
}
