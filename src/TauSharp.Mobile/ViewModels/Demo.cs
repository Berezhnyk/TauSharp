using System.Text;
using Avalonia.Platform;
using TauSharp.Remote;

namespace TauSharp.Mobile.ViewModels;

/// <summary>
/// A computer that exists only in the app, with made-up conversations. It shows people, and those who check the app for the App Store,
/// what the app does before they have TauSharp on a computer. It speaks the same messages as a real one, and nothing leaves the phone.
/// </summary>
/// <param name="send">Must hand the messages over later and in order, because the app may still be busy with its own one.</param>
internal sealed class Demo(Action<ToPhone> send) : IDisposable
{
    public const string Name = "Demo computer";
    private const string Shop = "shop", Garden = "garden-planner";
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(700), Word = TimeSpan.FromMilliseconds(35);

    private sealed class Talk(string id, RowKind kind, string title, string? folder, int minutes)
    {
        public string Id => id;
        public RowKind Kind => kind;
        public string Title { get; set; } = title;
        public string? Folder => folder;
        /// <summary>How long ago it changed.</summary>
        public int Minutes { get; set; } = minutes;
        public bool IsArchived { get; set; }
        public bool IsUnread { get; set; }
        public List<Item> Items { get; } = [];
        public List<string> Queue { get; } = [];
        public Question? Question { get; set; }
        /// <summary>What the agent does once the question has an answer.</summary>
        public Func<string, Task>? Answered { get; set; }
        public List<Work>? Threads { get; init; }
        public string Model { get; set; } = "large";
        public string? Effort { get; set; } = "medium";
        /// <summary>Set while the agent works.</summary>
        public CancellationTokenSource? Running { get; set; }
        public string When => Minutes switch { 0 => "now", < 60 => $"{Minutes} min", < 1440 => $"{Minutes / 60} h", _ => $"{Minutes / 1440} d" };
    }

    private enum WorkState { NeedsYou, Working, Stopped, Done }
    private sealed class Work(int id, string title, WorkState state, string task)
    {
        public int Id => id;
        public string Title => title;
        public string Task => task;
        public WorkState State { get; set; } = state;
        public string? Detail { get; set; }
        public string? Question { get; set; }
        public IReadOnlyList<string> Choices { get; init; } = [];
        public IReadOnlyList<ThreadStep> Steps { get; set; } = [];
        public List<ThreadMessage> Messages { get; } = [];
    }

    private static readonly ModelList Models = new([
        new("large", "Large", "Demo", "Thinks longer", ["low", "medium", "high"], "medium"),
        new("small", "Small", "Demo", "Answers faster", ["off", "low"], "low"),
    ], "large");
    private static readonly SharedFile Chart = new("chart", "orders.png", "Image, 27 KB", "image", IsPicture: true), Report = new("report", "report.md", "Markdown, 1 KB", "file-text", IsText: true);
    private const string ReportText = """
        # Orders in the last eight weeks

        Orders grew from **118** to **204** a week.

        | Week | Orders | Paid by card |
        | --- | ---: | ---: |
        | 1 | 118 | 71 % |
        | 4 | 149 | 74 % |
        | 8 | 204 | 78 % |

        ## What stands out

        - The new search page went live in week 5, and orders rose in each week after it.
        - One in nine carts is given up at the choice of the delivery day.

        ## What to do next

        1. Show the earliest delivery day first.
        2. Look at the numbers again in two weeks.
        """;

    private readonly CancellationTokenSource _end = new();
    private readonly Dictionary<int, (string? Output, string? Patch)> _details = [];
    private readonly List<Talk> _talks = [];
    private int _view, _lastItem, _lastTalk, _lastQuestion;
    private Talk? _open;
    private int? _thread;

    public void Start() { Fill(); SendOverview(true); }
    public void Dispose() => _end.Cancel();

    // ---- What the phone wants ----

    public void Receive(ToComputer message)
    {
        switch (message)
        {
            case Open o when _talks.FirstOrDefault(t => t.Id == o.Id) is { } talk: talk.IsUnread = false; Show(o.View, talk); SendOverview(); break;
            case Open o: send(new Closed(o.View)); break;
            case StartNew n:
                var started = new Talk($"new{++_lastTalk}", n.Folder is null ? RowKind.Conversation : RowKind.Session, Shorten(n.Text ?? ""), n.Folder, 0) { Model = n.Model ?? "large", Effort = n.Effort };
                _talks.Insert(0, started);
                Show(n.View, started);
                send(new Heard(n.Number));
                Say(started, n.Text ?? "");
                break;
            case Leave: (_open, _thread) = (null, null); break;
            case Say s when _open is { } talk: send(new Heard(s.Number)); Say(talk, s.Text); break;
            case StopWork when _open is { } talk: Stop(talk); break;
            case Choose c when _open is { } talk:
                (talk.Model, talk.Effort) = (c.Model ?? talk.Model, c.Effort ?? (c.Model is null ? talk.Effort : null));
                SendState();
                break;
            case Answer a when _open is { Question: { } q } talk && q.Id == a.Question:
                talk.Question = null;
                var answered = talk.Answered;
                talk.Answered = null;
                if (a.Choice is { } i && q.Choices.ElementAtOrDefault(i) is { } choice && answered is not null) _ = answered(choice);
                SendState(); SendOverview();
                break;
            case GetDetails g: var (output, patch) = _details.GetValueOrDefault(g.Item); send(new Details(_view, g.Item, output, patch)); break;
            case GetFile g: SendFile(g); break;
            case FindFile f: send(new FoundFile(_view, f.Link, new[] { Chart, Report }.FirstOrDefault(x => f.Link.EndsWith(x.Name, StringComparison.Ordinal)))); break;
            case OpenThread t: _thread = t.Id; SendThread(); break;
            case ThreadAction t: if (t.Number > 0) send(new Heard(t.Number)); Act(t); break;
        }
    }

    private void Show(int view, Talk talk)
    {
        (_view, _open, _thread) = (view, talk, null);
        SendState();
        send(new Items(view, true, [.. talk.Items]));
    }

    private void Say(Talk talk, string text)
    {
        (talk.IsArchived, talk.Minutes) = (false, 0);
        if (talk.Running is not null) { talk.Queue.Add(text); SendState(); return; }
        Add(talk, ItemKind.You, text);
        _ = WorkAsync(talk, async ct =>
        {
            await Task.Delay(Step, ct);
            await WriteAsync(talk, $"This is the demo, so no agent reads your message. With TauSharp on your own computer, an agent would start on it now{(talk.Folder is null ? "" : $" in **{talk.Folder}**")}, and you would see here what it does.\n\nTo use it for real, open **Demo computer** on the first page, end the demo and follow the three steps there.", ct);
        });
    }

    private void Stop(Talk talk)
    {
        talk.Running?.Cancel();
        if (talk.Queue.Count == 0) return;
        send(new Returned(_view, string.Join("\n\n", talk.Queue)));
        talk.Queue.Clear();
        SendState();
    }

    private void Act(ThreadAction a)
    {
        if (_open?.Threads?.FirstOrDefault(t => t.Id == a.Id) is not { } t) return;
        void Go(string message, bool isYou) { t.Messages.Add(new(isYou ? "You" : "Agent", "now", message, isYou)); }
        switch (a.Verb)
        {
            case ThreadVerb.Choose when t.Question is not null && a.Choice is { } i && t.Choices.ElementAtOrDefault(i) is { } choice: Decide(choice); break;
            case ThreadVerb.Send when t.Question is not null && a.Text is { } text: Decide(text); break;
            case ThreadVerb.Send when a.Text is { } text: Go(text, true); Go("This is the demo, so no agent reads this. On your own computer, the thread would go on with your message.", false); break;
            case ThreadVerb.Stop: (t.State, t.Detail) = (WorkState.Stopped, "Stopped by you"); break;
            case ThreadVerb.Continue or ThreadVerb.Reopen: (t.State, t.Detail) = (WorkState.Working, "Going on"); break;
            case ThreadVerb.Resolve: (t.State, t.Detail) = (WorkState.Done, "Marked as done by you"); break;
        }
        SendThread(); SendState(); SendOverview();

        void Decide(string answer)
        {
            Go(answer, true);
            Go("Thanks, I go on with that.", false);
            (t.Question, t.State, t.Detail) = (null, WorkState.Working, "Building the choice of a delivery day");
            t.Steps = [.. t.Steps.Select(s => s.IsCurrent ? s with { IsDone = true, IsCurrent = false } : s)];
        }
    }

    // ---- What the agent does ----

    private Item Add(Talk talk, ItemKind kind, string text, string? icon = null, string? verb = null, StepState state = StepState.None, string? output = null, string? patch = null, int added = 0, int removed = 0, IReadOnlyList<SharedFile>? files = null)
    {
        var item = new Item(++_lastItem, kind, text, icon, verb, state, null, added, removed, output is not null || patch is not null, Files: files);
        if (item.HasDetails) _details[item.Id] = (output, patch);
        talk.Items.Add(item);
        if (_open == talk) send(new Items(_view, false, [item]));
        return item;
    }

    private async Task WorkAsync(Talk talk, Func<CancellationToken, Task> work)
    {
        var running = talk.Running = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
        Changed();
        try { await work(running.Token); }
        catch (OperationCanceledException) { if (!_end.IsCancellationRequested) Add(talk, ItemKind.Notice, "Stopped", "info"); }
        talk.Running = null;
        running.Dispose();
        if (_end.IsCancellationRequested) return;
        if (_open != talk) talk.IsUnread = true;
        Changed();
        if (talk.Queue.Count == 0) return;
        var next = talk.Queue[0];
        talk.Queue.RemoveAt(0);
        Say(talk, next);

        void Changed() { if (_open == talk) SendState(); SendOverview(); }
    }

    private async Task WriteAsync(Talk talk, string text, CancellationToken ct)
    {
        var item = Add(talk, ItemKind.Text, "");
        foreach (var word in text.Split(' '))
        {
            var more = item.Text.Length == 0 ? word : " " + word;
            var at = talk.Items.IndexOf(item);
            talk.Items[at] = item = item with { Text = item.Text + more };
            if (_open == talk) send(new MoreText(_view, item.Id, more));
            await Task.Delay(Word, ct);
        }
    }

    // ---- What the phone gets ----

    private void SendOverview(bool first = false)
    {
        Row Of(Talk t) => new(t.Id, t.Kind, t.Title, t.When, t.Running is not null || t.Threads?.Any(x => x.State == WorkState.Working) == true, t.Question is not null, t.IsUnread, t.Threads?.Count(x => x.State == WorkState.NeedsYou) ?? 0,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - t.Minutes * 60, t.IsArchived ? t.Folder : null);
        IReadOnlyList<Row> In(string? folder) => [.. _talks.Where(t => !t.IsArchived && t.Kind != RowKind.Project && t.Folder == folder).OrderBy(t => t.Minutes).Select(Of)];
        send(new Overview([.. _talks.Where(t => t.Kind == RowKind.Project).Select(Of)], new(null, "Conversations", In(null)), [new(Shop, Shop, In(Shop)), new(Garden, Garden, In(Garden))], true, first ? Models : null,
            new(null, "Archived", [.. _talks.Where(t => t.IsArchived).Select(Of)])));
    }

    private void SendState()
    {
        if (_open is not { } t) return;
        ThreadSection? Section(string title, params WorkState[] states)
        {
            var lines = t.Threads!.Where(x => states.Contains(x.State)).Select(x => new ThreadLine(x.Id, x.Title, NameOf(x.State), x.Detail, x.State == WorkState.Working, x.State == WorkState.NeedsYou)).ToList();
            return lines.Count > 0 ? new(title, lines) : null;
        }
        var sections = t.Threads is null ? null : new[] { Section("Needs you", WorkState.NeedsYou), Section("Working", WorkState.Working, WorkState.Stopped), Section("Done", WorkState.Done) }.OfType<ThreadSection>().ToList();
        var model = Models.Models.First(m => m.Id == t.Model);
        send(new ConversationState(_view, t.Id, t.Title, t.Threads is null ? t.Folder ?? "Conversation" : "Project", model.Name, false, t.Running is not null, null, false, [.. t.Queue], t.Question, null, null, sections, t.Model, t.Effort ?? model.Effort, true));
    }

    private static string NameOf(WorkState s) => s switch { WorkState.NeedsYou => "Asks you", WorkState.Working => "Working", WorkState.Stopped => "Stopped", _ => "Done" };

    private void SendThread()
    {
        if (_open?.Threads?.FirstOrDefault(t => t.Id == _thread) is not { } t) return;
        ThreadVerb[] can = t.State switch { WorkState.NeedsYou => [ThreadVerb.Resolve], WorkState.Working => [ThreadVerb.Stop, ThreadVerb.Resolve], WorkState.Stopped => [ThreadVerb.Continue, ThreadVerb.Resolve], _ => [ThreadVerb.Reopen] };
        send(new ThreadView(_view, t.Id, t.Title, NameOf(t.State), t.State == WorkState.NeedsYou ? null : t.Detail, t.Task, t.Question is null ? null : "d1", t.Question, t.Question is null ? [] : t.Choices, t.Question is null ? null : 0, t.Steps, [.. t.Messages], can));
    }

    private void SendFile(GetFile g)
    {
        byte[] data;
        if (g.File == Report.Id) data = Encoding.UTF8.GetBytes(ReportText);
        else
        {
            using var s = AssetLoader.Open(new("avares://TauSharp.Mobile/Assets/demo-orders.png"));
            using var copy = new MemoryStream();
            s.CopyTo(copy);
            data = copy.ToArray();
        }
        send(new FilePart(g.File, g.Small ? 0 : g.From, data.Length, "1", g.Small ? data : data[(int)Math.Min(g.From, data.Length)..], g.Small));
    }

    private static string Shorten(string text) { var line = text.Split('\n')[0]; return line.Length > 40 ? line[..40].TrimEnd() + "…" : line; }

    // ---- What is there at the start ----

    private void Fill()
    {
        var project = new Talk("p1", RowKind.Project, "Relaunch the shop", null, 4)
        {
            Threads = [
                new(1, "Let customers choose a delivery day", WorkState.NeedsYou, "Add a choice of the delivery day to the checkout.")
                {
                    Question = "The warehouse needs one day to pack. **How far ahead should customers be able to choose?**",
                    Choices = ["Two weeks", "Four weeks", "As far as they like"],
                    Steps = [new("Read how the checkout works", true, false), new("Agree how far ahead", false, true), new("Build the choice", false, false), new("Test it with old orders", false, false)],
                },
                new(2, "Speed up the product page", WorkState.Working, "The product page takes three seconds on a phone. Get it below one.")
                {
                    Detail = "Making the pictures smaller",
                    Steps = [new("Measure what takes long", true, false), new("Make the pictures smaller", false, true), new("Measure again", false, false)],
                },
                new(3, "Write the announcement", WorkState.Done, "Write a short announcement for the newsletter.") { Detail = "The text is in announcement.md" },
            ],
        };
        project.Threads[1].Messages.Add(new("Agent", "9 min", "Pictures are two thirds of the time. I make them as large as they show, and load those further down later.", false));
        project.Threads[2].Messages.Add(new("Agent", "2 h", "The announcement is ready. It is 120 words long and names the three changes that customers notice.", false));
        Add(project, ItemKind.You, "The new shop goes live on Monday. What is missing?");
        Add(project, ItemKind.Text, "Three things, and I started a thread for each:\n\n1. **Delivery day**: customers can't choose one yet. This one has a question for you.\n2. **Product page**: it takes three seconds on a phone. I am making the pictures smaller.\n3. **Announcement**: done, ready for you to read.\n\nIf you answer the question today, everything is ready on Friday.");

        var rounding = new Talk("s1", RowKind.Session, "Fix the total in the cart", Shop, 12) { IsUnread = true };
        Add(rounding, ItemKind.You, "A customer paid one cent too much. Find out why and fix it.");
        Add(rounding, ItemKind.Step, "src/cart.ts", "file-text", "Read", StepState.Done, output: "export function total(items: Item[]) {\n  return items.reduce((sum, i) => sum + Math.round(i.price * i.count * 1.19), 0);\n}");
        Add(rounding, ItemKind.Step, "src/cart.ts", "file-pen", "Edited", StepState.Done, added: 2, removed: 1,
            patch: "@@ -1,3 +1,4 @@\n export function total(items: Item[]) {\n-  return items.reduce((sum, i) => sum + Math.round(i.price * i.count * 1.19), 0);\n+  const net = items.reduce((sum, i) => sum + i.price * i.count, 0);\n+  return Math.round(net * 1.19);\n }");
        Add(rounding, ItemKind.Step, "npm test", "terminal", "Ran", StepState.Done, output: "42 passed");
        Add(rounding, ItemKind.Text, "The cart rounded the tax of **each line**, so several small amounts added up to a cent. It now adds the lines first and rounds once:\n\n```ts\nconst net = items.reduce(\n  (sum, i) => sum + i.price * i.count, 0);\nreturn Math.round(net * 1.19);\n```\n\nI added a test with the customer's cart. All 42 tests pass.");

        var numbers = new Talk("s2", RowKind.Session, "How are orders going?", Shop, 95);
        Add(numbers, ItemKind.You, "How did orders develop in the last eight weeks? Make a chart.");
        Add(numbers, ItemKind.Step, "orders.db", "terminal", "Ran", StepState.Done, output: "week  orders\n1     118\n2     126\n3     131\n4     149\n5     152\n6     171\n7     188\n8     204");
        Add(numbers, ItemKind.Text, "Orders grew from 118 to **204 a week**. Since the new search page went live in week 5, they have risen every week.\n\nThe chart is below, and the report says what I would do next.");
        Add(numbers, ItemKind.Notice, "", "file-text", files: [Chart, Report]);

        var dark = new Talk("s3", RowKind.Session, "Add a dark mode", Garden, 26);
        Add(dark, ItemKind.You, "Add a dark mode to the app.");
        Add(dark, ItemKind.Step, "src/theme", "search", "Searched", StepState.Done, output: "src/theme/colors.css\nsrc/theme/buttons.css");
        Add(dark, ItemKind.Text, "The colors are all in one file, so this is a small change. One thing is yours to decide.");
        dark.Question = new(++_lastQuestion, QuestionKind.Select, "When should the app be dark?", null, ["When the system is dark", "Only when someone turns it on", "Always"], null, null, false);
        dark.Answered = choice => WorkAsync(dark, async ct =>
        {
            Add(dark, ItemKind.Notice, $"You chose: {choice}", "check");
            await Task.Delay(Step, ct);
            Add(dark, ItemKind.Step, "src/theme/colors.css", "file-pen", "Edited", StepState.Done, added: 3, patch: "@@ -4,2 +4,5 @@\n   --paper: #ffffff;\n   --ink: #161615;\n+  --paper-dark: #1a1a19;\n+  --ink-dark: #f0f0ec;\n+  --line-dark: #383835;");
            await Task.Delay(Step, ct);
            await WriteAsync(dark, "Done. The dark colors have enough contrast for small text, and I checked every page with them.", ct);
        });

        var dinners = new Talk("c1", RowKind.Conversation, "Plan dinners for the week", null, 180);
        Add(dinners, ItemKind.You, "Plan five quick dinners without meat.");
        Add(dinners, ItemKind.Text, "Each takes at most 30 minutes:\n\n- **Monday**: lentil soup with lemon\n- **Tuesday**: pasta with roasted peppers\n- **Wednesday**: fried rice with egg and peas\n- **Thursday**: chickpea curry\n- **Friday**: flatbread with mushrooms\n\nThe curry is even better the next day, so make twice as much.");

        var old = new Talk("c2", RowKind.Conversation, "Names for the garden app", null, 4320) { IsArchived = true };
        Add(old, ItemKind.You, "Find a short name for an app that plans vegetable beds.");
        Add(old, ItemKind.Text, "My three favorites: **Beetroot**, **Rowbed** and **Seedline**. Beetroot is the easiest to remember.");

        _talks.AddRange([project, rounding, dark, numbers, dinners, old]);
    }
}
