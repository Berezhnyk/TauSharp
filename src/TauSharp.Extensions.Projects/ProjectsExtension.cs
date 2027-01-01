using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Agent;
using TauSharp.Extensibility;
using TauSharp.Projects;
using ThreadState = TauSharp.Projects.ThreadState;

namespace TauSharp.Extensions.Projects;

/// <summary>
/// Adds projects to TauSharp: a conversation that coordinates threads, with shared memory. A session becomes
/// the coordinator with <c>/project open</c>, <c>/project new</c> or <c>--project</c>. Other sessions get
/// the commands, and can look into projects and exchange messages with them.
/// </summary>
/// <param name="engine">Shared by all sessions of the process.</param>
public sealed partial class ProjectsExtension(ProjectEngine engine) : IExtension, ICoordinatorSink, ICoordinatorContext, ICommandUi
{
    private const string EntryType = "project";
    private const string ViewType = "project-view";
    private const string EventType = "project-event";
    private const string MailType = "conversation-message";
    /// <summary>The coordinator hands changes to threads, so it goes without the built-in tools that make them.</summary>
    private static readonly string[] Withheld = ["bash", "edit", "write"];

    private IExtensionApi _tau = null!;
    private IExtensionContext? _context;
    private ProjectCatalog _catalog = null!;
    private Mailbox? _mailbox;
    /// <summary>The project this session coordinates, or null in an ordinary session.</summary>
    private RunningProject? _project;
    private Conversation _conversation = new();
    private IDisposable? _attachment;
    private List<string> _projectTools = [];
    /// <summary>Tools to turn on again when the project is closed.</summary>
    private IReadOnlyList<string> _withheld = [];
    private readonly List<string> _personMessages = [];
    private int? _focus;
    private IReadOnlyList<string> _widget = [];

    public Task InitializeAsync(IExtensionApi tau)
    {
        _tau = tau;
        tau.RegisterFlag("project", FlagType.String, "Open this project, by name, as its coordinator");
        tau.RegisterEntryRenderer(ViewType, (data, theme) => new TextBlock((string?)data?["text"] ?? ""));
        tau.RegisterMessageRenderer(EventType, (view, theme) => new TextBlock(EventHeadlines(view), s => theme.Fg("muted", s)));
        tau.RegisterMessageRenderer(MailType, (view, theme) => new TextBlock($"Message from “{(string?)view.Details?["from"]}”:\n{(string?)view.Details?["text"]}", s => theme.Fg("muted", s)));
        tau.RegisterCommand("project", new()
        {
            Description = "Coordinate threads that share instructions and memory",
            ArgumentHint = "[new|open|close|list|...]",
            Handler = (args, context) => RunAsync(context, () => ProjectCommandAsync(args, context)),
            Complete = (typed, _) => Task.FromResult(Completions(typed, ["new", "open", "close", "list", "unarchive", "delete", .. ProjectCommands.ProjectHelp.SelectMany(h => Verbs(h.Usage))])),
        });
        tau.RegisterCommand("thread", new()
        {
            Description = "Read, answer and steer the project's threads",
            ArgumentHint = "[<id>|open|answer|send|...]",
            Handler = (args, context) => RunAsync(context, () => Commands().ThreadAsync(args)),
            Complete = (typed, _) => Task.FromResult(Completions(typed, ProjectCommands.ThreadHelp.SelectMany(h => Verbs(h.Usage)))),
        });
        tau.On<SessionStartEvent>(OnSessionStartAsync);
        tau.On<SessionShutdownEvent>(OnSessionShutdownAsync);
        tau.On<InputEvent>(OnInputAsync);
        tau.On<BeforeAgentStartEvent>((e, context) =>
        {
            // A named section: the harness sends only what changed, so new memory doesn't resend the whole prompt.
            if (_project is { } p) e.SystemPrompt.Sections["project_coordinator"] = Prompts.Coordinator(p.Host.Store);
            else if (Text.IsInside(_mailbox!.Conversations.FilesDirectory, context.Cwd)) e.SystemPrompt.Sections["conversation"] = Prompts.WithoutFolder(context.Cwd);
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }

    // Session lifecycle

    private async Task OnSessionStartAsync(SessionStartEvent e, IExtensionContext context)
    {
        _context = context;
        _catalog = new(Path.Combine(context.AgentDir, "projects"));
        _mailbox = new(ConversationDirectory.In(context.AgentDir), context.Session, Deliver);
        _tau.RegisterTool(ToolAdapter.ToDefinition(OutsideTools.Look(_catalog, _mailbox.Conversations)));
        // Without a person nobody could allow a message, and without a lasting conversation no answer would arrive.
        if (context.HasUI) _tau.RegisterTool(ToolAdapter.ToDefinition(OutsideTools.Message(_catalog, _mailbox.Conversations, Self, ((ICoordinatorContext)this).ChooseAsync)));
        var previous = engine.Continue(e, context.Session);
        if (previous is not null) _conversation = previous;
        // Threads outlive /new and /reload, but the API that starts their sessions belongs to the current session.
        foreach (var p in _conversation.Projects) p.Sessions.Use(_tau, context);
        string? wanted = null;
        if (previous is null && e.Reason is SessionStartReason.Startup or SessionStartReason.Resume) wanted = _tau.GetFlag("project") as string;
        // A fresh session after a coordinator continues to coordinate, from memory instead of history.
        if (string.IsNullOrEmpty(wanted) && e.Reason is SessionStartReason.New) wanted = _conversation.Coordinating;
        if (string.IsNullOrEmpty(wanted))
            wanted = LastProject(context);
        if (_conversation.Projects.Where(p => p.Host.Store.Id != wanted).Select(p => p.Host.Store.Project.Name).ToList() is { Count: > 0 } others)
            context.UI.Notify($"Still running in the background: {string.Join(", ", others)}. /project open <name> returns to it.");
        if (string.IsNullOrEmpty(wanted)) { _mailbox.Listen(); return; }
        try
        {
            await OpenAsync(_catalog.Find(wanted) ?? throw new ProjectException($"There is no project \"{wanted}\"."), remember: LastProject(context) != wanted);
        }
        catch (ProjectException x) { context.UI.Notify(x.Message, NotifyLevel.Warning); }
    }

    /// <summary>Who this conversation is to others: its project, or itself.</summary>
    private Correspondent? Self()
    {
        if (_project is { } p) return Correspondent.Of(p.Host.Store);
        Introduce(null);
        return _mailbox?.Self is { } c ? Correspondent.Of(_mailbox.Conversations, c) : null;
    }

    /// <summary>Makes an ordinary conversation known, so that others can write to it. Its first message is its title until it gets a name.</summary>
    private void Introduce(string? text)
    {
        if (_project is not null || _context is not { HasUI: true } context || _mailbox is not { } box) return;
        try { box.Introduce(_tau.SessionName ?? box.Self?.Title ?? text ?? "Conversation", context.Cwd); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { context.UI.Notify($"Other conversations can't write to this one: {e.Message}", NotifyLevel.Warning); }
    }

    private void Deliver(Mail m) =>
        _tau.SendMessage(new CustomMessageInput(MailType, Prompts.Outside(m.FromName, m.From, m.Text), Details: new JsonObject { ["from"] = m.FromName, ["text"] = m.Text }), MessageDelivery.FollowUp, triggerTurn: true);

    private static JsonNode? LastEntry(IExtensionContext context) =>
        context.Session.LastEntryOf(EntryType)?["data"];

    private static string? LastProject(IExtensionContext context) => (string?)LastEntry(context)?["id"];

    private async Task OnSessionShutdownAsync(SessionShutdownEvent e, IExtensionContext context)
    {
        _conversation.Coordinating = _project?.Host.Store.Id;
        _mailbox?.Dispose();
        Detach();
        if (e.Reason == SessionShutdownReason.Quit) await engine.CloseAllAsync(_conversation);
        else engine.HandOver(_conversation, context.Session);
    }

    private async Task OpenAsync(ProjectStore store, bool remember)
    {
        var context = _context!;
        // Threads need this process to stay up, which it does only in interactive and RPC mode.
        if (!context.HasUI) throw new ProjectException("Projects need interactive or RPC mode.");
        var running = await engine.OpenAsync(store, _catalog, _mailbox!.Conversations, _conversation, _tau, context)
            ?? throw new ProjectException($"\"{store.Project.Name}\" is open in another tausharp process.");
        if (_project is not null) RemoveTools();
        Detach();
        _project = running;
        // From now on it is the project that others write to.
        _mailbox.Forget();
        var active = _tau.GetActiveTools();
        var withheld = active.Intersect(Withheld).ToList();
        // A reopened session starts with the reduced set, so what to give back is kept in the session file.
        _withheld = withheld.Count == 0 && LastEntry(context)?["withheld"] is JsonArray saved ? [.. saved.Select(t => (string)t!)] : withheld;
        var tools = ProjectTools.ForCoordinator(running.Host, this).Select(ToolAdapter.ToDefinition).ToList();
        foreach (var t in tools) _tau.RegisterTool(t);
        _projectTools = [.. tools.Select(t => t.Name)];
        _tau.SetActiveTools(active.Except(Withheld).Union(_projectTools));
        if (store.Project.Settings.CoordinatorModel is { } wanted)
        {
            if (ToolAdapter.FindModel(context.Models, wanted) is { } model) await _tau.SetModelAsync(model);
            else context.UI.Notify($"There is no model \"{wanted}\", so the current one stays.", NotifyLevel.Warning);
        }
        running.Host.Changed += UpdateWidget;
        running.Host.Noticed += OnNotice;
        if (remember) _tau.AppendEntry(EntryType, new JsonObject { ["id"] = store.Id, ["withheld"] = new JsonArray([.. _withheld.Select(t => (JsonNode)t)]) });
        _attachment = running.Host.Attach(this);
        UpdateWidget();
    }

    private void Detach()
    {
        if (_project is not { } p) return;
        p.Host.Changed -= UpdateWidget;
        p.Host.Noticed -= OnNotice;
        _attachment?.Dispose();
        _project = null;
        _focus = null;
        _widget = [];
        _context?.UI.SetWidget("project", (IReadOnlyList<string>?)null);
        _context?.UI.SetStatus("project-thread", null);
    }

    private async Task LeaveAsync()
    {
        var project = Project();
        var busy = project.Host.Store.ListThreads().Count(t => t.State == ThreadState.Working);
        if (busy > 0 && !await ConfirmAsync("Close the project?", $"{busy} running thread(s) stop and can continue later.")) return;
        await EndAsync(project);
        Show("Closed the project. This is a normal session again.");
    }

    private async Task EndAsync(RunningProject project)
    {
        Detach();
        RemoveTools();
        _tau.AppendEntry(EntryType, new JsonObject { ["id"] = "" });
        await engine.CloseAsync(project);
    }

    private void RemoveTools()
    {
        foreach (var t in _projectTools) _tau.UnregisterTool(t);
        _tau.SetActiveTools(_tau.GetActiveTools().Except(_projectTools).Union(_withheld));
        _projectTools = [];
    }

    private async Task OnInputAsync(InputEvent e, IExtensionContext context)
    {
        if (e.Source == "extension" || string.IsNullOrWhiteSpace(e.Text)) return;
        if (_project is not { } p) { Introduce(e.Text); return; }
        if (_focus is { } id && !e.Text.StartsWith('/'))
        {
            e.Handled = true;
            if (e.Images.Count > 0) context.UI.Notify("Images can't be sent to a thread yet. Put the file in the project's files instead.", NotifyLevel.Warning);
            try { await p.Host.MessageThreadAsync(id, Author.Person, e.Text); Show($"You to #{id}: {e.Text}"); }
            catch (ProjectException x) { context.UI.Notify(x.Message, NotifyLevel.Error); }
            return;
        }
        // Kept word for word, so the coordinator can attach what the person said instead of retelling it.
        lock (_personMessages)
        {
            _personMessages.Add(e.Text);
            if (_personMessages.Count > 20) _personMessages.RemoveAt(0);
        }
    }

    // Commands

    private async Task ProjectCommandAsync(string args, IExtensionCommandContext context)
    {
        var space = args.Trim().IndexOf(' ');
        var verb = space < 0 ? args.Trim() : args.Trim()[..space];
        var rest = space < 0 ? "" : args.Trim()[(space + 1)..].Trim();
        switch (verb)
        {
            case "new":
                if (rest.Length == 0) rest = await context.UI.InputAsync("Project name") ?? "";
                if (rest.Trim().Length == 0) return;
                var goal = await context.UI.InputAsync("Goal", "One line, or leave empty");
                var created = _catalog.Create(rest, goal, [context.Cwd]);
                await OpenAsync(created, remember: true);
                Show($"Created {rest}. Describe the work, and it is split into threads. /project instructions sets rules for all of them.");
                break;
            case "open":
                var store = rest.Length > 0 ? _catalog.Find(rest) : await PickAsync(context);
                if (store is null) { if (rest.Length > 0) throw new ProjectException($"There is no project \"{rest}\"."); return; }
                await OpenAsync(store, remember: true);
                await Commands().ProjectAsync("");
                break;
            case "close": await LeaveAsync(); break;
            case "list":
                Show(_catalog.List() is { Count: > 0 } all
                    ? string.Join('\n', all.Select(s => s.Project).Select(p => $"{p.Name}{(p.Archived ? " (archived)" : p.Paused ? " (paused)" : "")}: {string.Join(", ", p.Directories)}"))
                    : "No projects yet. /project new creates one.");
                break;
            case "rename":
                _catalog.Rename(Project().Host.Store, rest);
                UpdateWidget();
                Show($"The project is now called {Project().Host.Store.Project.Name}.");
                break;
            case "unarchive":
                (_catalog.Find(rest) ?? throw new ProjectException($"There is no project \"{rest}\".")).UpdateProject(p => p with { Archived = false, Paused = false });
                Show($"{rest} is back. /project open {rest} opens it.");
                break;
            case "delete":
                var doomed = _catalog.Find(rest) ?? throw new ProjectException($"There is no project \"{rest}\".");
                var kept = Directory.Exists(doomed.WorktreesDirectory) && Directory.EnumerateDirectories(doomed.WorktreesDirectory).Any()
                    ? $" Its worktrees go too, with any uncommitted changes in them: {doomed.WorktreesDirectory}" : "";
                if (!await ConfirmAsync($"Delete the project {doomed.Project.Name}?", $"Its threads, memory and files are deleted for good. Branches in your repositories stay.{kept}")) return;
                await _catalog.DeleteAsync(doomed);
                Show("Deleted.");
                break;
            case "" when _project is null:
                var here = _catalog.ForDirectory(context.Cwd).Select(p => p.Project.Name).ToList();
                Show(here.Count > 0 ? $"Projects for this directory: {string.Join(", ", here)}. /project open <name> opens one." : "No project is open. /project new creates one here.");
                break;
            default:
                await Commands().ProjectAsync(args);
                if (_project is { } p && p.Host.Store.Project.Archived) await EndAsync(p);
                break;
        }
    }

    private async Task<ProjectStore?> PickAsync(IExtensionContext context)
    {
        var open = _catalog.List().Where(p => !p.Project.Archived).ToList();
        if (open.Count == 0) throw new ProjectException("No projects yet. /project new creates one.");
        var name = await context.UI.SelectAsync("Open project", [.. open.Select(p => p.Project.Name)]);
        return open.FirstOrDefault(p => p.Project.Name == name);
    }

    private RunningProject Project() => _project ?? throw new ProjectException("No project is open. Use /project open or /project new.");

    private ProjectCommands Commands() => new(Project().Host, this);

    private static async Task RunAsync(IExtensionContext context, Func<Task> action)
    {
        try { await action(); }
        catch (ProjectException e) { context.UI.Notify(e.Message, NotifyLevel.Error); }
    }

    private static IEnumerable<string> Verbs(string usage) =>
        usage.Split('|').Select(v => v.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(w => !w.StartsWith('/') && !w.StartsWith('<') && !w.StartsWith('['))).OfType<string>();

    private static IReadOnlyList<CommandCompletion> Completions(string typed, IEnumerable<string> verbs) =>
        [.. verbs.Distinct().Where(v => v.StartsWith(typed, StringComparison.OrdinalIgnoreCase)).Select(v => new CommandCompletion(v))];

    // What the engine asks of this conversation

    Task ICoordinatorSink.DeliverAsync(string text, bool wake)
    {
        _tau.SendMessage(new CustomMessageInput(EventType, text), MessageDelivery.FollowUp, triggerTurn: wake);
        return Task.CompletedTask;
    }

    IReadOnlyList<string> ICoordinatorContext.PersonMessages { get { lock (_personMessages) return [.. _personMessages]; } }

    async Task<string?> ICoordinatorContext.ChooseAsync(string title, IReadOnlyList<string> options, CancellationToken ct) =>
        _context is { HasUI: true } c ? await c.UI.SelectAsync(title, options, new DialogOptions(Cancel: ct)) : null;

    public void Show(string text)
    {
        if (_context is { Mode: RunMode.Interactive }) _tau.AppendEntry(ViewType, new JsonObject { ["text"] = text });
        else _context?.UI.Notify(text);
    }

    public Task<bool> ConfirmAsync(string title, string message) => _context!.UI.ConfirmAsync(title, message);
    public Task<string?> EditAsync(string title, string text) => _context!.UI.EditorAsync(title, text);

    public void Focus(int? threadId)
    {
        _focus = threadId;
        _context?.UI.SetStatus("project-thread", threadId is null ? null : $"writing to thread #{threadId}, /thread back returns");
    }

    private void OnNotice(HostNotice n)
    {
        if (n.Kind == NoticeKind.Spoke) { if (n.ThreadId == _focus) Show($"#{n.ThreadId}: {n.Text}"); }
        else if (n.Kind is NoticeKind.NeedsYou or NoticeKind.Failed || (n.Kind == NoticeKind.Info && n.ThreadId != _focus))
            _context?.UI.Notify(n.Text, n.Kind == NoticeKind.Failed ? NotifyLevel.Error : NotifyLevel.Info);
    }

    private void UpdateWidget()
    {
        if (_project is not { } p || _context is not { } context) return;
        IReadOnlyList<string> lines;
        try { lines = ProjectView.Widget(p.Host.Store, p.Host.ActivityOf); }
        catch (ProjectException) { return; }
        if (lines.SequenceEqual(_widget)) return;
        _widget = lines;
        context.UI.SetWidget("project", lines);
    }

    internal static string EventHeadlines(CustomMessageView view)
    {
        var text = string.Join('\n', view.Content.OfType<TauSharp.Ai.TextContent>().Select(c => c.Text));
        if (view.Expanded) return text;
        var lines = Headline().Matches(text).Select(m =>
        {
            string Shown(string group) => System.Net.WebUtility.HtmlDecode(m.Groups[group].Value);
            // The person did not see this message anywhere else.
            if (m.Groups["from"].Success) return $"Message from “{Shown("from")}”:\n{Body(text, m.Index)}";
            return (m.Groups["thread"].Success ? $"#{m.Groups["thread"].Value} {Shown("title")}: " : "") + m.Groups["type"].Value.Replace("thread_", "").Replace('_', ' ');
        });
        return string.Join('\n', lines.DefaultIfEmpty(Text.OneLine(text, 200)));
    }

    private static string Body(string text, int at)
    {
        var start = text.IndexOf('\n', at) + 1;
        var end = text.IndexOf("\n</project_event>", start, StringComparison.Ordinal);
        return Prompts.Readable(end < 0 ? text[start..] : text[start..end]);
    }

    [GeneratedRegex("""^<project_event type="(?<type>\w+)"(?: thread="(?<thread>\d+)" title="(?<title>[^"]*)")?(?: from="(?<from>[^"]*)")?""", RegexOptions.Multiline)]
    private static partial Regex Headline();
}

internal static class ToolAdapter
{
    public static ToolDefinition ToDefinition(ProjectTool t) => new()
    {
        Name = t.Name,
        Label = t.Label,
        Description = t.Description,
        Parameters = t.Parameters,
        PromptSnippet = t.Description.Split(". ")[0].TrimEnd('.'),
        Execute = async (call, _, ct) =>
        {
            try { return ToolResult.Text(await t.Execute(JsonSerializer.SerializeToElement(call.Arguments), ct)); }
            catch (ProjectException e) { return ToolResult.Error(e.Message); }
        },
    };

    /// <summary>Finds a model by "provider/id" or by id alone, preferring one that has credentials.</summary>
    public static TauSharp.Ai.Model? FindModel(IModelView models, string wanted)
    {
        bool Matches(TauSharp.Ai.Model m) => $"{m.Provider}/{m.Id}".Equals(wanted, StringComparison.OrdinalIgnoreCase) || m.Id.Equals(wanted, StringComparison.OrdinalIgnoreCase);
        return models.Available.FirstOrDefault(Matches) ?? models.All.FirstOrDefault(Matches);
    }
}
