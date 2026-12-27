using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Desktop.ViewModels;
using TauSharp.Extensibility;
using TauSharp.Projects;
using TauSharp.Remote;
using Item = TauSharp.Remote.Item;

namespace TauSharp.Desktop.Hosting;

/// <summary>Lets paired phones use the sessions of this window. Nothing listens until the user turns it on.</summary>
public sealed class PhoneBridge(MainViewModel main, IHarness harness) : IAsyncDisposable
{
    private readonly string _path = Path.Combine(harness.AgentDir, "phone.json");
    private RemoteServer? _server;
    private PhoneFile _file = PhoneFile.Empty;

    /// <summary>Raised on the UI thread.</summary>
    public event Action? Changed;
    /// <summary>A phone used the code on the screen.</summary>
    public event Action<KnownPhone>? Paired;
    public bool IsOn => _server is not null;
    public string? Error { get; private set; }
    public int Port => _server?.Port ?? 0;
    public IReadOnlyList<KnownPhone> Phones => (_server?.File ?? _file).Phones;
    public bool IsConnected(KnownPhone phone) => _server?.IsConnected(phone.Id) == true;

    public async Task StartAsync()
    {
        try { _file = File.Exists(_path) ? JsonSerializer.Deserialize(AtomicFile.ReadAllText(_path), RemoteJson.Default.PhoneFile) ?? PhoneFile.Empty : PhoneFile.Empty; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { Fail("Reading phone.json", e, $"phone.json could not be read: {e.Message}"); return; }
        if (_file.IsOn) await SetAsync(true);
        else Changed?.Invoke();
    }

    public async Task SetAsync(bool on)
    {
        Error = null;
        if (on == IsOn) { Changed?.Invoke(); return; }
        if (!on)
        {
            var old = _server!;
            _server = null;
            _file = old.File;
            await old.DisposeAsync();
            Save(_file = _file with { IsOn = false });
            Changed?.Invoke();
            return;
        }
        var server = new RemoteServer(_file with { IsOn = true }, Save, Environment.MachineName, AppPaths.Version, phone => new PhoneSession(main, phone), (what, e) => harness.Log.Write(LogKind.Notice, e, what));
        server.Changed += () => Dispatcher.UIThread.Post(() => Changed?.Invoke());
        server.Paired += p => Dispatcher.UIThread.Post(() => Paired?.Invoke(p));
        try
        {
            // Making the certificate takes a moment the first time.
            await Task.Run(server.Start);
            _server = server;
            Save(server.File);
            Changed?.Invoke();
        }
        catch (Exception e) when (e is SocketException or CryptographicException or IOException or UnauthorizedAccessException)
        {
            await server.DisposeAsync();
            Fail("Waiting for phones", e, e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ? $"Port {_file.Port} is in use. Is TauSharp open twice?" : $"Phones can't connect: {e.Message}");
        }
    }

    private void Fail(string what, Exception e, string text) { harness.Log.Write(LogKind.Notice, e, what); Error = text; Changed?.Invoke(); }
    private void Save(PhoneFile file) => AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(file, RemoteJson.Default.PhoneFile), secret: true);

    public PairingLink? NewLink(IReadOnlyList<string> hosts) => _server?.NewLink(hosts);
    public void CancelLink() => _server?.CancelLink();
    public void Remove(KnownPhone phone)
    {
        if (_server is { } s) s.Remove(phone.Id);
        else { Save(_file = _file with { Phones = [.. _file.Phones.Where(p => p.Id != phone.Id)] }); Changed?.Invoke(); }
    }

    public async ValueTask DisposeAsync() { if (_server is { } s) await s.DisposeAsync(); _server = null; }
}

/// <summary>
/// One connected phone. It looks at the same view models as the window, a few times a second, and sends what changed since the last look.
/// So whatever the window shows reaches the phone too, whether it was caused here, there or by an extension.
/// </summary>
internal sealed class PhoneSession : IPhoneSession
{
    private const int PageSize = 60, MaxRows = 30, MaxArchived = 200, MaxFiles = 200;
    /// <summary>Longer texts are cut for the phone. The whole text stays on the computer.</summary>
    private const int MaxText = 60_000;
    private static readonly ConditionalWeakTable<object, string> Ids = [];
    private static readonly ConditionalWeakTable<object, object> Numbers = [];
    private static int _lastNumber;

    private readonly MainViewModel _main;
    private readonly IPhone _phone;
    private readonly DispatcherTimer _timer;
    private int _tick;
    private string? _overview, _state, _thread, _sentModels;
    private (ModelList List, string Json)? _models;
    private bool _isReading, _isGone;
    private int _view;
    private SessionViewModel? _session;
    /// <summary>A project is being opened, and its session exists only then.</summary>
    private ProjectRow? _waiting;
    private int? _threadId;
    private readonly List<(TranscriptItem Source, Item Sent)> _sent = [];
    private int _show = PageSize;
    private bool _all;
    /// <summary>The files that this phone was told about, which are the only ones that it can get.</summary>
    private readonly Dictionary<string, ResultFile> _files = [];
    private Task _reading = Task.CompletedTask;

    public PhoneSession(MainViewModel main, IPhone phone)
    {
        (_main, _phone) = (main, phone);
        _timer = new(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, Dispatcher.UIThread, (_, _) => Look());
        _timer.Start();
    }

    public ValueTask DisposeAsync() { _isGone = true; _timer.Stop(); return ValueTask.CompletedTask; }

    public async Task ReceiveAsync(ToComputer message) => await Dispatcher.UIThread.InvokeAsync(() => { Receive(message); Look(); });

    // ---- What the phone wants ----

    private void Receive(ToComputer message)
    {
        switch (message)
        {
            case Open o: Show(o.View, Find(o.Id)); break;
            case StartNew n when n.Folder is null: Start(n, _main.Conversations.Path); break;
            case StartNew n: if (_main.Folders.FirstOrDefault(f => Hash(f.Path) == n.Folder) is { } folder && Directory.Exists(folder.Path)) Start(n, folder.Path); else _phone.Send(new Closed(n.View)); break;
            case Leave: Show(0, null, false); break;
            case ShowEarlier: ShowMore(); break;
            case Say s:
                _phone.Send(new Heard(s.Number));
                if (_session is null) _phone.Send(new Returned(_view, s.Text));
                else if (_session.SendFromPhone(s.Text, s.Later ? MessageDelivery.FollowUp : MessageDelivery.Steer) is { } problem) Return(s.Text, problem);
                break;
            case Choose c when _session is { Conversation: not null } s: _ = ChooseAsync(s, c.Model, c.Effort); break;
            case StopWork: if (_session?.StopFromPhone() is { } waited) _phone.Send(new Returned(_view, waited)); break;
            case Answer a when _session?.CurrentDialog is { } d && Number(d) == a.Question: d.Answer(a.Choice is { } i ? d.Choices.ElementAtOrDefault(i)?.Value : a.Text); break;
            case GetDetails g: SendDetails(g.Item); break;
            case GetFile g: _reading = SendFileAsync(_reading, _files.GetValueOrDefault(g.File), g); break;
            case FindFile f when _session is { } s: _phone.Send(new FoundFile(_view, f.Link, ResultFiles.Find(ResultFiles.PathOf(f.Link), s.Cwd) is { } path ? Share(new(path)) : null)); break;
            case OpenThread t: (_threadId, _thread) = (t.Id, null); break;
            case ThreadAction t: if (t.Number > 0) _phone.Send(new Heard(t.Number)); Act(t); break;
        }
    }

    private void Return(string text, string problem)
    {
        _session!.UI.Notify(problem, NotifyLevel.Warning);
        _phone.Send(new Returned(_view, text));
    }

    private void Start(StartNew n, string folder)
    {
        // The session is there at once, and it opens while the phone already shows it.
        var opening = _main.NewSessionAsync(folder, false);
        if (!opening.IsCompletedSuccessfully) { _phone.Send(new Closed(n.View)); return; }
        Show(n.View, opening.Result);
        if (n.Number > 0) _phone.Send(new Heard(n.Number));
        if (n.Text is { Length: > 0 } text) _ = StartWithAsync(opening.Result, n, text);
    }

    /// <summary>The phone may be gone before the session is open. Its message is sent all the same.</summary>
    private async Task StartWithAsync(SessionViewModel s, StartNew n, string text)
    {
        s.IsTaken = true;
        await s.OpenAsync();
        await ChooseAsync(s, n.Model, n.Effort);
        if (s.SendFromPhone(text, MessageDelivery.Steer) is not { } problem) return;
        s.IsTaken = false;
        if (_session == s) Return(text, problem);
        else if (s.Draft.Length == 0) s.Draft = text;
    }

    private async Task ChooseAsync(SessionViewModel s, string? model, string? effort)
    {
        if (s.Conversation is null) return;
        if (model is not null && model != s.Conversation.Session.Model?.Key && _main.FindModel(model) is { } m) await s.SetModelAsync(m);
        if (ThinkingLevels.TryParse(effort, out var level)) s.SetThinkingCommand.Execute(level);
    }

    private object? Find(string id) => (object?)_main.Projects.FirstOrDefault(p => IdOf(p) == id) ?? _main.AllRows.FirstOrDefault(r => IdOf(r) == id);

    private void Show(int view, object? what, bool tellMissing = true)
    {
        (_view, _session, _waiting, _state, _threadId, _thread, _show, _all) = (view, null, null, null, null, null, PageSize, true);
        _sent.Clear();
        switch (what)
        {
            case SessionViewModel s: _session = s; break;
            case SessionRow r: _session = _main.OpenInBackground(r); r.IsUnread = false; break;
            case ProjectRow p: if ((_session = _main.OpenInBackground(p)) is null) _waiting = p; break;
            default: if (tellMissing) _phone.Send(new Closed(view)); break;
        }
    }

    private void ShowMore()
    {
        if (_session is not { } s) return;
        _show += PageSize;
        if (_show > s.ForPhone.Count && s.OlderCount > 0) s.ShowOlder();
        _sent.Clear();
        _all = true;
    }

    private void SendDetails(int id)
    {
        if (_sent.FirstOrDefault(s => s.Sent.Id == id).Source is not { } item) return;
        _phone.Send(item switch
        {
            ToolItem t => new Details(_view, id, t.HasPatch ? null : Cut(t.Output), t.Patch is { } patch ? Cut(patch) : null),
            ThinkingItem t => new Details(_view, id, Cut(t.Text), null),
            WorkItem w => new Details(_view, id, Cut(w.Listing), null),
            NoticeItem n => new Details(_view, id, Cut(n.Detail ?? ""), null),
            _ => new Details(_view, id, null, null),
        });
    }

    private SharedFile Share(ResultFile file)
    {
        var id = file.Id;
        _files[id] = file;
        return new(id, file.FileName, file.Detail, file.Icon, file.Kind == FileKind.Picture, file.Kind is FileKind.Text or FileKind.Markdown or FileKind.Code);
    }

    /// <summary>One after the other, and away from the UI thread, because a disk can be slow.</summary>
    private async Task SendFileAsync(Task before, ResultFile? file, GetFile wanted)
    {
        await before;
        if (_isGone) return;
        _phone.Send(await Task.Run(() => FileParts.Read(file, wanted)));
    }

    private void Act(ThreadAction t)
    {
        if (_session is not { } s || _main.ProjectOf(s) is not { } project || project.Store.TryGetThread(t.Id) is not { } thread) return;
        var decision = thread.Decisions.FirstOrDefault();
        // The thread may have asked something else in the meantime.
        if (t.Decision is not null && t.Decision != decision?.Id) return;
        var text = t.Text?.Trim();
        var command = t.Verb switch
        {
            ThreadVerb.Choose when t is { Choice: { } i, Decision: not null } && i >= 0 && i < decision!.Options.Count => $"answer {t.Id} {i + 1}",
            ThreadVerb.Send when text is { Length: > 0 } => $"{(t.Decision is null ? "send" : "answer")} {t.Id} {text}",
            ThreadVerb.Accept or ThreadVerb.Continue or ThreadVerb.Stop or ThreadVerb.Resolve or ThreadVerb.Reopen => $"{t.Verb.ToString().ToLowerInvariant()} {t.Id}",
            _ => null,
        };
        if (command is not null) _ = project.RunAsync("/thread " + command);
    }

    // ---- What the phone sees ----

    private void Look()
    {
        if (_waiting is { } p && _main.OpenInBackground(p) is { } opened) (_session, _waiting) = (opened, null);
        if (_session is { } gone && !_main.IsOpen(gone)) { _phone.Send(new Closed(_view)); Show(0, null, false); }
        if (_tick % 25 == 0) _ = ReadModelsAsync();
        if (_tick++ % 5 == 0) SendOverview();
        if (_session is not { } s) return;
        SendState(s);
        SendItems(s);
        if (_threadId is { } id) SendThread(s, id);
    }

    /// <summary>Records compare their lists by reference, so the JSON tells whether something changed.</summary>
    private void SendIfNew(ref string? last, ToPhone message)
    {
        var json = JsonSerializer.Serialize(message, RemoteJson.Default.ToPhone);
        if (json == last) return;
        last = json;
        _phone.Send(message);
    }

    private async Task ReadModelsAsync()
    {
        if (_isReading) return;
        _isReading = true;
        try
        {
            var now = await Task.Run(() => { var list = _main.ModelsForPhones(); return (list, JsonSerializer.Serialize(list, RemoteJson.Default.ModelList)); });
            var isFirst = _models is null;
            _models = now;
            if (isFirst && !_isGone) SendOverview();
        }
        finally { _isReading = false; }
    }

    private void SendOverview()
    {
        // Without the models, the phone would take this for a computer that has none to choose from.
        if (_models is not { } models) return;
        if (_sentModels != models.Json) _overview = null;
        static Row Describe(SessionRow r, RowKind kind, string? folder = null) => new(IdOf(r), kind, r.Title, r.When, r.IsRunning, r.NeedsYou, r.IsUnread, 0, r.Saved?.UpdatedAt.ToUnixTimeSeconds() ?? 0, folder);
        static RowGroup Group(string? id, string name, IEnumerable<SessionRow> rows, RowKind kind) => new(id, name, [.. rows.Take(MaxRows).Select(r => Describe(r, kind))]);
        var archived = _main.Archived.All;
        var overview = new Overview(
            [.. _main.Projects.Select(p => new Row(IdOf(p), RowKind.Project, p.Name, "", p.IsWorking, p.NeedsYou, false, p.Waiting))],
            Group(null, "Conversations", _main.Conversations.All, RowKind.Conversation),
            [.. _main.Folders.Select(f => Group(Hash(f.Path), f.Name, f.All, RowKind.Session))], _main.HasProvider,
            Archived: new(null, "Archived", [.. archived.Take(MaxArchived).Select(r => r.Cwd == _main.Conversations.Path ? Describe(r, RowKind.Conversation) : Describe(r, RowKind.Session, new FolderGroup(r.Cwd).Name))], Math.Max(0, archived.Count - MaxArchived)));
        if (_overview is null) { _phone.Send(overview with { Models = models.List }); _sentModels = models.Json; _overview = JsonSerializer.Serialize<ToPhone>(overview, RemoteJson.Default.ToPhone); }
        else SendIfNew(ref _overview, overview);
    }

    private void SendState(SessionViewModel s)
    {
        var d = s.CurrentDialog;
        var question = d is null ? null : new Question(Number(d), d.Kind switch { DialogKind.Select => QuestionKind.Select, DialogKind.Confirm => QuestionKind.Confirm, DialogKind.Editor => QuestionKind.Editor, _ => QuestionKind.Input },
            d.Title, d.Message, [.. d.Choices.Select(c => c.Label)], d.Placeholder, d.Text, d.IsSecret);
        var threads = _main.ProjectOf(s) is { } project
            ? project.Groups.Select(g => new ThreadSection(g.Title, [.. g.Threads.Select(t => new ThreadLine(t.Id, t.Title, t.State, t.Detail, t.IsWorking, t.NeedsYou))])).ToList() : null;
        SendIfNew(ref _state, new ConversationState(_view, _main.RowOf(s) is { } row ? IdOf(row) : "", ToolText.OneLine(s.Title), s.ProjectName is null ? s.FolderName : "Project", s.ModelName, s.IsOpening, s.IsRunning, s.UI.WorkingMessage,
            s.OlderCount > 0 || s.ForPhone.Count > _show, [.. s.Queue.Select(q => q.Text)], question, s.OpenError, s.UI.ComputerAccess, threads, s.Conversation?.Session.Model?.Key, s.Conversation?.Session.ThinkingLevel.Wire(), true));
    }

    private void SendItems(SessionViewModel s)
    {
        var items = s.ForPhone;
        // The first item that the phone has stays the first while new ones arrive. Anything else than new items at the end starts over.
        var from = _sent.Count > 0 ? items.IndexOf(_sent[0].Source) : Math.Max(0, items.Count - _show);
        var isSame = from >= 0 && items.Count - from >= _sent.Count;
        for (var i = 0; isSame && i < _sent.Count; i++) isSame = ReferenceEquals(items[from + i], _sent[i].Source);
        if (!isSame) { _sent.Clear(); _all = true; from = Math.Max(0, items.Count - _show); }
        var changed = new List<Item>();
        for (var i = from; i < items.Count; i++)
        {
            var next = Describe(items[i]);
            if (i - from >= _sent.Count) { _sent.Add((items[i], next)); changed.Add(next); continue; }
            var before = _sent[i - from].Sent;
            if (next.IsSame(before)) continue;
            _sent[i - from] = (items[i], next);
            if (next.Kind == ItemKind.Text && before.Text.Length > 0 && next.Text.StartsWith(before.Text, StringComparison.Ordinal)) _phone.Send(new MoreText(_view, next.Id, next.Text[before.Text.Length..]));
            else changed.Add(next);
        }
        if (changed.Count > 0 || _all) _phone.Send(new Items(_view, _all, changed));
        _all = false;
    }

    private Item Describe(TranscriptItem item) => item switch
    {
        UserItem u => new(Number(u), ItemKind.You, Cut(u.Text), Images: u.Images.Count, Files: ShareAll(u.Images)),
        TextItem t => new(Number(t), ItemKind.Text, Cut(t.Text)),
        ThinkingItem t => new(Number(t), ItemKind.Thought, t.Gist, "brain", t.Label, t.IsRunning ? StepState.Running : StepState.Done, HasDetails: true),
        ToolItem t => new(Number(t), ItemKind.Step, $"{t.ThreadText} {t.Target}".Trim(), t.Icon, t.Verb, t.IsFailed ? StepState.Failed : t.IsRunning ? StepState.Running : StepState.Done, t.Summary, t.Added, t.Removed, t.CanExpand),
        WorkItem w => new(Number(w), ItemKind.Step, "", "list-checks", w.Label, w.IsLive ? StepState.Running : StepState.Done, HasDetails: true),
        // Phones with an older app show only the text.
        FilesItem f => new(Number(f), ItemKind.Notice, f.HasFiles ? $"Files on the computer: {string.Join(", ", f.Files.Select(x => x.Name))}" : "", "file-text", Files: f.HasFiles ? ShareAll(f.All) : []),
        NoticeItem n => new(Number(n), ItemKind.Notice, Cut(n.Text), n.Icon, State: n.IsError ? StepState.Failed : StepState.None, HasDetails: n.Detail is not null),
        _ => new(Number(item), ItemKind.Notice, ""),
    };

    private List<SharedFile>? ShareAll(IReadOnlyList<ResultFile> files) => files.Count == 0 ? null : [.. files.Take(MaxFiles).Select(Share)];

    private void SendThread(SessionViewModel s, int id)
    {
        // Reads files, so not at each look.
        if (_thread is not null && _tick % 8 != 0) return;
        if (_main.ProjectOf(s) is not { } project) return;
        try
        {
            if (project.Store.TryGetThread(id) is not { } t) return;
            var row = new ThreadRow(t, project.Store.ReadPulse(id));
            var decision = t.Decisions.FirstOrDefault();
            var (brief, messages) = ProjectViewModel.Read(project.Store, t);
            SendIfNew(ref _thread, new ThreadView(_view, id, t.Title, Views.Converters.ToSentence(row.State), row.NeedsYou ? null : row.Detail, Cut(brief), decision?.Id, decision?.Question, decision?.Options ?? [], decision?.Recommended,
                [.. t.Steps.Select(x => new Remote.ThreadStep(x.Text, x.Status == "done", x.Status == "doing"))], [.. messages.Select(m => new Remote.ThreadMessage(m.From, m.When, Cut(m.Text), m.IsYou))],
                [.. ProjectViewModel.Verbs(t).Select(v => Enum.Parse<ThreadVerb>(v, true))]));
        }
        catch (Exception e) when (e is IOException or ProjectException or JsonException or UnauthorizedAccessException) { /* Being written; the next look reads again. */ }
    }

    // ---- Names for things, which say nothing about the computer's folders ----

    private static string IdOf(SidebarRow row) => row switch
    {
        ProjectRow p => "p" + p.Id,
        SessionRow { Open: { } open } when open.File is null => Ids.GetValue(open, _ => "n" + Guid.NewGuid().ToString("N")),
        SessionRow r => "s" + Hash(r.Open?.File ?? r.Saved?.File ?? ""),
        _ => "",
    };

    internal static string Hash(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..24];
    private static int Number(object o) => (int)Numbers.GetValue(o, _ => ++_lastNumber);

    private static string Cut(string text) => text.Length > MaxText ? text[..(MaxText / 2)] + "\n\n[… middle left out …]\n\n" + text[^(MaxText / 2)..] : text;
}
