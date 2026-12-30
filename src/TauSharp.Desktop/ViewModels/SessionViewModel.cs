using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Extensibility;
using TauSharp.Projects;

namespace TauSharp.Desktop.ViewModels;

public sealed record Attachment(string Name, ImageContent Content, Bitmap Preview, IRelayCommand Remove);
public sealed record Completion(string Label, string? Detail, string Insert, string Icon);
public sealed record QueuedText(string Text);

public sealed partial class ChangedFile(string path, string shown) : ObservableObject
{
    public string Path => path;
    public string Name => System.IO.Path.GetFileName(path);
    public string Folder => System.IO.Path.GetDirectoryName(shown) ?? "";
    public ObservableCollection<string> Patches { get; } = [];
    [ObservableProperty] public partial int Added { get; set; }
    [ObservableProperty] public partial int Removed { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [RelayCommand] private void Toggle() => IsExpanded = !IsExpanded;
    /// <summary>For the viewer.</summary>
    public ResultFile File => new(path);
}

/// <summary>One conversation: the transcript, the message box and what the session changed.</summary>
public sealed partial class SessionViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IHarness _harness;
    private readonly ConcurrentQueue<Action> _incoming = new();
    private int _scheduled;
    private readonly Dictionary<string, ToolItem> _tools = [];
    private readonly Dictionary<int, TranscriptItem> _blocks = [];
    private readonly Dictionary<TranscriptItem, StringBuilder> _growing = [];
    private readonly List<TranscriptItem> _older = [];
    private RunTrace _run = new();
    private IDisposable? _subscription;
    private Task? _opening;
    private bool _wasNew = true, _quiet;

    /// <summary>Set for the coordinator of a project. The side panel shows the overview that opening a project prints, so that stays out of the transcript.</summary>
    public string? ProjectName { get; private set; }
    /// <summary>The full working folder of the project, shown under the heading. The project's own data stays in ~/.tausharp, not here.</summary>
    public string? ProjectFolder { get; private set; }
    public void ShowAsProject(string name, string? folder = null)
    {
        if (ProjectName == name && ProjectFolder == folder) return;
        _quiet |= ProjectName is null;
        ProjectName = Title = name;
        ProjectFolder = folder;
        OnPropertyChanged(nameof(Heading));
        OnPropertyChanged(nameof(Subheading));
    }
    /// <summary>A conversation that was started without a folder.</summary>
    public bool IsConversation { get; }
    public string NewTitle => IsConversation ? "New conversation" : "New session";
    public string Heading => ProjectName ?? (IsConversation ? "What do you want to talk about?" : $"What should happen in {FolderName}?");
    public string Subheading => ProjectName is null ? IsConversation ? "This conversation belongs to no project. Ask about any of your projects, or have something passed on to them." : Cwd : ProjectFolder is { Length: > 0 } folder ? $"Working folder: {folder}\nProject data is kept separately under ~/.tausharp/agent/projects, not in this folder. Describe the work; the coordinator splits it into threads that run side by side." : "Describe the work. The coordinator splits it into threads that run side by side.";

    public SessionViewModel(IHarness harness, string cwd, string? file, string title)
    {
        (_harness, Cwd, File, Title) = (harness, cwd, file, title);
        IsConversation = cwd == harness.Conversations.FilesDirectory;
        UI.Dialogs.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(NeedsYou)); OnPropertyChanged(nameof(CurrentDialog)); };
        UI.Notified += (level, text) => { if (level != NotifyLevel.Info || !_quiet) Items.Add(new NoticeItem(level, text)); };
        Items.CollectionChanged += (_, _) => { if (IsNew != _wasNew) { _wasNew = IsNew; OnPropertyChanged(nameof(IsNew)); } };
        Items.CollectionChanged += OnItemsChanged;
        UI.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(UI.WorkingMessage)) OnPropertyChanged(nameof(Doing)); };
        UI.EditorTextSet += text => Draft = text;
        UI.UrlRequested += url => UrlRequested?.Invoke(url);
    }

    public DesktopUI UI { get; } = new();
    public IConversation? Conversation { get; private set; }
    public string Cwd { get; }
    public string FolderName => IsConversation ? "" : System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Cwd)) is { Length: > 0 } n ? n : Cwd;
    public string? File { get; private set; }
    public bool IsNew => Items.Count == 0 && OlderCount == 0 && !(IsOpening && File is not null);

    /// <summary>A message for it is on its way, so another new session must not use this one.</summary>
    internal bool IsTaken { get; set; }

    /// <summary>The user completed it. The next message brings it back.</summary>
    [ObservableProperty] public partial bool IsArchived { get; set; }
    [ObservableProperty] public partial string Title { get; set; }
    public ObservableCollection<TranscriptItem> Items { get; } = [];
    public ObservableCollection<ChangedFile> Changes { get; } = [];
    public ObservableCollection<Attachment> Attachments { get; } = [];
    public ObservableCollection<QueuedText> Queue { get; } = [];
    public ObservableCollection<Completion> Completions { get; } = [];
    [ObservableProperty] public partial int CompletionIndex { get; set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))] public partial string Draft { get; set; } = "";
    [ObservableProperty] public partial int Caret { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Hint)), NotifyCanExecuteChangedFor(nameof(StopCommand))] public partial bool IsRunning { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsNew))] public partial bool IsOpening { get; set; }
    [ObservableProperty] public partial string? OpenError { get; set; }
    [ObservableProperty] public partial int OlderCount { get; set; }
    [ObservableProperty] public partial string ModelName { get; set; } = "Choose a model";
    [ObservableProperty] public partial string? ModelProvider { get; set; }
    [ObservableProperty] public partial bool HasModel { get; set; }
    [ObservableProperty] public partial string ThinkingName { get; set; } = "Off";
    [ObservableProperty] public partial IReadOnlyList<ThinkingLevel> ThinkingLevels { get; set; } = [];
    [ObservableProperty] public partial double ContextPercent { get; set; }
    [ObservableProperty] public partial string ContextText { get; set; } = "";
    [ObservableProperty] public partial string UsageText { get; set; } = "";
    [ObservableProperty] public partial string CostText { get; set; } = "";
    /// <summary>Where the cost comes from and what it leaves out.</summary>
    [ObservableProperty] public partial string? CostNote { get; set; }
    public ThreadUsage Used { get; private set; } = new(0, 0, 0, 0, 0, false);

    public static string InOut(ThreadUsage u) => $"{Tokens(u.Input + u.CacheRead + u.CacheWrite)} in, {Tokens(u.Output)} out";
    public static string Cost(ThreadUsage u) => u.Cost > 0 ? ProjectView.Money(u.Cost) : u.UnpricedTokens > 0 ? "Price unknown" : u.Total > 0 ? "Free" : "Nothing yet";
    public static string? Note(ThreadUsage u, bool subscription = false)
    {
        if (u.Cost == 0) return u.UnpricedTokens > 0 ? "The provider reports no cost, and no price is known for this model." : null;
        var source = subscription ? "At list prices. Your subscription may already cover it." : u.HasEstimates ? "Estimated from list prices, where the provider reports no cost." : "As reported by the provider.";
        return u.UnpricedTokens > 0 ? $"{source} {Tokens(u.UnpricedTokens)} tokens with an unknown price are not included." : source;
    }

    public bool NeedsYou => UI.Dialogs.Count > 0;
    public DialogViewModel? CurrentDialog => UI.Dialogs.FirstOrDefault();
    public string Hint => IsRunning ? "Add something while it works" : "Describe what to do";

    /// <summary>App-level commands typed as /name; returns false when the name is not one of them.</summary>
    public Func<SessionViewModel, string, string, bool>? AppCommand { get; set; }
    public IReadOnlyList<(string Name, string Description)> AppCommands { get; set; } = [];
    public event Action<string>? UrlRequested;
    /// <summary>The saved session changed: a new title, file or time.</summary>
    public event Action? Saved;
    /// <summary>The run ended by itself while the user may be looking elsewhere.</summary>
    public event Action<SessionViewModel>? Settled;

    // ---- Opening ----

    public Task OpenAsync() => _opening ??= OpenCoreAsync();

    /// <summary>The last run whose end was handled.</summary>
    private int _settled;

    private async Task OpenCoreAsync()
    {
        IsOpening = true;
        try
        {
            // Loading extensions can compile C#, so keep it off the UI thread.
            Conversation = await Task.Run(() => _harness.OpenAsync(Cwd, File, UI, cwd => UI.ConfirmAsync("Trust this folder?",
                $"{cwd}\n\nIts extensions, skills and settings can run code on your computer. Without trust, TauSharp opens the folder but ignores them.")));
            Conversation.SessionChanged += () => Dispatcher.UIThread.Post(Rebuild);
            Conversation.Noticed += (level, text) => Receive(() => { if (level != NotifyLevel.Info || !_quiet) Items.Add(new NoticeItem(level, text)); });
            Conversation.QueueChanged += texts => Receive(() => { Queue.Clear(); foreach (var t in texts) Queue.Add(new(t)); });
            _subscription = Conversation.Subscribe(OnEvent);
            Rebuild();
            // A message that waited is taken at once, and its answer can be done before anyone listens here.
            if (!IsRunning) OnSettled(Conversation.Runs);
        }
        catch (Exception e)
        {
            _harness.Log.Write(LogKind.Notice, e, "Opening a session");
            OpenError = e.Message;
            _opening = null;
        }
        finally { IsOpening = false; SendCommand.NotifyCanExecuteChanged(); }
    }

    [RelayCommand] private Task Retry() { OpenError = null; return OpenAsync(); }

    private void Rebuild()
    {
        if (Conversation is not { } c) return;
        // What is still queued belongs to the session as it was before.
        while (_incoming.TryDequeue(out _)) { }
        Changes.Clear(); _tools.Clear(); _blocks.Clear(); _growing.Clear();
        _run = new();
        var all = new List<TranscriptItem>();
        foreach (var e in c.Transcript)
            if (e.Message is { } m) AddMessage(m, all);
            else all.Add(new NoticeItem(NotifyLevel.Info, e.Note!));
        if (!c.Session.IsStreaming) AddResults(all);
        if (ProjectName is not null) all.RemoveRange(0, all.FindIndex(i => i is not NoticeItem { FromOutside: false }) is >= 0 and var n ? n : all.Count);
        ShowLatest(all);
        IsRunning = c.Session.IsStreaming;
        File = c.Session.SessionFile;
        if (ProjectName is { } project) Title = project;
        else if (c.Session.Name is { Length: > 0 } name) Title = name;
        else if (all.OfType<UserItem>().FirstOrDefault() is { } first) Title = ToolText.OneLine(first.Text);
        else Title = NewTitle;
        OnPropertyChanged(nameof(IsNew));
        foreach (var p in c.Problems) Items.Add(new NoticeItem(NotifyLevel.Warning, p));
        RefreshStatus();
        Saved?.Invoke();
    }

    /// <summary>Goes back to a message of the user and puts its text in the message box, in this session or in a copy.</summary>
    public async Task EditFromAsync(UserItem item, bool fork)
    {
        // Counted from the end, because older messages may not be loaded.
        var fromEnd = Items.OfType<UserItem>().Reverse().ToList().IndexOf(item);
        var points = Conversation!.History.Where(p => p.IsCurrentBranch).ToList();
        if (fromEnd < 0 || fromEnd >= points.Count) return;
        await GoToAsync(points[^(fromEnd + 1)].EntryId, fork);
    }

    public async Task GoToAsync(string entryId, bool fork)
    {
        if (IsRunning) { Items.Add(new NoticeItem(NotifyLevel.Warning, "Stop the agent first, then go back.")); return; }
        string? text = null;
        await RunAsync(async () => text = fork ? await Conversation!.ForkAsync(entryId) : await Conversation!.GoToAsync(entryId, false));
        if (text is not null) Draft = text;
    }

    private void AddMessage(Message message, ICollection<TranscriptItem> target)
    {
        switch (message)
        {
            case SystemMessage: break;
            case UserMessage u:
                AddResults(target);
                target.Add(new UserItem(u.Content.PlainText(), ResultFile.From(u.Content.OfType<ImageContent>(), "Image")));
                break;
            case AssistantMessage a:
                _run.Add(a);
                foreach (var block in a.Content)
                    switch (block)
                    {
                        case TextContent { Text: var t } when !string.IsNullOrWhiteSpace(t): target.Add(new TextItem(t)); break;
                        case ThinkingContent { Thinking: var t } when !string.IsNullOrWhiteSpace(t): target.Add(new ThinkingItem(t, false)); break;
                        case ToolCall call: target.Add(Tool(call.Id, call.Name, call.Arguments)); break;
                    }
                AddFailure(a, target);
                break;
            case ToolResultMessage r:
                _run.Add(r);
                if (_tools.TryGetValue(r.ToolCallId, out var tool)) { tool.SetResult(r.Content, r.Details, r.IsError, r.DurationMs); Track(tool); }
                break;
            default: if (Describe(message) is { } notice && !(_quiet && notice is NoticeItem { FromOutside: false })) { if (notice.StartsTurn) AddResults(target); target.Add(notice); } break;
        }
    }

    /// <summary>Puts what the run made below its answer.</summary>
    private void AddResults(ICollection<TranscriptItem> target)
    {
        if (_run.MayHaveFiles) target.Add(new FilesItem(_run, Cwd));
        _run = new();
    }

    /// <summary>Shows messages of roles that the harness adds, such as summaries and extension messages, from their JSON form.</summary>
    private TranscriptItem? Describe(Message message)
    {
        if (message.Role == "custom") return Conversation?.Describe(message) is { Length: > 0 } note
            ? new NoticeItem(NotifyLevel.Info, note) { FromOutside = message is CustomMessage m && Prompts.IsFromOutside(m.Content.PlainText()) } : null;
        var json = Json.ToNode(message);
        if (json.Get("command").Str() is { } command)
        {
            var shell = new ToolItem("", "bash", new() { ["command"] = command }, Environment.CurrentDirectory) { ByUser = true };
            shell.SetResult([new TextContent(json.Get("output").Str() ?? "")], null, json.Get("exitCode").Int() is not (null or 0), null);
            return shell;
        }
        var text = json.Get("summary").Str() ?? json.Get("content").Str() ?? string.Join('\n', (json.Get("content") as System.Text.Json.Nodes.JsonArray ?? []).Select(b => b.Get("text").Str()));
        if (string.IsNullOrWhiteSpace(text)) return null;
        return message.Role switch
        {
            "compactionSummary" => new NoticeItem(NotifyLevel.Info, "Earlier messages were summarized to free up context.", text),
            "branchSummary" => new NoticeItem(NotifyLevel.Info, "The other branch was summarized.", text),
            _ => null,
        };
    }

    private static void AddFailure(AssistantMessage a, ICollection<TranscriptItem> target)
    {
        if (a.StopReason == StopReason.Error) target.Add(new NoticeItem(NotifyLevel.Error, a.ErrorMessage ?? "The request failed."));
        else if (a.StopReason == StopReason.Aborted) target.Add(new NoticeItem(NotifyLevel.Info, "Stopped."));
        else if (a.StopReason == StopReason.Length) target.Add(new NoticeItem(NotifyLevel.Warning, "The reply was cut off at the output limit."));
    }

    private ToolItem Tool(string id, string name, System.Text.Json.Nodes.JsonObject args)
    {
        if (_tools.TryGetValue(id, out var known)) { known.SetArguments(args); return known; }
        return _tools[id] = new ToolItem(id, name, args, Cwd);
    }

    private void Track(ToolItem tool)
    {
        if (tool is not { ChangedFile: { } path, Patch: { } patch }) return;
        var file = Changes.FirstOrDefault(c => c.Path == path);
        if (file is null) Changes.Add(file = new(path, ToolText.Shorten(path, Cwd)));
        file.Patches.Add(patch);
        file.Added += tool.Added;
        file.Removed += tool.Removed;
    }

    private static Bitmap? ToBitmap(ImageContent image)
    {
        try { using var s = new MemoryStream(Convert.FromBase64String(image.Data)); return Bitmap.DecodeToWidth(s, 480); }
        catch (Exception) { return null; } // A format that Skia cannot read is left out of the preview only.
    }

    // ---- Events ----

    /// <summary>Runs an update on the UI thread. Updates are applied in batches, at most 25 times a second, so that fast streams stay smooth.</summary>
    private void Receive(Action update)
    {
        _incoming.Enqueue(update);
        if (Interlocked.Exchange(ref _scheduled, 1) == 0)
            // A timer belongs to the thread that makes it, and events arrive on other threads.
            Dispatcher.UIThread.Post(() => DispatcherTimer.RunOnce(Flush, TimeSpan.FromMilliseconds(40), DispatcherPriority.Background));
    }

    internal void Flush()
    {
        Volatile.Write(ref _scheduled, 0);
        while (_incoming.TryDequeue(out var update)) update();
        foreach (var (item, text) in _growing)
            if (item is TextItem t) t.Text = text.ToString();
            else if (item is ThinkingItem k) k.Text = text.ToString();
        _growing.Clear();
    }

    private void OnEvent(ExtensionEvent e)
    {
        // The live message changes on the stream's thread, so only the immutable parts of an event are used here.
        switch (e)
        {
            case AgentStartEvent: Receive(() => IsRunning = true); break;
            case AgentSettledEvent: var run = Conversation!.Runs; Receive(() => OnSettled(run)); break;
            case MessageStartEvent { Message: UserMessage u }: Receive(() => { AddMessage(u, Items); NameFrom(u); }); break;
            case MessageStartEvent { Message: AssistantMessage }: Receive(() => { _blocks.Clear(); }); break;
            case MessageStartEvent { Message: not (ToolResultMessage or SystemMessage) } m: Receive(() => AddMessage(m.Message, Items)); break;
            case MessageUpdateEvent { Delta: BlockStart s }:
                Receive(() => { if (s.T == "text_start") Begin(s.ContentIndex, new TextItem("")); else if (s.T == "thinking_start") Begin(s.ContentIndex, new ThinkingItem("", true)); });
                break;
            case MessageUpdateEvent { Delta: BlockDelta { T: "text_delta" or "thinking_delta" } d }:
                Receive(() => { if (_blocks.TryGetValue(d.ContentIndex, out var item)) Grow(item).Append(d.Delta); });
                break;
            case MessageUpdateEvent { Delta: BlockEnd { Block: ToolCall call } }:
                var args = (System.Text.Json.Nodes.JsonObject)call.Arguments.DeepClone();
                Receive(() => { if (!_tools.ContainsKey(call.Id)) Items.Add(Tool(call.Id, call.Name, args)); });
                break;
            case MessageUpdateEvent { Delta: BlockEnd end }:
                Receive(() => { if (_blocks.GetValueOrDefault(end.ContentIndex) is ThinkingItem t) t.IsRunning = false; });
                break;
            case MessageEndEvent { Message: AssistantMessage a }: Receive(() => { _run.Add(a); AddFailure(a, Items); RefreshStatus(); }); break;
            case MessageEndEvent { Message: ToolResultMessage r }: Receive(() => AddMessage(r, Items)); break;
            case ToolExecutionStartEvent t:
                var input = (System.Text.Json.Nodes.JsonObject)t.Args.DeepClone();
                Receive(() => { var known = _tools.ContainsKey(t.ToolCallId); var item = Tool(t.ToolCallId, t.ToolName, input); item.State = ToolState.Running; if (!known) Items.Add(item); });
                break;
            case ToolExecutionUpdateEvent t: Receive(() => { if (_tools.TryGetValue(t.ToolCallId, out var item) && item.IsRunning) item.SetPartial(t.Partial); }); break;
            case ModelSelectEvent or ThinkingLevelSelectEvent or SessionCompactEvent: Receive(RefreshStatus); break;
            case SessionInfoChangedEvent s: Receive(() => { if (s.Name is { Length: > 0 } && ProjectName is null) Title = s.Name; Saved?.Invoke(); }); break;
        }
    }

    private void Begin(int index, TranscriptItem item) { _blocks[index] = item; Items.Add(item); }

    private StringBuilder Grow(TranscriptItem item)
    {
        if (!_growing.TryGetValue(item, out var text)) _growing[item] = text = new(item is TextItem t ? t.Text : ((ThinkingItem)item).Text);
        return text;
    }

    private void NameFrom(UserMessage u)
    {
        if (Title == NewTitle) Title = ToolText.OneLine(u.Content.PlainText());
        OnPropertyChanged(nameof(IsNew));
        if (Conversation?.Session.SessionFile is { } f) File = f;
        Saved?.Invoke();
    }

    private void OnSettled(int run)
    {
        IsRunning = false;
        if (run <= _settled) return;
        _settled = run;
        foreach (var t in Items.OfType<ThinkingItem>()) t.IsRunning = false;
        AddResults(Items);
        RefreshStatus();
        Saved?.Invoke();
        Settled?.Invoke(this);
    }

    public void RefreshStatus()
    {
        if (Conversation?.Session is not { } s) return;
        HasModel = s.Model is not null;
        ModelName = s.Model is { } model ? Label(model, _harness.Models) : "Choose a model";
        ModelProvider = s.Model is { } used ? _harness.Models.ProviderName(used.Provider) : null;
        ThinkingLevels = s.Model?.SupportedThinkingLevels ?? [];
        ThinkingName = Name(s.ThinkingLevel);
        var context = s.GetContextUsage();
        ContextPercent = context?.Percent ?? 0;
        ContextText = context is { Tokens: { } t } ? $"{Tokens(t)} of {Tokens(context.ContextWindow)}" : "Not measured yet";
        var u = s.TotalUsage;
        Used = new(u.Input, u.Output, u.CacheRead, u.CacheWrite, (decimal)u.Cost.Total, u.HasEstimates, u.UnpricedTokens);
        UsageText = InOut(Used);
        CostText = Cost(Used);
        CostNote = Note(Used, s.Model is { } paid && _harness.Models.AuthSource(paid.Provider) == "OAuth" && _harness.Models.GetOAuth(paid.Provider)?.IsSubscription == true);
        SendCommand.NotifyCanExecuteChanged();
    }

    /// <summary>A model's name without its provider's, which some lists put in front ("DeepSeek: DeepSeek V3").</summary>
    public static string Label(Model model, ModelRegistry models)
    {
        var name = model.Name is { Length: > 0 } n ? n : model.Id;
        var prefix = models.ProviderName(model.Provider) + ":";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name[prefix.Length..].Trim() is { Length: > 0 } rest ? rest : name;
    }

    public static string Name(ThinkingLevel level) => level == ThinkingLevel.Xhigh ? "Extra high" : level.ToString();
    public static string Tokens(long n) => n >= 1_000_000 ? $"{n / 1e6:0.0}M" : n >= 1000 ? $"{n / 1000.0:0.#}k" : n.ToString();

    // ---- Message box ----

    private bool CanSend => Conversation is not null && (!string.IsNullOrWhiteSpace(Draft) || Attachments.Count > 0);

    /// <summary>Sends now. While the agent works, the text reaches it before its next step.</summary>
    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true)] private Task Send() => SubmitAsync(MessageDelivery.Steer);
    /// <summary>Sends after the agent has finished what it is doing.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)] private Task SendLater() => CanSend ? SubmitAsync(MessageDelivery.FollowUp) : Task.CompletedTask;

    private async Task SubmitAsync(MessageDelivery delivery)
    {
        var text = Draft.Trim();
        var images = Attachments.Select(a => a.Content).ToList();
        _quiet = false;
        if (text.StartsWith('/'))
        {
            var space = text.IndexOf(' ');
            var (name, rest) = space < 0 ? (text[1..], "") : (text[1..space], text[(space + 1)..].Trim());
            // The command must not take itself for a message that is not sent yet.
            Draft = "";
            if (AppCommand?.Invoke(this, name, rest) == true) return;
        }
        else if (!HasModel && !text.StartsWith('!')) { AppCommand?.Invoke(this, "login", ""); return; }
        Draft = "";
        Attachments.Clear();
        Completions.Clear();
        await RunAsync(() => text.StartsWith('!')
            ? Conversation!.RunShellAsync(text.TrimStart('!').Trim(), text.StartsWith("!!"))
            : Conversation!.SubmitAsync(text, images, delivery), text);
    }

    /// <summary>Commands that open something in this window, which nobody sees who writes from a phone.</summary>
    private static readonly string[] ForPhones = ["compact", "reload"];

    /// <summary>Sends a text that does not come from the message box here. Returns why it can't be sent, or null.</summary>
    public string? SendFromPhone(string text, MessageDelivery delivery)
    {
        text = text.Trim();
        if (Conversation is not { } c || text.Length == 0) return "The conversation is not open yet.";
        _quiet = false;
        if (text.StartsWith('/') && text[1..].Split((char[]?)null, 2) is [var name, .. var rest] && AppCommands.Any(a => a.Name == name) && !(name == "mcp" && rest is [{ Length: > 0 }]))
        {
            if (!ForPhones.Contains(name)) return $"/{name} only works on the computer.";
            AppCommand?.Invoke(this, name, rest.FirstOrDefault()?.Trim() ?? "");
            return null;
        }
        if (!HasModel && text[0] is not ('/' or '!')) return "Choose a model on the computer first.";
        _ = RunAsync(() => text.StartsWith('!') ? c.RunShellAsync(text.TrimStart('!').Trim(), text.StartsWith("!!")) : c.SubmitAsync(text, [], delivery));
        return null;
    }

    /// <summary>Stops the agent and returns the messages that still waited.</summary>
    public string? StopFromPhone()
    {
        if (Conversation is not { } c || !IsRunning) return null;
        var queued = c.ClearQueue();
        _ = RunAsync(() => c.Session.AbortAsync());
        return queued.Count > 0 ? string.Join("\n\n", queued) : null;
    }

    /// <summary>Runs a harness call off the UI thread and shows its failure in the transcript. The typed text returns to the box.</summary>
    public async Task RunAsync(Func<Task> action, string? draft = null)
    {
        try { await Task.Run(action); }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            _harness.Log.Write(LogKind.Notice, e, "In a session");
            Items.Add(new NoticeItem(NotifyLevel.Error, e.Message));
            if (draft is not null && Draft.Length == 0) Draft = draft;
        }
        RefreshStatus();
    }

    /// <summary>Takes screen, mouse and keyboard away from the agent. A command it runs with them ends first.</summary>
    [RelayCommand]
    private async Task EndComputerAccess()
    {
        if (Conversation is not { } c) return;
        if (IsRunning) await Stop();
        await RunAsync(() => c.SubmitAsync("/computer off", [], MessageDelivery.Steer));
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private async Task Stop()
    {
        // Give queued messages back instead of losing them.
        if (Conversation!.ClearQueue() is { Count: > 0 } queued) Draft = string.Join("\n\n", queued.Append(Draft).Where(t => t.Length > 0));
        await RunAsync(() => Conversation.Session.AbortAsync());
    }

    [RelayCommand] private void EditQueue() { if (Conversation?.ClearQueue() is { Count: > 0 } q) Draft = string.Join("\n\n", q.Append(Draft).Where(t => t.Length > 0)); }

    public Task SetModelAsync(Model model) => RunAsync(() => Conversation!.Session.SetModelAsync(model));
    [RelayCommand] private void SetThinking(ThinkingLevel level) { if (Conversation is null) return; Conversation.Session.ThinkingLevel = level; RefreshStatus(); }

    /// <summary>Attaches images, and mentions other files by path.</summary>
    public async Task AddFilesAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            var mime = System.IO.Path.GetExtension(path).ToLowerInvariant() switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", _ => null };
            if (mime is null) { Draft = (Draft.Length > 0 && !Draft.EndsWith(' ') ? Draft + " " : Draft) + "@" + ToolText.Shorten(path, Cwd) + " "; continue; }
            try { AddImage(System.IO.Path.GetFileName(path), await System.IO.File.ReadAllBytesAsync(path), mime); }
            catch (IOException e) { Items.Add(new NoticeItem(NotifyLevel.Error, $"{path} could not be read: {e.Message}")); }
        }
    }

    public void AddImage(string name, byte[] data, string mime)
    {
        var content = new ImageContent(Convert.ToBase64String(data), mime);
        if (ToBitmap(content) is not { } preview) { Items.Add(new NoticeItem(NotifyLevel.Error, $"{name} is not an image that TauSharp can read.")); return; }
        Attachment? added = null;
        added = new(name, content, preview, new RelayCommand(() => { Attachments.Remove(added!); SendCommand.NotifyCanExecuteChanged(); }));
        Attachments.Add(added);
        SendCommand.NotifyCanExecuteChanged();
    }

    // ---- Completion ----

    partial void OnDraftChanged(string value) => UI.TrackEditor(value);

    /// <summary>The word that is being completed: a /command at the start, or an @file anywhere.</summary>
    private (int Start, string Word)? Partial()
    {
        var caret = Math.Clamp(Caret, 0, Draft.Length);
        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(Draft[start - 1])) start--;
        if (start == caret) return null;
        var word = Draft[start..caret];
        return word[0] == '@' || word[0] == '/' && start == 0 ? (start, word) : null;
    }

    private int _completionRun;

    public async Task UpdateCompletionsAsync()
    {
        var run = ++_completionRun;
        if (Partial() is not { } part) { Completions.Clear(); return; }
        var query = part.Word[1..];
        List<Completion> found;
        if (part.Word[0] == '/')
            found = [.. AppCommands.Select(c => (c.Name, (string?)c.Description)).Concat((Conversation?.Commands ?? []).Select(c => (c.Name, c.Description)))
                .DistinctBy(c => c.Name).Where(c => c.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => c.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)).ThenBy(c => c.Name)
                .Take(8).Select(c => new Completion("/" + c.Name, c.Item2, "/" + c.Name + " ", "slash"))];
        else
        {
            var files = await Task.Run(() => FileIndex.Search(Cwd, query, 8));
            if (run != _completionRun) return;
            found = [.. files.Select(f => new Completion(f, null, "@" + f + " ", "file"))];
        }
        Completions.Clear();
        foreach (var c in found) Completions.Add(c);
        CompletionIndex = -1;
        CompletionIndex = 0;
    }

    public bool AcceptCompletion(Completion? choice = null)
    {
        choice ??= Completions.ElementAtOrDefault(CompletionIndex);
        if (choice is null || Partial() is not { } part) return false;
        var caret = Math.Clamp(Caret, 0, Draft.Length);
        var before = Draft[..part.Start] + choice.Insert;
        Draft = before + Draft[caret..];
        Caret = before.Length;
        Completions.Clear();
        return true;
    }

    public void CloseCompletions() => Completions.Clear();

    public async ValueTask DisposeAsync()
    {
        _subscription?.Dispose();
        foreach (var d in UI.Dialogs.ToList()) d.Answer(null);
        if (Conversation is { } c) await Task.Run(async () => await c.DisposeAsync());
    }
}
