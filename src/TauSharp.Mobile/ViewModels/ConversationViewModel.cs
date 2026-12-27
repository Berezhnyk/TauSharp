using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Remote;

namespace TauSharp.Mobile.ViewModels;

public abstract partial class ItemViewModel(Item item) : ObservableObject
{
    public int Id => Item.Id;
    [ObservableProperty] public partial Item Item { get; private set; } = item;
    public virtual void Update(Item item) => Item = item;
    public virtual void Append(string text) { }
}

public sealed class YouItem(Item item, PhoneFiles files) : ItemViewModel(item)
{
    public string Text => Item.Text;
    public IReadOnlyList<FileCard> Cards { get; } = FilesItem.Show(item.Files ?? [], files);
    /// <summary>Older computers only tell how many there are.</summary>
    public string? Pictures => Cards.Count > 0 ? null : Item.Images switch { 0 => null, 1 => "1 picture", var n => $"{n} pictures" };
}

public sealed partial class TextItem(Item item) : ItemViewModel(item)
{
    [ObservableProperty] public partial string Text { get; private set; } = item.Text;
    public override void Update(Item item) { base.Update(item); Text = item.Text; }
    public override void Append(string text) => Text += text;
}

/// <summary>The images, videos and documents that an answer brought.</summary>
public sealed partial class FilesItem : ItemViewModel
{
    private const int Few = 12;
    private readonly PhoneFiles _files;
    private bool _all;

    public FilesItem(Item item, PhoneFiles files) : base(item) { _files = files; Cards = []; Show(); }

    [ObservableProperty] public partial IReadOnlyList<FileCard> Cards { get; private set; }
    [ObservableProperty] public partial int HiddenCount { get; private set; }
    public override void Update(Item item) { var isSame = item.IsSame(Item); base.Update(item); if (!isSame) Show(); }
    [RelayCommand] private void ShowAll() { _all = true; Show(); }

    private void Show()
    {
        var all = Item.Files ?? [];
        Cards = Show(_all ? all : all.Take(Few), _files);
        HiddenCount = all.Count - Cards.Count;
    }

    internal static List<FileCard> Show(IEnumerable<SharedFile> list, PhoneFiles files)
    {
        var cards = list.Select(files.Card).ToList();
        cards.ForEach(files.Show);
        return cards;
    }
}

public sealed class NoticeItem(Item item) : ItemViewModel(item)
{
    public string Text => Item.Text;
    public string Icon => Item.Icon ?? "info";
    public bool IsError => Item.State == StepState.Failed;
}

/// <summary>A tool call or a thought. Its output comes when it is opened.</summary>
public sealed partial class StepItem(Item item, Action<int> load) : ItemViewModel(item)
{
    public string Icon => Item.Icon ?? "wrench";
    public string Verb => Item.Verb ?? "";
    public string Target => Item.Text;
    public bool IsMono => Item.Kind == ItemKind.Step;
    public bool IsRunning => Item.State == StepState.Running;
    public bool IsFailed => Item.State == StepState.Failed;
    public bool HasChanges => Item.Added + Item.Removed > 0;
    public string Added => $"+{Item.Added}";
    public string Removed => $"−{Item.Removed}";
    public string? Summary => HasChanges ? null : Item.Summary;
    public bool CanOpen => Item.HasDetails;
    [ObservableProperty] public partial bool IsOpen { get; private set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial string? Output { get; private set; }
    [ObservableProperty] public partial string? Patch { get; private set; }

    [RelayCommand]
    private void Toggle()
    {
        if (!CanOpen) return;
        IsOpen = !IsOpen;
        if (!IsOpen || Output is not null || Patch is not null) return;
        IsLoading = true;
        load(Id);
    }

    public void Show(Details d) => (IsLoading, Output, Patch) = (false, string.IsNullOrEmpty(d.Output) ? null : d.Output, d.Patch);

    public override void Update(Item item)
    {
        base.Update(item);
        OnPropertyChanged(string.Empty);
        // What was loaded while it ran is out of date now.
        if (IsOpen) load(Id); else (Output, Patch) = (null, null);
    }
}

public sealed record ChoiceViewModel(string Text, bool IsPrimary, IRelayCommand Pick);

/// <summary>A question of the agent, a tool or an extension that waits for the user.</summary>
public sealed partial class QuestionViewModel : ObservableObject
{
    private readonly Question _question;
    private readonly Func<Answer, bool> _answer;

    public QuestionViewModel(Question question, Func<Answer, bool> answer)
    {
        (_question, _answer, Text) = (question, answer, question.Text ?? "");
        Choices = [.. question.Choices.Select((c, i) => new ChoiceViewModel(c, i == 0 && question.Kind == QuestionKind.Confirm, new RelayCommand(() => Reply(new(question.Id, i, null)))))];
    }

    public int Id => _question.Id;
    public string Title => _question.Title;
    public string? Message => _question.Message;
    public string? Placeholder => _question.Placeholder;
    public IReadOnlyList<ChoiceViewModel> Choices { get; }
    public bool HasChoices => Choices.Count > 0;
    public bool IsText => _question.Kind is QuestionKind.Input or QuestionKind.Editor;
    public bool IsLong => _question.Kind == QuestionKind.Editor;
    public double TextHeight => IsLong ? 140 : 46;
    public char PasswordChar => _question.IsSecret ? '•' : '\0';
    [ObservableProperty] public partial string Text { get; set; }
    /// <summary>Set until the computer has taken the answer, so that nobody answers twice.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanAnswer))] public partial bool IsSent { get; set; }
    public bool CanAnswer => !IsSent;

    private void Reply(Answer a) { if (!IsSent) IsSent = _answer(a); }
    [RelayCommand] private void Submit() => Reply(new(Id, null, Text));
    [RelayCommand] private void Dismiss() => Reply(new(Id, null, null));
}

public sealed record ThreadRowViewModel(ThreadLine Line, IRelayCommand Open)
{
    public string Title => Line.Title;
    public string? Detail => Line.Detail;
}
public sealed record ThreadSectionViewModel(string Title, IReadOnlyList<ThreadRowViewModel> Threads);

/// <summary>The open conversation, as the computer describes it.</summary>
public sealed partial class ConversationViewModel(AppViewModel app) : ComposerViewModel(app)
{
    private ConversationState? _state;
    private readonly Dictionary<int, ItemViewModel> _byId = [];
    private readonly Unheard _unheard = new();

    public int View { get; private set; }
    public string Id { get; private set; } = "";
    public ObservableCollection<ItemViewModel> Items { get; } = [];
    public ObservableCollection<string> Queue { get; } = [];
    public ObservableCollection<ThreadSectionViewModel> Threads { get; } = [];
    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty] public partial string Place { get; private set; } = "";
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial string Doing { get; private set; } = "Working";
    [ObservableProperty] public partial bool HasEarlier { get; private set; }
    [ObservableProperty] public partial bool IsEmpty { get; private set; }
    [ObservableProperty] public partial bool HasQueue { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial string? Computer { get; private set; }
    [ObservableProperty] public partial QuestionViewModel? Question { get; private set; }
    [ObservableProperty] public partial bool IsProject { get; private set; }
    [ObservableProperty] public partial int WaitingThreads { get; private set; }
    [ObservableProperty] public partial bool HasThreads { get; private set; }
    /// <summary>The first message of a new conversation, until the computer shows it.</summary>
    [ObservableProperty] public partial string? First { get; private set; }
    /// <summary>The first message, while an older computer opens the session. Newer ones keep it themselves.</summary>
    private string? _held;
    public override string Hint => IsWorking ? "Add something" : "Message";
    /// <summary>All items are new, so the view goes to the end.</summary>
    public event Action? Opened;

    public void Begin(int view, string id, string title)
    {
        Clear();
        (View, Id, Title, IsLoading) = (view, id, title, true);
    }

    /// <summary>A new conversation that starts with a text. Returns what asks the computer for it.</summary>
    public StartNew BeginNew(int view, string? folder, string text, string? model, string? effort)
    {
        Begin(view, "", folder is null ? "New conversation" : "New session");
        First = text;
        ShowChoice(model, effort);
        if (App.Models is null) { _held = text; return new(view, folder); }
        var start = new StartNew(view, folder, model, effort, text, _unheard.Next);
        _unheard.Add(text);
        return start;
    }

    /// <summary>The connection is back. What is on the screen stays until the computer sends it anew.</summary>
    public int Reopen(int view) => View = view;

    public void Clear()
    {
        (View, Id, Title, Place, IsLoading, IsWorking, HasEarlier, IsEmpty, HasQueue, Error, Computer, Question, IsProject, WaitingThreads, HasThreads, Draft) = (0, "", "", "", false, false, false, false, false, null, null, null, false, 0, false, "");
        (_state, Thread, First, _held) = (null, null, null, null);
        ModelsChanged();
        _unheard.Take();
        LinkCommand = null;
        App.Files.Leave();
        Items.Clear(); _byId.Clear(); Queue.Clear(); Threads.Clear();
    }

    public void Receive(ToPhone message)
    {
        switch (message)
        {
            case ConversationState s when s.View == View: Show(s); break;
            case Items i when i.View == View: Show(i); break;
            case MoreText m when m.View == View: _byId.GetValueOrDefault(m.Item)?.Append(m.Text); break;
            case Details d when d.View == View: (_byId.GetValueOrDefault(d.Item) as StepItem)?.Show(d); break;
            case Heard h: _unheard.Remove(h.Number); Thread?.Heard(h.Number); break;
            case Returned r when r.View == View: First = null; Draft = Unheard.Join(r.Text, Draft); ModelsChanged(); break;
            case FoundFile f when f.View == View: if (f.File is { } file) App.Files.Open(App.Files.Card(file)); else App.Tell("There is no such file on the computer."); break;
            case ThreadView t when t.View == View && t.Id == Thread?.Id: Thread.Show(t); break;
        }
    }

    private void Show(ConversationState s)
    {
        _state = s;
        if (s.Id.Length > 0) Id = s.Id;
        (Title, Place) = (s.Title, s.Place);
        ModelsChanged();
        (IsWorking, Doing, HasEarlier, Error, Computer) = (s.IsWorking, s.Doing is { Length: > 0 } d ? d : "Working", s.HasEarlier, s.Error, s.Computer);
        IsLoading = s.IsOpening;
        if (s.FindsFiles) LinkCommand ??= new RelayCommand<string>(OpenLink);
        if (s.Question?.Id != Question?.Id) Question = s.Question is { } q ? new(q, App.Send) : null;
        if (!Queue.SequenceEqual(s.Queue)) { Queue.Clear(); foreach (var t in s.Queue) Queue.Add(t); }
        HasQueue = Queue.Count > 0;
        IsProject = s.Threads is not null;
        var sections = s.Threads ?? [];
        WaitingThreads = sections.SelectMany(x => x.Threads).Count(t => t.NeedsYou);
        HasThreads = sections.Count > 0;
        if (!Threads.SelectMany(x => x.Threads).Select(t => t.Line).SequenceEqual(sections.SelectMany(x => x.Threads)))
        {
            Threads.Clear();
            foreach (var x in sections) Threads.Add(new(x.Title, [.. x.Threads.Select(t => new ThreadRowViewModel(t, new RelayCommand(() => App.ShowThread(t.Id))))]));
        }
        SetEmpty();
        if (_held is { } text && !s.IsOpening)
        {
            _held = null;
            if (s.Error is null) SayText(text, false); else (First, Draft) = (null, Unheard.Join(text, Draft));
        }
    }

    /// <summary>A new session starts with the computer's default for a moment, before it gets what the user chose. That moment does not show.</summary>
    public void ModelsChanged() { if (First is null) ShowChoice(_state?.ModelId, _state?.Effort, _state is { IsOpening: false } s ? s.Model : null); }

    private void Show(Items items)
    {
        var first = _byId.Count == 0;
        var opened = items.IsAll && items.List.Select(i => i.Id).ToHashSet() is var ids && !_byId.Keys.Any(ids.Contains);
        if (items.IsAll) Become(items.List);
        else foreach (var i in items.List)
            if (_byId.TryGetValue(i.Id, out var known)) known.Update(i);
            else Items.Add(_byId[i.Id] = New(i));
        if (First is not null && Items.Any(i => i is YouItem)) { First = null; ModelsChanged(); }
        if (items.IsAll) App.Files.Resume(Items.SelectMany(i => i switch { YouItem y => y.Cards, FilesItem f => f.Cards, _ => [] }));
        SetEmpty();
        if (first || opened) Opened?.Invoke();
    }

    /// <summary>Items that stay keep their controls, for example when earlier ones come in above them.</summary>
    private void Become(IReadOnlyList<Item> list)
    {
        var wanted = list.Select(i => i.Id).ToHashSet();
        for (var i = Items.Count - 1; i >= 0; i--) if (!wanted.Contains(Items[i].Id)) { _byId.Remove(Items[i].Id); Items.RemoveAt(i); }
        for (var i = 0; i < list.Count; i++)
        {
            if (i < Items.Count && Items[i].Id == list[i].Id) { if (!Items[i].Item.IsSame(list[i])) Items[i].Update(list[i]); continue; }
            if (_byId.Remove(list[i].Id, out var moved)) Items.Remove(moved);
            Items.Insert(i, _byId[list[i].Id] = New(list[i]));
        }
    }

    private ItemViewModel New(Item i) => i.Kind switch
    {
        ItemKind.You => new YouItem(i, App.Files),
        ItemKind.Text => new TextItem(i),
        ItemKind.Notice when i.Files is not null => new FilesItem(i, App.Files),
        ItemKind.Notice => new NoticeItem(i),
        _ => new StepItem(i, id => App.Send(new GetDetails(id))),
    };

    private void SetEmpty() => IsEmpty = Items.Count == 0 && First is null && _state is { IsOpening: false, HasEarlier: false, Error: null };

    protected override void OnSend(string text)
    {
        // Without a connection, the text stays in the box.
        if (SayText(text, false)) { Draft = ""; Opened?.Invoke(); }
        else App.Tell("Not connected. Your message is still here.");
    }

    private bool SayText(string text, bool later)
    {
        if (!App.Send(new Say(_unheard.Next, text, later))) return false;
        _unheard.Add(text);
        return true;
    }

    protected override void OnChoose(ModelOption? model, string? effort)
    {
        if (!App.Send(new Choose(model?.Id, effort))) App.Tell("Not connected. The model stays the same.");
    }

    /// <summary>The connection ended. What the computer may not have got goes back to where the user wrote it.</summary>
    public void Lost()
    {
        Draft = Unheard.Join(_unheard.Take(), _held ?? "", Draft);
        (_held, First) = (null, null);
        if (Question is { } q) q.IsSent = false;
        Thread?.Lost();
        App.Files.Lost();
    }

    /// <summary>Opens the file that a link in an answer leads to. Null when the computer is too old to find it.</summary>
    [ObservableProperty] public partial IRelayCommand<string>? LinkCommand { get; private set; }
    private void OpenLink(string? link) { if (link is not null && !App.Send(new FindFile(link))) App.Tell("Not connected. The file is on the computer."); }

    protected override void OnStop() => App.Send(new StopWork());
    [RelayCommand] private void Earlier() => App.Send(new ShowEarlier());
    [RelayCommand] private void ShowThreads() => App.ShowThreadsCommand.Execute(null);

    // ---- One thread of a project ----

    [ObservableProperty] public partial ThreadViewModel? Thread { get; private set; }
    public void BeginThread(int id) => Thread = new(App, id, Threads.SelectMany(s => s.Threads).FirstOrDefault(t => t.Line.Id == id)?.Title ?? "");
}

/// <summary>Sent texts, until the computer says that it has them.</summary>
internal sealed class Unheard
{
    // Counted for the whole app, so that a late answer never means another text.
    private static int _last;
    private readonly SortedDictionary<int, string> _texts = [];
    public int Next => _last + 1;
    public void Add(string text) => _texts[++_last] = text;
    public void Remove(int number) => _texts.Remove(number);
    public string Take() { var all = Join([.. _texts.Values]); _texts.Clear(); return all; }
    public static string Join(params string[] texts) => string.Join("\n\n", texts.Where(t => t.Length > 0));
}

public sealed record ThreadChoice(string Text, bool IsRecommended, IRelayCommand Pick);
public sealed record ThreadButton(string Text, IRelayCommand Run);

public sealed partial class ThreadViewModel(AppViewModel app, int id, string title) : ObservableObject
{
    private ThreadView? _shown;
    private readonly Unheard _unheard = new();
    public int Id => id;
    [ObservableProperty] public partial string Title { get; private set; } = title;
    [ObservableProperty] public partial string State { get; private set; } = "";
    [ObservableProperty] public partial string? Detail { get; private set; }
    [ObservableProperty] public partial string Task { get; private set; } = "";
    [ObservableProperty] public partial bool IsTaskOpen { get; private set; }
    [ObservableProperty] public partial string? Question { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<ThreadChoice> Choices { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<ThreadStep> Steps { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<ThreadMessage> Messages { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<ThreadButton> Buttons { get; private set; } = [];
    [ObservableProperty] public partial string Hint { get; private set; } = "Write to this thread";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))] public partial string Draft { get; set; } = "";

    public void Show(ThreadView t)
    {
        var before = _shown;
        _shown = t;
        (Title, State, Detail, Task, Question, Hint) = (t.Title, t.State, t.Detail, t.Task, t.Question, t.Question is null ? "Write to this thread" : "Answer in your own words");
        if (t.Decision != before?.Decision || Choices.Count != t.Choices.Count)
            Choices = [.. t.Choices.Select((c, i) => new ThreadChoice(c, i == t.Recommended, new RelayCommand(() => app.Send(new ThreadAction(id, ThreadVerb.Choose, Choice: i, Decision: t.Decision)))))];
        if (!Steps.SequenceEqual(t.Steps)) Steps = t.Steps;
        if (!Messages.SequenceEqual(t.Messages)) Messages = t.Messages;
        if (before is null || !before.Can.SequenceEqual(t.Can)) Buttons = [.. t.Can.Select(v => new ThreadButton(Name(v), new RelayCommand(() => app.Send(new ThreadAction(id, v)))))];
    }

    private static string Name(ThreadVerb v) => v switch { ThreadVerb.Accept => "Start it", ThreadVerb.Resolve => "Mark as done", _ => v.ToString() };

    private bool CanSend => !string.IsNullOrWhiteSpace(Draft);
    [RelayCommand(CanExecute = nameof(CanSend))]
    private void Send()
    {
        var text = Draft.Trim();
        if (app.Send(new ThreadAction(id, ThreadVerb.Send, text, Decision: _shown?.Decision, Number: _unheard.Next))) { _unheard.Add(text); Draft = ""; }
        else app.Tell("Not connected. Your message is still here.");
    }
    public void Heard(int number) => _unheard.Remove(number);
    public void Lost() => Draft = Unheard.Join(_unheard.Take(), Draft);
    [RelayCommand] private void ToggleTask() => IsTaskOpen = !IsTaskOpen;
}
