using ThreadState = TauSharp.Projects.ThreadState;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Ui;
using TauSharp.Projects;

namespace TauSharp.Desktop.ViewModels;

public sealed class ThreadRow(ProjectThread thread, ThreadPulse? pulse = null)
{
    public ProjectThread Thread => thread;
    public int Id => thread.Id;
    public string Title => thread.Title;
    public string State => ProjectView.Name(thread.State);
    public bool IsWorking => thread.State == ThreadState.Working;
    public bool NeedsYou => thread.State == ThreadState.WaitingOnYou;
    public string? Detail => thread.State switch
    {
        ThreadState.WaitingOnYou => thread.Decisions.FirstOrDefault()?.Question ?? thread.Report?.Summary,
        ThreadState.Failed => thread.Error,
        ThreadState.Interrupted => "TauSharp closed while this was running.",
        ThreadState.Working => Quiet(pulse) is { } quiet ? $"Nothing new for {quiet}" : thread.Steps.FirstOrDefault(s => s.Status == "doing")?.Text ?? (pulse is null ? null : Doing(pulse)),
        _ => thread.Report?.Summary,
    };

    public static string Doing(ThreadPulse p) => p.Tool is null ? p.Text : $"{ToolText.Label(p.Tool).Verb} {p.Text}".TrimEnd();
    /// <summary>How long a working thread has been silent, once that is long enough to look into.</summary>
    public static string? Quiet(ThreadPulse? p) => p is not null && DateTimeOffset.UtcNow - p.LastAt is { TotalMinutes: >= 2 } quiet ? For(quiet) : null;
    public static string For(TimeSpan t) => t.TotalMinutes < 1 ? $"{Math.Max(0, (int)t.TotalSeconds)} s" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min" : $"{(int)t.TotalHours} h {t.Minutes} min";
}
/// <summary>One line of what a thread did: a tool, its own words, or a failure.</summary>
public sealed record ActivityRow(string Icon, string Verb, string Text, string When, bool IsProblem) { public string Lead => Verb.Length > 0 && Text.Length > 0 ? Verb + " " : Verb; }
public sealed record ThreadGroup(string Title, IReadOnlyList<ThreadRow> Threads);
public sealed record StepRow(string Text, bool IsDone, bool IsCurrent);
public sealed record AnswerRow(string Text, bool IsRecommended, IAsyncRelayCommand Pick);
public sealed record MessageRow(string From, string When, string Text, bool IsYou);
public sealed record MemoryRow(string Path, string When, string Content);

/// <summary>
/// The side of a project next to its coordinator's conversation. It reads the project's files, which every tausharp process
/// writes, and changes things only through the coordinator's /project and /thread commands, so all rules stay in one place.
/// </summary>
public sealed partial class ProjectViewModel : ObservableObject, IThreadLinks, IDisposable
{
    private static readonly (string Title, ThreadState[] States)[] Order =
    [
        ("Waiting on you", [ThreadState.WaitingOnYou]), ("Failed", [ThreadState.Failed]), ("Interrupted", [ThreadState.Interrupted]), ("Ready for review", [ThreadState.ReadyForReview]),
        ("Working", [ThreadState.Working]), ("Queued", [ThreadState.Queued]), ("Suggested", [ThreadState.Suggested]), ("Idle", [ThreadState.Idle]), ("Resolved", [ThreadState.Resolved]),
    ];

    private readonly ProjectStore _store;
    private readonly SessionViewModel _coordinator;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string _seen = "";
    private Dictionary<int, string> _titles = [];

    public ProjectViewModel(ProjectStore store, SessionViewModel coordinator)
    {
        (_store, _coordinator) = (store, coordinator);
        Instructions = SavedInstructions = store.Instructions;
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();
    }

    public string Id => _store.Id;
    internal ProjectStore Store => _store;
    [ObservableProperty] public partial string Name { get; private set; } = "";
    /// <summary>The goal, or how to begin while there is nothing yet.</summary>
    [ObservableProperty] public partial string? Goal { get; private set; }
    [ObservableProperty] public partial bool IsPaused { get; private set; }
    [ObservableProperty] public partial int WaitingCount { get; private set; }
    public ObservableCollection<ThreadGroup> Groups { get; } = [];
    [ObservableProperty] public partial bool IsEmpty { get; private set; }
    public ObservableCollection<MemoryRow> Memory { get; } = [];
    public ObservableCollection<Schedule> Schedules { get; } = [];
    public ObservableCollection<ResultFile> Files { get; } = [];
    [ObservableProperty] public partial MemoryRow? OpenMemory { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InstructionsChanged))] public partial string Instructions { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InstructionsChanged))] private partial string SavedInstructions { get; set; }
    public bool InstructionsChanged => Instructions != SavedInstructions;

    /// <summary>Reads the project again when one of its files changed.</summary>
    public void Refresh()
    {
        try
        {
            var project = _store.Project;
            var threads = _store.ListThreads();
            var memory = _store.Memory.List();
            var pulses = threads.Where(t => t.State == ThreadState.Working).ToDictionary(t => t.Id, t => _store.ReadPulse(t.Id));
            var seen = string.Join('|', [project.Name, project.Goal, project.Paused.ToString(), .. threads.Select(t => $"{t.Id}{t.State}{t.UpdatedAt.Ticks}"), .. memory.Select(m => m.Path + m.Version),
                .. _store.Schedules.Select(s => $"{s.Id}{s.Enabled}{s.Cron}"), .. _store.ListFiles(),
                .. pulses.Select(p => $"{p.Key}{p.Value?.Since.Ticks}{ThreadRow.Quiet(p.Value)}")]);
            _titles = threads.ToDictionary(t => t.Id, t => t.Title);
            ShowUsage(threads);
            _coordinator.WorkingThreads = pulses.Count;
            if (Selected is { } open) ShowStatus(threads.FirstOrDefault(t => t.Id == open.Id), pulses.GetValueOrDefault(open.Id));
            if (seen == _seen) return;
            _seen = seen;
            (Name, Goal, IsPaused) = (project.Name, project.Goal ?? (threads.Count == 0 ? "Describe the work in the conversation. It is split into threads here." : null), project.Paused);
            WaitingCount = threads.Count(t => t.State == ThreadState.WaitingOnYou);
            Groups.Clear();
            void Group(string title, Func<ProjectThread, bool> belongs)
            {
                if (threads.Where(belongs).OrderByDescending(t => t.UpdatedAt).Select(t => new ThreadRow(t, pulses.GetValueOrDefault(t.Id))).ToList() is { Count: > 0 } rows) Groups.Add(new(title, rows));
            }
            foreach (var (title, states) in Order)
                // A thread that was stopped is not done, although it is as idle as one that finished.
                if (states[0] == ThreadState.Idle) { Group("Stopped", t => t is { State: ThreadState.Idle, Stopped: true }); Group("Finished", t => t is { State: ThreadState.Idle, Stopped: false }); }
                else Group(title, t => states.Contains(t.State));
            IsEmpty = threads.Count == 0;
            Replace(Memory, memory.Select(m => new MemoryRow(m.Path, When(m.UpdatedAt), m.Content)));
            Replace(Schedules, _store.Schedules);
            if (_store.ListFiles() is var files && !files.SequenceEqual(Files.Select(f => f.Label!))) Replace(Files, files.Select(f => new ResultFile(Path.Combine(_store.FilesDirectory, f)) { Label = f }));
            if (Selected is { } s) Show(threads.FirstOrDefault(t => t.Id == s.Id), pulses.GetValueOrDefault(s.Id));
        }
        catch (Exception e) when (e is ProjectException or IOException or System.Text.Json.JsonException) { /* Another process is writing. The next tick reads again. */ _seen = ""; }
    }

    [ObservableProperty] public partial string ThreadTokens { get; private set; } = "";
    [ObservableProperty] public partial string ThreadCost { get; private set; } = "";
    [ObservableProperty] public partial string TotalTokens { get; private set; } = "";
    [ObservableProperty] public partial string TotalCost { get; private set; } = "";
    [ObservableProperty] public partial string? CostNote { get; private set; }

    /// <summary>Each thread has its own conversation, so the coordinator's usage alone is not what the project used.</summary>
    private void ShowUsage(IReadOnlyList<ProjectThread> all)
    {
        static ThreadUsage Sum(IEnumerable<ThreadUsage> usage) => usage.Aggregate(new ThreadUsage(0, 0, 0, 0, 0, false), (a, b) =>
            new(a.Input + b.Input, a.Output + b.Output, a.CacheRead + b.CacheRead, a.CacheWrite + b.CacheWrite, a.Cost + b.Cost, a.HasEstimates || b.HasEstimates, a.UnpricedTokens + b.UnpricedTokens));
        var threads = Sum(all.Select(t => t.Usage).OfType<ThreadUsage>());
        var total = Sum([_coordinator.Used, threads]);
        (ThreadTokens, ThreadCost) = (SessionViewModel.InOut(threads), SessionViewModel.Cost(threads));
        (TotalTokens, TotalCost) = (SessionViewModel.InOut(total), SessionViewModel.Cost(total));
        CostNote = string.Join(' ', new[] { SessionViewModel.Note(total), all.Any(t => t.State == ThreadState.Working) ? "A working thread is counted when it finishes its turn." : null }.OfType<string>());
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        // An unchanged list keeps its place, its selection and what is open in it.
        var next = items.ToList();
        if (target.SequenceEqual(next)) return;
        target.Clear();
        foreach (var i in next) target.Add(i);
    }

    public static string When(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        var ago = DateTimeOffset.Now - local;
        return ago.TotalMinutes < 1 ? "now" : ago.TotalMinutes < 60 ? $"{(int)ago.TotalMinutes} min ago" : local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("d MMM");
    }

    // ---- One thread ----

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelected))] public partial ThreadRow? Selected { get; private set; }
    public bool HasSelected => Selected is not null;
    public ObservableCollection<StepRow> Steps { get; } = [];
    public ObservableCollection<AnswerRow> Answers { get; } = [];
    public ObservableCollection<MessageRow> Messages { get; } = [];
    public ObservableCollection<ActivityRow> Activity { get; } = [];
    /// <summary>What the thread was asked to do. It is long, so it stays folded.</summary>
    [ObservableProperty] public partial string? Brief { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial string? StatusText { get; private set; }
    /// <summary>Set when a working thread has been silent for long: what may be wrong and what helps.</summary>
    [ObservableProperty] public partial string? Warning { get; private set; }
    [ObservableProperty] public partial string? StatusIcon { get; private set; }
    [ObservableProperty] public partial bool IsWorking { get; private set; }
    [ObservableProperty] public partial bool HasFailed { get; private set; }
    [ObservableProperty] public partial bool HasActivity { get; private set; }
    [ObservableProperty] public partial string? Question { get; private set; }
    [ObservableProperty] public partial string? Place { get; private set; }
    [ObservableProperty] public partial string? PullRequestUrl { get; private set; }
    [ObservableProperty] public partial string Reply { get; set; } = "";
    [ObservableProperty] public partial bool CanAccept { get; private set; }
    [ObservableProperty] public partial bool CanStop { get; private set; }
    [ObservableProperty] public partial bool CanContinue { get; private set; }
    [ObservableProperty] public partial bool CanResolve { get; private set; }
    [ObservableProperty] public partial bool CanReopen { get; private set; }

    [RelayCommand] private void Open(ThreadRow row) { Reply = ""; Show(row.Thread, _store.ReadPulse(row.Id)); }
    [RelayCommand] private void Back() => Selected = null;

    /// <summary>A mention of a thread was clicked, so its side must be visible.</summary>
    public event Action? ThreadOpened;

    // A thread can be mentioned before the next refresh has seen it.
    public string? TitleOf(int id) => _titles.GetValueOrDefault(id) ?? Read(id)?.Title;

    public void Open(int id)
    {
        if (Read(id) is not { } thread) return;
        // An answer that is being written to this thread stays.
        if (Selected?.Id != id) Open(new ThreadRow(thread));
        ThreadOpened?.Invoke();
    }

    private ProjectThread? Read(int id)
    {
        try { return _store.TryGetThread(id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    private void ShowStatus(ProjectThread? t, ThreadPulse? pulse)
    {
        if (t is null) return;
        var now = DateTimeOffset.UtcNow;
        IsWorking = t.State == ThreadState.Working;
        HasFailed = t.State == ThreadState.Failed;
        Status = t.State switch
        {
            ThreadState.Working => pulse is null ? "Working" : $"Working for {ThreadRow.For(now - pulse.RunAt)}",
            ThreadState.Idle => t.Stopped ? "Stopped" : "Finished",
            _ => Views.Converters.ToSentence(ProjectView.Name(t.State)),
        };
        StatusIcon = t.State switch
        {
            ThreadState.Working => null, ThreadState.Failed or ThreadState.Interrupted => "triangle-alert", ThreadState.WaitingOnYou => "circle-question-mark", ThreadState.Queued => "clock",
            ThreadState.Suggested => "sparkles", ThreadState.Idle when t.Stopped => "square", _ => "check",
        };
        StatusText = t.State switch
        {
            ThreadState.Working when pulse is not null => $"{ThreadRow.Doing(pulse)}{(now - pulse.Since is { TotalSeconds: >= 10 } d ? $", {ThreadRow.For(d)}" : "")}",
            ThreadState.Failed => t.Error,
            ThreadState.Interrupted => "TauSharp closed while this thread was working. Continue picks it up where it was.",
            ThreadState.Idle when t.Stopped => "Its files and its conversation are kept. Continue it, or write what to do differently.",
            ThreadState.Queued => IsPaused ? "The project is paused." : "It starts when another thread finishes.",
            ThreadState.Suggested => "It starts when you agree.",
            _ => null,
        };
        Warning = !IsWorking || ThreadRow.Quiet(pulse) is not { } quiet ? null
            : pulse!.Tool is null ? $"The model has sent nothing for {quiet}. The request ends by itself after a while and is tried again."
            : $"The command has shown nothing new for {quiet}. It may just take long, or wait for a window to be closed. Stop ends it and keeps the work.";
    }

    private (int Thread, string? Decision) _answersOf;

    private void Show(ProjectThread? t, ThreadPulse? pulse)
    {
        Selected = t is null ? null : new(t);
        if (t is null) return;
        ShowStatus(t, pulse);
        Replace(Activity, _store.ReadActivity(t.Id, 30).Reverse().Select(a => a.Kind switch
        {
            ActivityKind.Tool when a.Tool is { } tool => new ActivityRow(ToolText.Label(tool).Icon, ToolText.Label(tool).Verb, ToolText.Shorten(a.Text, t.Workspace ?? t.Directory), When(a.At), false),
            ActivityKind.Problem => new("triangle-alert", "", a.Text, When(a.At), true),
            ActivityKind.Text => new("message-square", "", ToolText.OneLine(a.Text), When(a.At), false),
            _ => new("wrench", "", a.Text, When(a.At), false),
        }));
        HasActivity = Activity.Count > 0;
        Replace(Steps, t.Steps.Select(s => new StepRow(s.Text, s.Status == "done", s.Status == "doing")));
        var decision = t.Decisions.FirstOrDefault();
        Question = decision?.Question;
        // Rows that stay the same are kept: new ones would take the keyboard away from an answer at each refresh.
        if (_answersOf != (t.Id, decision?.Id)) Replace(Answers, (decision?.Options ?? []).Select((o, i) => new AnswerRow(o, decision!.Recommended == i, new AsyncRelayCommand(() => RunAsync($"/thread answer {t.Id} {i + 1}")))));
        _answersOf = (t.Id, decision?.Id);
        (Brief, var messages) = Read(_store, t);
        Replace(Messages, messages);
        Place = t.Branch is { } b ? $"Branch {b}" : t.Directory;
        PullRequestUrl = t.PullRequest?.Url;
        var verbs = Verbs(t);
        (CanAccept, CanStop, CanContinue, CanReopen, CanResolve) = (verbs.Contains("accept"), verbs.Contains("stop"), verbs.Contains("continue"), verbs.Contains("reopen"), verbs.Contains("resolve"));
    }

    /// <summary>What a thread was asked to do, and what was said since.</summary>
    internal static (string Brief, IReadOnlyList<MessageRow> Messages) Read(ProjectStore store, ProjectThread t)
    {
        var transcript = store.ReadTranscript(t.Id, 40);
        // The first message repeats the task, with the person's own words when some were attached.
        var brief = transcript.FirstOrDefault(m => m.From != Author.Thread && Prompts.Readable(m.Text).StartsWith(t.Task.Trim(), StringComparison.Ordinal));
        return (brief is null ? t.Task : Prompts.Readable(brief.Text),
            [.. transcript.Where(m => m != brief).Select(m => new MessageRow(m.From switch { Author.Person => "You", Author.Thread => m.FromName ?? "This thread", Author.Outside => m.FromName ?? "Another conversation", Author.Coordinator => "Coordinator", _ => "TauSharp" }, When(m.At), Prompts.Readable(m.Text), m.From == Author.Person))]);
    }

    /// <summary>The <c>/thread</c> commands that make sense for a thread now.</summary>
    internal static IReadOnlyList<string> Verbs(ProjectThread t) =>
    [
        .. t.State == ThreadState.Suggested ? ["accept"] : (string[])[],
        .. t.State is ThreadState.Working or ThreadState.Queued ? ["stop"] : (string[])[],
        .. t.State is ThreadState.Interrupted or ThreadState.Failed || t is { State: ThreadState.Idle, Stopped: true } ? ["continue"] : (string[])[],
        .. t.State is ThreadState.Idle or ThreadState.ReadyForReview or ThreadState.WaitingOnYou or ThreadState.Failed or ThreadState.Interrupted ? ["resolve"] : (string[])[],
        .. t.State == ThreadState.Resolved ? ["reopen"] : (string[])[],
    ];

    [RelayCommand]
    private async Task SendReply()
    {
        if (Selected is not { } s || Reply.Trim() is not { Length: > 0 } text) return;
        Reply = "";
        await RunAsync(Question is not null ? $"/thread answer {s.Id} {text}" : $"/thread send {s.Id} {text}");
    }

    [RelayCommand] private Task Thread(string verb) => Selected is { } s ? RunAsync($"/thread {verb} {s.Id}") : Task.CompletedTask;
    [RelayCommand] private Task TogglePause() => RunAsync(IsPaused ? "/project resume" : "/project pause");
    [RelayCommand] private void SaveInstructions()
    {
        try { _store.Instructions = Instructions; SavedInstructions = Instructions; }
        catch (ProjectException e) { _coordinator.UI.Notify(e.Message, Extensibility.NotifyLevel.Error); }
    }

    internal async Task RunAsync(string command)
    {
        if (_coordinator.Conversation is not { } c) return;
        await _coordinator.RunAsync(() => c.SubmitAsync(command, [], Extensibility.MessageDelivery.Steer));
        Refresh();
    }

    public void Dispose() => _timer.Stop();
}
