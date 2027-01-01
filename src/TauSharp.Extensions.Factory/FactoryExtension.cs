using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using TauSharp.Extensibility;
using TauSharp.Factory;
using TauSharp.Extensions.Projects;
using TauSharp.Projects;

namespace TauSharp.Extensions.Factory;

/// <summary>The <c>/factory</c> commands, and the progress of the jobs that this conversation has started.</summary>
/// <param name="engine">Shared by all sessions of the process.</param>
public sealed class FactoryExtension(FactoryEngine engine) : IExtension
{
    private const string ViewType = "factory-view";

    private static readonly (string Usage, string Help)[] Help =
    [
        ("run [options] <task>", "Give one agent a task that goes on without this conversation"),
        ("jobs", "All jobs"),
        ("job <id>", "The steps, files and cost of a job"),
        ("answer <id> <text or number>", "Answer its question"),
        ("cancel <id>", "Stop a job"),
        ("retry <id> [step]", "Run what failed again"),
        ("delete <id>", "Remove a job with its files and conversations"),
    ];
    private static readonly (string Usage, string Help)[] Options =
    [
        ("--no-cloud", "Refuse models of providers that are not marked as local"),
        ("--model <provider/id>", "Instead of the model of this conversation"),
        ("--cost <dollars>", "Ask before it costs more"),
        ("--wait", "Return when the job is done or asks something"),
    ];

    private IExtensionApi _tau = null!;
    private CancellationTokenSource? _watch;
    private FactoryClient Client => engine.Client;

    public Task InitializeAsync(IExtensionApi tau)
    {
        _tau = tau;
        tau.RegisterEntryRenderer(ViewType, (data, _) => new TextBlock((string?)data?["text"] ?? ""));
        tau.RegisterCommand("factory", new()
        {
            Description = "Jobs that go on without the conversation",
            ArgumentHint = "[run|jobs|job|answer|...]",
            Handler = async (args, context) =>
            {
                try { await RunAsync(args.Trim(), context); }
                catch (Exception e) when (e is FactoryException or ProjectException) { context.UI.Notify(e.Message, NotifyLevel.Error); }
            },
            Complete = (typed, _) => Task.FromResult<IReadOnlyList<CommandCompletion>>([.. Help.Select(h => h.Usage.Split(' ')[0]).Concat(Client.Workflows.Select(w => $"run {w.Name}")).Where(v => v.StartsWith(typed, StringComparison.OrdinalIgnoreCase)).Select(v => new CommandCompletion(v))]),
        });
        tau.On<SessionStartEvent>((e, context) =>
        {
            if (!context.HasUI) return Task.CompletedTask;
            _watch = new();
            _ = WatchAsync(context, _watch.Token);
            return Task.CompletedTask;
        });
        tau.On<SessionShutdownEvent>((_, _) => { _watch?.Cancel(); return Task.CompletedTask; });
        return Task.CompletedTask;
    }

    private async Task RunAsync(string args, IExtensionContext context)
    {
        var (verb, rest) = Split(args);
        switch (verb)
        {
            case "run": await StartAsync(rest, context); break;
            case "" or "jobs": Show(JobView.List(Client.Jobs()), context); break;
            case "job": Show(Details(Id(rest)), context); break;
            case "cancel": Client.Cancel(Id(rest)); Show($"Job {Id(rest)} is being cancelled.", context); break;
            case "retry":
                var (job, step) = Split(rest);
                Client.Retry(Id(job), step.Length > 0 ? step : null);
                Show($"Job {Id(job)} tries again.", context);
                break;
            case "answer":
                var (id, answer) = Split(rest);
                long? question = null;
                if (Split(answer) is (['#', .. var number], var text) && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var q)) (question, answer) = (q, text);
                Client.Answer(Id(id), answer, question);
                Show($"Answered job {Id(id)}.", context);
                break;
            case "delete":
                var doomed = Client.Get(Id(rest));
                if (!await context.UI.ConfirmAsync($"Delete job {doomed.Id}, {doomed.Title}?", "Its files and the conversations of its steps are deleted for good. git branches with commits stay.")) return;
                Client.Delete(doomed.Id);
                Show($"Job {doomed.Id} is being deleted.", context);
                break;
            default: Show(HelpText(), context); break;
        }
    }

    private string HelpText()
    {
        static string Lines(IEnumerable<(string Usage, string Help)> all) => string.Join('\n', all.Select(l => $"  {l.Usage,-36} {l.Help}"));
        var workflows = Client.Workflows.Count == 0 ? "" : $"\n\nWorkflows for /factory run:\n{Lines(Client.Workflows.Select(w => (w.Usage, w.Description)))}";
        return $"/factory\n{Lines(Help)}\n\nOptions of /factory run, before the task:\n{Lines(Options)}{workflows}";
    }

    private string Details(long id) { var job = Client.Get(id); return JobView.Details(job, Client.Artifacts(job), Client.Events(id)); }

    private async Task StartAsync(string args, IExtensionContext context)
    {
        bool noCloud = false, wait = false;
        string? wanted = null;
        decimal? cost = null;
        while (args.StartsWith("--", StringComparison.Ordinal))
        {
            (var option, args) = Split(args);
            switch (option)
            {
                case "--no-cloud": noCloud = true; break;
                case "--wait": wait = true; break;
                case "--model": (wanted, args) = Split(args); break;
                case "--cost":
                    (var amount, args) = Split(args);
                    cost = decimal.TryParse(amount.TrimStart('$'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var c) ? c : throw new FactoryException("--cost takes dollars, such as 2.50.");
                    break;
                default: throw new FactoryException($"There is no option {option}.\n\n{HelpText()}");
            }
        }
        if (args.Length == 0) throw new FactoryException(HelpText());

        var model = wanted is null ? context.Model : context.Models.All.Where(m => m.Type == "chat").FirstOrDefault(m => m.Key.Equals(wanted, StringComparison.OrdinalIgnoreCase)) ?? throw new FactoryException($"There is no model \"{wanted}\". Give it as provider/id.");
        var (name, rest) = Split(args);
        var plan = Client.Workflows.FirstOrDefault(w => w.Name == name) is { } workflow ? await workflow.Plan(new(context.Cwd, rest), context.Signal)
            : new JobPlan { Title = Text.OneLine(args, 60), Steps = [new() { Name = "work", Task = args }] };
        if (cost is { } most) plan = plan with { Limits = plan.Limits with { Cost = most } };
        var active = _tau.GetActiveTools();
        var job = Client.Submit(new()
        {
            Plan = plan, Request = args, Directory = context.Cwd, Conversation = context.Session.SessionId,
            Rights = new()
            {
                Model = model?.Key, Thinking = _tau.ThinkingLevel.ToString(), Trusted = context.IsProjectTrusted, NoCloudModels = noCloud,
                // Tools of MCP servers can be loaded later, so those that could be count as well.
                Tools = [.. _tau.GetAllTools().Select(t => t.Definition.Name).Where(t => active.Contains(t) || t.StartsWith("mcp__", StringComparison.Ordinal))],
            },
        });
        Show($"Started job {job.Id}: {job.Title}. /factory job {job.Id} shows it.{(context.HasUI || wait ? "" : " It runs while TauSharp is open.")}", context);
        if (wait) await WaitAsync(job.Id, context);
    }

    private async Task WaitAsync(long id, IExtensionContext context)
    {
        // This process may be the only one, so it runs jobs until this one is done.
        engine.Start();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_watch?.Token ?? default);
        using var interrupted = PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => stop.Cancel());
        using var ended = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => stop.Cancel());
        try
        {
            while (Client.Find(id) is { State: JobState.Running }) await Task.Delay(300, stop.Token);
        }
        catch (OperationCanceledException) { return; }
        // The watch of a conversation tells it already.
        if (context.HasUI) return;
        var job = Client.Get(id);
        Show(Details(id), context);
        if (job.State == JobState.Failed) context.UI.Notify($"Job {id} failed.", NotifyLevel.Error);
    }

    /// <summary>Shows what the jobs of this conversation do, whichever process runs them.</summary>
    private async Task WatchAsync(IExtensionContext context, CancellationToken stop)
    {
        var told = new HashSet<long>(); // Questions.
        HashSet<long>? open = null;
        IReadOnlyList<string> shown = [];
        long? seen = null;
        var problem = false;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (Client.Version is { } version && version != seen)
                {
                    seen = version;
                    var jobs = Client.Jobs(onlyOpen: true, context.Session.SessionId);
                    foreach (var job in jobs)
                        foreach (var q in job.Open.Where(q => told.Add(q.Id))) Show(JobView.Question(job, q), context);
                    foreach (var id in open?.Except(jobs.Select(j => j.Id)) ?? [])
                        if (Client.Find(id) is not null) Show(Details(id), context);
                    open = [.. jobs.Select(j => j.Id)];
                    var lines = JobView.Widget(jobs);
                    if (!lines.SequenceEqual(shown)) context.UI.SetWidget("factory", shown = lines);
                }
                problem = false;
            }
            catch (FactoryException e)
            {
                // Said once, and only to someone who has jobs.
                if (!problem && open is { Count: > 0 }) context.UI.Notify(e.Message, NotifyLevel.Warning);
                problem = true;
            }
            try { await Task.Delay(1000, stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Only the person sees it. What a job made does not reach the model of the conversation.</summary>
    private void Show(string text, IExtensionContext context)
    {
        if (context.Mode == RunMode.Print) Console.Out.WriteLine(text);
        else if (context.Mode == RunMode.Rpc) context.UI.Notify(text);
        else _tau.AppendEntry(ViewType, new JsonObject { ["text"] = text });
    }

    private static long Id(string s) => long.TryParse(s.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : throw new FactoryException("Give the number of the job, such as 3. /factory jobs lists them.");

    private static (string First, string Others) Split(string s)
    {
        s = s.Trim();
        var i = s.IndexOfAny([' ', '\n', '\t']);
        return i < 0 ? (s, "") : (s[..i], s[(i + 1)..].Trim());
    }
}
