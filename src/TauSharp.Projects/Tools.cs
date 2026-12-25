using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TauSharp.Projects;

/// <summary>A tool without ties to a harness. The extension turns it into the harness's own type.</summary>
public sealed record ProjectTool(string Name, string Label, string Description, JsonObject Parameters, Func<JsonElement, CancellationToken, Task<string>> Execute);

/// <summary>What coordinator tools need from the conversation they run in.</summary>
public interface ICoordinatorContext
{
    /// <summary>The person's own messages, newest last, as they typed them.</summary>
    IReadOnlyList<string> PersonMessages { get; }
    /// <summary>Asks the person and returns the choice, or null when there is no one to ask.</summary>
    Task<string?> ChooseAsync(string title, IReadOnlyList<string> options, CancellationToken ct);
}

internal static class Schema
{
    public static JsonObject Object(params (string Name, JsonObject Type, bool Required)[] properties)
    {
        var props = new JsonObject();
        foreach (var p in properties) props[p.Name] = p.Type.DeepClone();
        return new()
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = new JsonArray([.. properties.Where(p => p.Required).Select(p => (JsonNode)p.Name)]),
            ["additionalProperties"] = false,
        };
    }
    public static JsonObject Of(string type, string description) => new() { ["type"] = type, ["description"] = description };
    public static JsonObject Enum(string description, params string[] values) => new() { ["type"] = "string", ["enum"] = Strings(values), ["description"] = description };
    public static JsonObject List(string description, JsonObject? items = null) => new() { ["type"] = "array", ["items"] = items ?? new JsonObject { ["type"] = "string" }, ["description"] = description };
    private static JsonArray Strings(string[] v) => new([.. v.Select(x => (JsonNode)x)]);

    public static string? Str(this JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    public static string Need(this JsonElement e, string name) => e.Str(name) ?? throw new ProjectException($"{name} is required.");
    public static int? Int(this JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
    public static int NeedInt(this JsonElement e, string name) => e.Int(name) ?? throw new ProjectException($"{name} is required.");
    public static bool Flag(this JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    public static List<string> Strs(this JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)] : [];
}

public static class ProjectTools
{
    /// <summary>Tools for the coordinating conversation.</summary>
    public static IReadOnlyList<ProjectTool> ForCoordinator(ProjectHost host, ICoordinatorContext context)
    {
        var store = host.Store;
        IReadOnlyList<string> Quotes(JsonElement a) => a.Int("attach_person_messages") is int n and > 0 ? [.. context.PersonMessages.TakeLast(Math.Min(n, 8))] : [];
        var attach = Schema.Of("integer", "How many of the person's latest messages to attach word for word (0 to 8).");
        return
        [
            new("project_start_thread", "Start thread",
                "Start a thread: a separate agent that does one piece of work and reports back. It runs at once, or waits when the limit of running threads is reached.",
                Schema.Object(
                    ("title", Schema.Of("string", "Three to six words that lead with a verb and name the goal."), true),
                    ("task", Schema.Of("string", "The full brief. The thread sees nothing of this conversation."), true),
                    ("attach_person_messages", attach, false),
                    ("suggest", Schema.Of("boolean", "Only propose the thread. It starts when the person accepts it."), false),
                    ("directory", Schema.Of("string", "Working directory, when it isn't the project's first directory."), false),
                    ("isolation", Schema.Enum("auto uses a git worktree when possible. shared works directly in the directory, for example to act on uncommitted changes.", "auto", "worktree", "shared"), false),
                    ("model", Schema.Of("string", "Only when the person asks for a specific model."), false),
                    ("thinking", Schema.Of("string", "Only when the person asks for a specific thinking level."), false)),
                async (a, _) =>
                {
                    var t = await host.StartThreadAsync(new()
                    {
                        Title = a.Need("title"), Task = a.Need("task"), Directory = a.Str("directory"), Suggest = a.Flag("suggest"),
                        Isolation = a.Str("isolation") switch { "worktree" => Isolation.Worktree, "shared" => Isolation.Shared, "auto" => Isolation.Auto, _ => null },
                        Model = a.Str("model"), Thinking = a.Str("thinking"), PersonMessages = Quotes(a),
                    });
                    return t.State switch
                    {
                        ThreadState.Suggested => $"Suggested {t.Label}. The person starts it with /thread accept {t.Id}.",
                        ThreadState.Queued => $"{t.Label} is queued and starts when another thread finishes.",
                        _ => $"Started {t.Label}.",
                    };
                }),

            new("project_threads", "List threads", "List the project's threads with their states. Resolved threads are left out unless asked for.",
                Schema.Object(("include_resolved", Schema.Of("boolean", "Include resolved threads."), false)),
                (a, _) => Task.FromResult(ProjectView.Threads(host.Store, host.ActivityOf, a.Flag("include_resolved")))),

            new("project_read_thread", "Read thread", "Read one thread's latest messages, steps and open questions.",
                Schema.Object(("thread", Schema.Of("integer", "The thread's number."), true), ("messages", Schema.Of("integer", "How many messages, 10 by default."), false)),
                (a, _) => Task.FromResult(ProjectView.Thread(store, a.NeedInt("thread"), Math.Clamp(a.Int("messages") ?? 10, 1, 50), host.ActivityOf))),

            new("project_message_thread", "Message thread",
                "Send a message to a thread. A working thread gets it after its current step; an idle or resolved one continues. Attach the person's messages to pass on their answer or approval.",
                Schema.Object(("thread", Schema.Of("integer", "The thread's number."), true), ("text", Schema.Of("string", "Your message."), true), ("attach_person_messages", attach, false)),
                async (a, _) =>
                {
                    var id = a.NeedInt("thread");
                    await host.MessageThreadAsync(id, Author.Coordinator, a.Need("text"), personMessages: Quotes(a));
                    return $"Sent to {store.GetThread(id).Label}.";
                }),

            new("project_manage_thread", "Manage thread", "Stop, continue, resolve, reopen or rename a thread.",
                Schema.Object(("thread", Schema.Of("integer", "The thread's number."), true),
                    ("action", Schema.Enum("What to do.", "stop", "continue", "resolve", "reopen", "rename"), true),
                    ("title", Schema.Of("string", "The new title, for rename."), false)),
                async (a, _) =>
                {
                    var id = a.NeedInt("thread");
                    string? note = null;
                    switch (a.Need("action"))
                    {
                        case "stop": await host.StopThreadAsync(id); break;
                        case "continue": await host.ContinueThreadAsync(id); break;
                        case "resolve": note = await host.ResolveThreadAsync(id); break;
                        case "reopen": await host.ReopenThreadAsync(id); break;
                        case "rename": await host.RenameThreadAsync(id, a.Need("title")); break;
                        default: throw new ProjectException("Unknown action.");
                    }
                    return $"Done: {store.GetThread(id).Label}." + (note is null ? "" : " " + note);
                }),

            new("project_schedule", "Schedule", "List, add or remove scheduled tasks. Each run starts a thread. Runs happen only while the project is open, and missed runs count as one. Add one only when the person asks.",
                Schema.Object(("action", Schema.Enum("What to do.", "list", "add", "remove"), true),
                    ("title", Schema.Of("string", "Thread title for each run."), false),
                    ("cron", Schema.Of("string", "Five cron fields in the person's local time, such as \"0 9 * * 1-5\"."), false),
                    ("task", Schema.Of("string", "The full brief for each run."), false),
                    ("id", Schema.Of("integer", "The schedule to remove."), false)),
                (a, _) =>
                {
                    switch (a.Need("action"))
                    {
                        case "add": var s = store.AddSchedule(a.Need("title"), a.Need("cron"), a.Need("task")); return Task.FromResult($"Added schedule {s.Id}.");
                        case "remove": store.UpdateSchedule(a.NeedInt("id"), _ => null); return Task.FromResult("Removed.");
                        default: return Task.FromResult(ProjectView.Schedules(store));
                    }
                }),

            new("project_update", "Update project", "Change the project's goal or standing instructions. Only when the person asks. Instructions reach new threads, not running ones.",
                Schema.Object(("goal", Schema.Of("string", "The new one-line goal."), false), ("instructions", Schema.Of("string", "The complete new instructions; they replace the current ones."), false)),
                async (a, ct) =>
                {
                    if (a.Str("instructions") is { } text)
                    {
                        // Instructions carry the person's authority into every thread, so the person confirms the exact text.
                        var choice = await context.ChooseAsync($"Replace the project instructions with this?\n\n{text}", ["Replace", "Keep the current ones"], ct);
                        if (choice != "Replace") return "The person did not confirm the new instructions, so nothing changed.";
                        store.Instructions = text;
                    }
                    if (a.Str("goal") is { } goal) store.UpdateProject(p => p with { Goal = Text.OneLine(goal, 300) });
                    return "Updated.";
                }),

            new("project_message_project", "Message project", "Send a message to the coordinator of another project. The person confirms it unless they allowed that project before.",
                Schema.Object(("project", Schema.Of("string", "The other project's name."), true), ("text", Schema.Of("string", "The message."), true)),
                async (a, ct) =>
                {
                    var target = host.Catalog?.Find(a.Need("project")) ?? throw new ProjectException($"There is no project named \"{a.Need("project")}\".");
                    var text = a.Need("text");
                    if (!store.Project.TrustedProjects.Contains(target.Id))
                    {
                        var choice = await context.ChooseAsync($"Send this to the project \"{target.Project.Name}\"?\n\n{text}", ["Send once", "Always allow", "Don't send"], ct);
                        if (choice is not ("Send once" or "Always allow")) return "The person did not allow this message, so it was not sent.";
                        if (choice == "Always allow") store.UpdateProject(p => p with { TrustedProjects = [.. p.TrustedProjects, target.Id] });
                    }
                    host.MessageProject(target, text);
                    return $"Sent to \"{target.Project.Name}\". It arrives when that project is open.";
                }),

            MemoryTool(store),
            FilesTool(store, null),
        ];
    }

    /// <summary>Tools for the agent of one thread. They only touch the store, so they work from any process.</summary>
    public static IReadOnlyList<ProjectTool> ForThread(ProjectStore store, int id) =>
    [
        new("thread_report", "Report",
            "Tell the coordinator where this thread stands. Use done, needs_you or ready_for_review just before your last message; progress is for a milestone in long work.",
            Schema.Object(("state", Schema.Enum("needs_you: the person must act. ready_for_review: work waits for the person's review.", "progress", "done", "needs_you", "ready_for_review"), true),
                ("summary", Schema.Of("string", "One to three sentences that lead with the result."), true),
                ("pull_request", Schema.Of("string", "The pull request's URL. The project then watches its checks and comments."), false),
                ("files", Schema.List("Project files this thread delivers."), false)),
            (a, _) =>
            {
                var state = a.Need("state");
                if (state is not ("progress" or "done" or "needs_you" or "ready_for_review")) throw new ProjectException("Unknown state.");
                var url = a.Str("pull_request");
                if (url is not null && !GitHubCli.Url().IsMatch(url)) throw new ProjectException("pull_request must be a URL such as https://github.com/owner/repo/pull/12.");
                var report = new ThreadReport(state, a.Need("summary"), url, a.Strs("files"));
                store.UpdateThread(id, t => t with { Report = report });
                store.AppendEvent(new() { Type = EventTypes.Report, Thread = id, Report = report });
                return Task.FromResult("Noted.");
            }),

        new("thread_ask", "Ask the person", "Ask the person one question. The answer arrives later as a message, so carry on with work that doesn't depend on it, then end your turn.",
            Schema.Object(("question", Schema.Of("string", "One question that makes sense on its own."), true),
                ("options", Schema.List("Two to four answers to choose from. Leave out for an open question."), false),
                ("recommended", Schema.Of("integer", "The recommended option, counted from 1."), false)),
            (a, _) =>
            {
                var options = a.Strs("options");
                var decision = new Decision
                {
                    Id = Guid.NewGuid().ToString("N")[..8], Question = a.Need("question"), Options = options,
                    Recommended = a.Int("recommended") is int r && r >= 1 && r <= options.Count ? r - 1 : null, At = DateTimeOffset.UtcNow,
                };
                store.UpdateThread(id, t => t with { Decisions = [.. t.Decisions, decision] });
                store.AppendEvent(new() { Type = EventTypes.Asked, Thread = id, Text = decision.Question });
                return Task.FromResult("The question is in front of the person.");
            }),

        new("thread_steps", "Steps", "Show the person this thread's steps. Each call replaces the list.",
            Schema.Object(("steps", Schema.List("The steps in order.", Schema.Object(("text", Schema.Of("string", "The step."), true), ("status", Schema.Enum("Its state.", "todo", "doing", "done"), true))), true)),
            (a, _) =>
            {
                if (!a.TryGetProperty("steps", out var list) || list.ValueKind != JsonValueKind.Array) throw new ProjectException("steps is required.");
                var steps = list.EnumerateArray().Select(s => new Step(Text.OneLine(s.Need("text"), 200), s.Str("status") ?? "todo")).Take(30).ToList();
                store.UpdateThread(id, t => t with { Steps = steps });
                store.AppendEvent(new() { Type = EventTypes.Asked, Thread = id });
                return Task.FromResult("Updated.");
            }),

        new("thread_message", "Message", "Send a message to the coordinator, or to another thread when its work and yours depend on each other. Your final report reaches the coordinator anyway.",
            Schema.Object(("to_thread", Schema.Of("integer", "The other thread's number. Leave out for the coordinator."), false), ("text", Schema.Of("string", "The message."), true)),
            (a, _) =>
            {
                var text = a.Need("text");
                if (a.Int("to_thread") is not { } to)
                {
                    store.AppendEvent(new() { Type = EventTypes.ToCoordinator, Thread = id, Text = text });
                    return Task.FromResult("Sent to the coordinator.");
                }
                if (to == id) throw new ProjectException("That is this thread.");
                var target = store.GetThread(to);
                if (target.State == ThreadState.Suggested) throw new ProjectException($"{target.Label} has not been started.");
                store.AppendEvent(new() { Type = EventTypes.ToThread, Thread = id, ToThread = to, Text = text });
                return Task.FromResult($"Sent to {target.Label}.");
            }),

        new("project_threads", "List threads", "List the project's open threads, to see who works on what.", Schema.Object(),
            (_, _) => Task.FromResult(ProjectView.Threads(store, _ => null, false))),

        MemoryTool(store),
        FilesTool(store, id),
    ];

    private static ProjectTool MemoryTool(ProjectStore store) => new("project_memory", "Project memory",
        $"Read and write the notes shared by the whole project. {MemoryStore.Index} is the index; keep one document per subject. To overwrite a document with write, first read it and pass its version.",
        Schema.Object(("action", Schema.Enum("What to do.", "list", "search", "read", "write", "append", "replace", "delete"), true),
            ("path", Schema.Of("string", "The document, such as decisions.md."), false),
            ("content", Schema.Of("string", "Text for write and append."), false),
            ("old_text", Schema.Of("string", "For replace: text that occurs exactly once."), false),
            ("new_text", Schema.Of("string", "For replace: what to put in its place."), false),
            ("if_version", Schema.Of("string", "For write: the version you read, or \"new\"."), false),
            ("query", Schema.Of("string", "For search."), false)),
        (a, _) =>
        {
            var m = store.Memory;
            string Saved(MemoryDocument d) => $"Saved {d.Path}, version {d.Version}." +
                (d.Path != MemoryStore.Index && !m.Read(MemoryStore.Index).Content.Contains(d.Path) ? $" {MemoryStore.Index} doesn't name it yet; add a line." : "");
            return Task.FromResult(a.Need("action") switch
            {
                "list" => string.Join('\n', m.List().Select(d => $"{d.Path} ({d.Content.Length} characters, {d.UpdatedAt:yyyy-MM-dd}): {Text.OneLine(d.Content.Split('\n').FirstOrDefault(l => l.Trim('#', ' ', '-').Length > 0) ?? "", 100)}")),
                "search" => m.Search(a.Need("query")) is { Count: > 0 } hits ? string.Join('\n', hits.Select(h => $"{h.Path}:{h.Line}: {Text.Cut(h.Text, 300)}")) : "Nothing found.",
                "read" => m.Read(a.Need("path")) is var d ? $"[{d.Path}, version {d.Version}, updated {d.UpdatedAt:yyyy-MM-dd HH:mm} UTC]\n{d.Content}" : "",
                "write" => Saved(m.Write(a.Need("path"), a.Need("content"), a.Str("if_version"))),
                "append" => Saved(m.Append(a.Need("path"), a.Need("content"))),
                "replace" => Saved(m.Replace(a.Need("path"), a.Need("old_text"), a.Str("new_text") ?? "")),
                "delete" => Delete(m, a.Need("path")),
                _ => throw new ProjectException("Unknown action."),
            });
        });

    private static string Delete(MemoryStore m, string path)
    {
        m.Delete(path);
        return $"Deleted {path}. Remove its line from {MemoryStore.Index} if there is one.";
    }

    private static ProjectTool FilesTool(ProjectStore store, int? thread) => new("project_files", "Project files",
        "List the files shared by the whole project, or copy a file into them so the person and other threads can use it.",
        Schema.Object(("action", Schema.Enum("What to do.", "list", "add"), true), ("path", Schema.Of("string", "For add: the file to copy."), false)),
        (a, _) =>
        {
            if (a.Need("action") == "add")
            {
                var path = a.Need("path");
                if (thread is { } id && !Path.IsPathRooted(path)) path = Path.Combine(store.GetThread(id).Workspace ?? store.GetThread(id).Directory, path);
                return Task.FromResult($"Added {store.AddFile(path, thread is null ? null : $"thread-{thread}")}.");
            }
            var files = store.ListFiles();
            return Task.FromResult(files.Count == 0 ? "The project has no files." : $"In {store.FilesDirectory}:\n" + string.Join('\n', files));
        });
}
