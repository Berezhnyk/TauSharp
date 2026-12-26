using System.Globalization;

namespace TauSharp.Projects;

/// <summary>What commands need from the terminal.</summary>
public interface ICommandUi
{
    void Show(string text);
    Task<bool> ConfirmAsync(string title, string message);
    Task<string?> EditAsync(string title, string text);
    /// <summary>Typed messages go to this thread until the focus is cleared with null.</summary>
    void Focus(int? threadId);
}

/// <summary>
/// The person's commands. They run without a model, and are the only way to answer a thread's question
/// directly or to approve a suggestion.
/// </summary>
public sealed class ProjectCommands(ProjectHost host, ICommandUi ui)
{
    public static readonly IReadOnlyList<(string Usage, string Help)> ProjectHelp =
    [
        ("/project", "show the overview"),
        ("/project instructions", "edit the standing instructions"),
        ("/project rename <name>", "rename the project"),
        ("/project goal <text>", "set the goal"),
        ("/project memory [path]", "list memory, or show one document"),
        ("/project forget <path>", "delete a memory document"),
        ("/project files", "list project files"),
        ("/project add-dir <path>", "add a directory"),
        ("/project set [name value]", "show or change settings"),
        ("/project schedule [remove <id>]", "list or remove scheduled tasks"),
        ("/project usage", "tokens and cost by thread"),
        ("/project pause | resume", "stop all threads, or let them run again"),
        ("/project archive", "archive the project"),
    ];

    public static readonly IReadOnlyList<(string Usage, string Help)> ThreadHelp =
    [
        ("/thread <id>", "show a thread"),
        ("/thread open <id>", "send what you type to this thread; /thread back returns"),
        ("/thread send <id> <text>", "write to a thread"),
        ("/thread answer <id> <answer or number>", "answer its question"),
        ("/thread new <task>", "start a thread yourself"),
        ("/thread accept <id>", "start a suggested thread; \"all\" starts every one"),
        ("/thread stop | continue | resolve | reopen <id>", "manage a thread"),
        ("/thread rename <id> <title>", "rename a thread"),
    ];

    private ProjectStore Store => host.Store;

    public async Task ProjectAsync(string args)
    {
        var (verb, rest) = Split(args);
        switch (verb)
        {
            case "":
                var p = Store.Project;
                ui.Show($"{p.Name}{(p.Paused ? " (paused)" : "")}{(p.Goal is null ? "" : $"\nGoal: {p.Goal}")}\n\n{ProjectView.Threads(Store, host.ActivityOf, false)}");
                break;
            case "instructions":
                if (await ui.EditAsync("Project instructions", Store.Instructions) is { } text) { Store.Instructions = text; ui.Show("Saved. New threads start with these instructions."); }
                break;
            case "goal":
                Store.UpdateProject(x => x with { Goal = rest.Length == 0 ? null : Text.OneLine(rest, 300) });
                ui.Show(rest.Length == 0 ? "Goal cleared." : "Goal saved.");
                break;
            case "memory":
                ui.Show(rest.Length > 0 ? Store.Memory.Read(rest).Content : string.Join('\n', Store.Memory.List().Select(d => $"{d.Path} ({d.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm})")));
                break;
            case "forget":
                Store.Memory.Delete(rest);
                ui.Show($"Deleted {rest}.");
                break;
            case "files":
                ui.Show(Store.ListFiles() is { Count: > 0 } files ? $"{Store.FilesDirectory}\n" + string.Join('\n', files) : $"No files yet. Put them in {Store.FilesDirectory}.");
                break;
            case "add-dir":
                var dir = Path.GetFullPath(rest.Length == 0 ? throw new ProjectException("Name a directory.") : rest);
                if (!Directory.Exists(dir)) throw new ProjectException($"The directory {dir} does not exist.");
                Store.UpdateProject(x => x.Directories.Contains(dir) ? x : x with { Directories = [.. x.Directories, dir] });
                ui.Show($"Added {dir}.");
                break;
            case "set":
                if (rest.Length > 0)
                {
                    var (name, value) = Split(rest);
                    Store.UpdateProject(x => x with { Settings = Set(x.Settings, name, value) });
                    await host.SettingsChangedAsync();
                }
                ui.Show(ShowSettings(Store.Project.Settings));
                break;
            case "schedule":
                if (Split(rest) is ("remove", var id)) Store.UpdateSchedule(Id(id), _ => null);
                ui.Show(ProjectView.Schedules(Store));
                break;
            case "usage": ui.Show(ProjectView.Usage(Store)); break;
            case "pause": await host.PauseAsync(); ui.Show("Paused. /project resume lets work continue."); break;
            case "resume": await host.ResumeAsync(); ui.Show("Resumed. Stopped threads continue when they get a message or /thread continue."); break;
            case "archive":
                if (!await ui.ConfirmAsync("Archive this project?", "Its threads stop. Everything is kept, and /project unarchive brings it back.")) break;
                await host.PauseAsync();
                Store.UpdateProject(x => x with { Archived = true });
                ui.Show("Archived.");
                break;
            default:
                ui.Show(Help(ProjectHelp));
                break;
        }
    }

    public async Task ThreadAsync(string args)
    {
        var (verb, rest) = Split(args);
        if (int.TryParse(verb.TrimStart('#'), out var shown)) { ui.Show(ProjectView.Thread(Store, shown, 10, host.ActivityOf)); return; }
        var (first, tail) = Split(rest);
        switch (verb)
        {
            case "open":
                var t = Store.GetThread(Id(first));
                ui.Show(ProjectView.Thread(Store, t.Id, 10, host.ActivityOf));
                ui.Focus(t.Id);
                break;
            case "back": ui.Focus(null); break;
            case "send": await host.MessageThreadAsync(Id(first), Author.Person, tail); ui.Show("Sent."); break;
            case "answer":
                if (tail.Length == 0) throw new ProjectException("Write the answer after the thread's number.");
                await host.AnswerAsync(Id(first), null, tail);
                ui.Show("Answered.");
                break;
            case "new":
                var created = await host.StartThreadAsync(new() { Title = Text.OneLine(rest, 50), Task = rest, From = Author.Person });
                ui.Show($"{(created.State == ThreadState.Queued ? "Queued" : "Started")} {created.Label}.");
                break;
            case "accept" when first == "all":
                foreach (var s in Store.ListThreads().Where(x => x.State == ThreadState.Suggested)) await host.AcceptSuggestionAsync(s.Id);
                ui.Show("Accepted.");
                break;
            case "accept": await host.AcceptSuggestionAsync(Id(first)); ui.Show("Accepted."); break;
            case "stop": await host.StopThreadAsync(Id(first)); ui.Show("Stopped."); break;
            case "continue": await host.ContinueThreadAsync(Id(first)); ui.Show("Continuing."); break;
            case "resolve": ui.Show(("Resolved. " + await host.ResolveThreadAsync(Id(first))).TrimEnd()); break;
            case "reopen": await host.ReopenThreadAsync(Id(first)); ui.Show("Reopened."); break;
            case "rename": await host.RenameThreadAsync(Id(first), tail); ui.Show("Renamed."); break;
            case "" or "list": ui.Show(ProjectView.Threads(Store, host.ActivityOf, true)); break;
            default: ui.Show(Help(ThreadHelp)); break;
        }
    }

    internal static ProjectSettings Set(ProjectSettings s, string name, string value)
    {
        int Number(int min, int max) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n
            : throw new ProjectException($"{name} takes a number from {min} to {max}.");
        bool Bool() => value switch { "on" or "true" => true, "off" or "false" => false, _ => throw new ProjectException($"{name} is on or off.") };
        string? Optional() => value is "" or "default" ? null : value;
        return name switch
        {
            "max-threads" => s with { MaxRunningThreads = Number(1, 32) },
            "propose-first" => s with { ProposeFirst = Bool() },
            "isolation" => s with { Isolation = value switch { "auto" => Isolation.Auto, "worktree" => Isolation.Worktree, "shared" => Isolation.Shared, _ => throw new ProjectException("isolation is auto, worktree or shared.") } },
            "thread-model" => s with { ThreadModel = Optional() },
            "thread-thinking" => s with { ThreadThinking = Optional() },
            "coordinator-model" => s with { CoordinatorModel = Optional() },
            "resume-interrupted" => s with { ResumeInterrupted = Bool() },
            "resolve-idle-days" => s with { ResolveIdleAfterDays = Number(0, 365) },
            "watch-pull-requests" => s with { WatchPullRequests = Bool() },
            "project-messages" => s with { AllowProjectMessages = Bool() },
            _ => throw new ProjectException($"There is no setting \"{name}\"."),
        };
    }

    private static string ShowSettings(ProjectSettings s)
    {
        static string B(bool b) => b ? "on" : "off";
        return $"""
            max-threads {s.MaxRunningThreads}
            propose-first {B(s.ProposeFirst)}
            isolation {s.Isolation.ToString().ToLowerInvariant()}
            thread-model {s.ThreadModel ?? "default"}
            thread-thinking {s.ThreadThinking ?? "default"}
            coordinator-model {s.CoordinatorModel ?? "default"}
            resume-interrupted {B(s.ResumeInterrupted)}
            resolve-idle-days {s.ResolveIdleAfterDays}
            watch-pull-requests {B(s.WatchPullRequests)}
            project-messages {B(s.AllowProjectMessages)}
            """;
    }

    private static string Help(IReadOnlyList<(string Usage, string Help)> lines) => string.Join('\n', lines.Select(l => $"{l.Usage,-48} {l.Help}"));

    private static int Id(string s) => int.TryParse(s.TrimStart('#'), out var id) ? id : throw new ProjectException("Give the thread's number, such as 3.");

    private static (string, string) Split(string s)
    {
        s = s.Trim();
        var i = s.IndexOfAny([' ', '\n', '\t']);
        return i < 0 ? (s, "") : (s[..i], s[(i + 1)..].Trim());
    }
}
