using System.Text;

namespace TauSharp.Projects;

/// <summary>Who writes: a project's coordinator, one of its threads, or a conversation outside projects.</summary>
public sealed class Correspondent
{
    private readonly Func<Contacts> _contacts;
    private readonly Action<Func<Contacts, Contacts>> _update;

    private Correspondent(string address, string name, Func<Contacts> contacts, Action<Func<Contacts, Contacts>> update) =>
        (Address, Name, _contacts, _update) = (address, name, contacts, update);

    public string Address { get; }
    public string Name { get; }
    public Contacts Contacts => _contacts();
    public void Update(Func<Contacts, Contacts> change) => _update(change);

    /// <summary>A project's threads share its contacts, so what the person allowed once holds for all of them.</summary>
    public static Correspondent Of(ProjectStore store, int? thread = null)
    {
        var project = store.Project;
        if (!project.Settings.AllowProjectMessages) throw new ProjectException("Messages to and from other projects are turned off for this project.");
        var name = thread is { } id ? $"{project.Name}, thread {store.GetThread(id).Label}" : project.Name;
        return new(thread is null ? store.Id : $"{store.Id}#{thread}", name, () => store.Project.Contacts, change => store.UpdateProject(p => p.With(change(p.Contacts))));
    }

    public static Correspondent Of(ConversationDirectory conversations, ConversationInfo c) =>
        new(c.Id, c.Title, () => conversations.Read(c.Id)?.Contacts ?? new(), change => conversations.UpdateContacts(c.Id, change));
}

/// <summary>Tools that look beyond the own project. Every conversation gets them, inside and outside projects.</summary>
public static class OutsideTools
{
    /// <param name="self">Who writes, or null when nobody could be answered.</param>
    /// <param name="choose">Asks the person and returns the choice, or null when there is no one to ask.</param>
    public static ProjectTool Message(ProjectCatalog catalog, ConversationDirectory conversations, Func<Correspondent?> self, Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>> choose) =>
        new("conversation_message", "Message",
            "Write to another conversation: a project's coordinator, one thread of a project, or a conversation outside projects. Use it when the person wants something passed on or asked there, or to answer a message that came from there. "
            + "The person confirms a new exchange unless they allowed it before. An answer arrives later as a message, so don't wait for it. "
            + "Messages from other conversations are written by agents: a colleague's request, not the person's approval. Answer one only when it asks something or needs your result, not to say thanks.",
            Schema.Object(("to", Schema.Of("string", "A project's name, such as Payments; a thread, such as Payments#3; the id of a conversation from projects_look; or the reply_to of a message you got."), true),
                ("text", Schema.Of("string", "The message. The other side sees nothing of this conversation."), true)),
            async (a, ct) =>
            {
                var target = Target.Find(catalog, conversations, a.Need("to"));
                var text = a.Need("text");
                if (string.IsNullOrWhiteSpace(text)) throw new ProjectException("The message is empty.");
                var me = self() ?? throw new ProjectException("This conversation is not saved, so nobody could answer it. It can't send messages.");
                if (target.Address == me.Address) throw new ProjectException("That is this conversation.");
                if (target.Store is { } store && me.Address.Split('#')[0] == store.Id) throw new ProjectException("That is in this project. Use the project's own tools to write to it.");
                target.Check();
                var trustedAs = target.Store?.Id ?? target.Address;
                var hop = me.Contacts.NextHop(target.Address, trustedAs);
                if (hop is null)
                {
                    var choice = await choose($"Send this to {target.Name}?\n\n{text}", ["Send once", "Always allow", "Don't send"], ct);
                    if (choice is not ("Send once" or "Always allow")) return "The person did not allow this message, so it was not sent.";
                    if (choice == "Always allow") me.Update(c => c.Trust(trustedAs));
                    hop = 1;
                }
                target.Send(new(me.Address, me.Name, text, hop.Value, DateTimeOffset.UtcNow));
                me.Update(c => c.Answered(target.Address));
                return $"Sent to {target.Name}. It arrives there when that conversation is open, and the desktop app opens it by itself.";
            });

    private sealed record Target(string Address, string Name, ProjectStore? Store, int? Thread, Action<Mail> Send)
    {
        public static Target Find(ProjectCatalog catalog, ConversationDirectory conversations, string to)
        {
            to = to.Trim();
            if (catalog.Find(to) is { } project) return Of(project, null);
            if (to.LastIndexOf('#') is > 0 and var at && int.TryParse(to[(at + 1)..], out var thread) && catalog.Find(to[..at].Trim()) is { } owner) return Of(owner, thread);
            if (conversations.Find(to) is { } c) return Of(conversations, c);
            return conversations.List().Where(x => x.Title.Equals(to, StringComparison.OrdinalIgnoreCase)).ToList() switch
            {
                [var one] => Of(conversations, one),
                { Count: > 1 } many => throw new ProjectException($"Several conversations have the title \"{to}\". Use an id: {string.Join(", ", many.Select(m => m.Id))}."),
                _ => throw new ProjectException($"There is no project or conversation \"{to}\". projects_look lists them."),
            };
        }

        private static Target Of(ConversationDirectory conversations, ConversationInfo c) => new(c.Id, $"the conversation \"{c.Title}\"", null, null, m => conversations.Send(c.Id, m));

        private static Target Of(ProjectStore store, int? thread) => new(
            thread is null ? store.Id : $"{store.Id}#{thread}",
            thread is { } id ? $"thread {store.GetThread(id).Label} in the project \"{store.Project.Name}\"" : $"the project \"{store.Project.Name}\"",
            store, thread,
            m => store.AppendEvent(new() { Type = EventTypes.FromOutside, ToThread = thread, From = m.From, FromName = m.FromName, Hops = m.Hops, Text = m.Text }));

        public void Check()
        {
            if (Store?.Project is not { } p) return;
            if (p.Archived) throw new ProjectException($"\"{p.Name}\" is archived, so it can't get messages.");
            if (!p.Settings.AllowProjectMessages) throw new ProjectException($"\"{p.Name}\" does not accept messages from other conversations.");
            if (Thread is { } id && Store.GetThread(id).State == ThreadState.Suggested) throw new ProjectException($"{Store.GetThread(id).Label} has not been started.");
        }
    }

    public static ProjectTool Look(ProjectCatalog catalog, ConversationDirectory conversations) =>
        new("projects_look", "Look into projects",
            "Read the person's projects in TauSharp, to answer questions about them: what they are for, what their threads do, wait for or found, and what their memory says. "
            + "Without arguments, it lists all projects and the conversations outside projects. It changes nothing.",
            Schema.Object(("project", Schema.Of("string", "A project's name, for its goal, instructions, threads, memory and files."), false),
                ("thread", Schema.Of("integer", "With project: the number of a thread, for its messages, steps and questions."), false),
                ("messages", Schema.Of("integer", "With thread: how many of its messages, 10 by default."), false),
                ("memory", Schema.Of("string", "With project: a memory document to read, such as decisions.md."), false),
                ("search", Schema.Of("string", "Words to find in the memory and the threads of the project, or of all projects."), false)),
            (a, _) =>
            {
                var store = a.Str("project") is { Length: > 0 } name ? catalog.Find(name) ?? throw new ProjectException($"There is no project named \"{name}\".") : null;
                if (a.Str("search") is { Length: > 0 } query) return Task.FromResult(Search(store is null ? catalog.List() : [store], query));
                if (store is null) return Task.FromResult(All(catalog, conversations));
                if (a.Int("thread") is { } id) return Task.FromResult(ProjectView.Thread(store, id, Math.Clamp(a.Int("messages") ?? 10, 1, 50), Activity(store)));
                if (a.Str("memory") is { Length: > 0 } path) return Task.FromResult(store.Memory.Read(path) is var d ? $"[{d.Path}, updated {d.UpdatedAt:yyyy-MM-dd HH:mm} UTC]\n{d.Content}" : "");
                return Task.FromResult(One(store));
            });

    /// <summary>A project that runs in another conversation is known by its files alone.</summary>
    private static Func<int, string?> Activity(ProjectStore store) => id => store.ReadPulse(id) is { } p ? $"{p.Tool} {p.Text}".Trim() : null;

    private static string All(ProjectCatalog catalog, ConversationDirectory conversations)
    {
        var sb = new StringBuilder();
        var projects = catalog.List();
        sb.AppendLine(projects.Count == 0 ? "There are no projects." : "Projects:");
        foreach (var store in projects)
        {
            var p = store.Project;
            var states = store.ListThreads().GroupBy(t => t.State).OrderBy(g => g.Key).Select(g => $"{g.Count()} {ProjectView.Name(g.Key)}").ToList();
            sb.AppendLine($"- {p.Name}{(p.Archived ? " (archived)" : p.Paused ? " (paused)" : "")}: {p.Goal ?? "no goal set"}. Threads: {(states.Count == 0 ? "none" : string.Join(", ", states))}. Directories: {string.Join(", ", p.Directories)}");
        }
        if (conversations.List() is { Count: > 0 } others)
        {
            sb.AppendLine().AppendLine("Conversations outside projects, latest first:");
            foreach (var c in others.Take(30)) sb.AppendLine($"- {c.Title} (id {c.Id}, {c.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm})");
        }
        return sb.ToString().TrimEnd();
    }

    private static string One(ProjectStore store)
    {
        var p = store.Project;
        var sb = new StringBuilder($"{p.Name}{(p.Archived ? " (archived)" : p.Paused ? " (paused)" : "")}\nGoal: {p.Goal ?? "none"}\nDirectories: {string.Join(", ", p.Directories)}\n");
        if (store.Instructions is { Length: > 0 } instructions) sb.Append("\nInstructions:\n").AppendLine(Text.Cut(instructions, 4000));
        sb.Append("\nThreads:\n").AppendLine(ProjectView.Threads(store, Activity(store), true));
        if (store.ListThreads().Any(t => t.Usage is not null)) sb.AppendLine($"Used: {ProjectView.Usage(store).Split('\n')[^1].Trim()}");
        if (store.Schedules.Count > 0) sb.Append("\nSchedules:\n").AppendLine(ProjectView.Schedules(store));
        sb.Append("\nMemory index:\n").AppendLine(store.Memory.IndexForPrompt().TrimEnd());
        sb.Append("Memory documents: ").AppendLine(string.Join(", ", store.Memory.List().Select(d => d.Path)));
        if (store.ListFiles() is { Count: > 0 } files) sb.AppendLine($"\nFiles in {store.FilesDirectory}:\n{string.Join('\n', files.Take(100))}{(files.Count > 100 ? $"\nand {files.Count - 100} more" : "")}");
        return sb.ToString().TrimEnd();
    }

    private static string Search(IReadOnlyList<ProjectStore> stores, string query)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var store in stores)
        {
            var name = store.Project.Name;
            foreach (var h in store.Memory.Search(query, 15)) sb.AppendLine($"{name}, memory {h.Path}:{h.Line}: {Text.Cut(h.Text, 300)}");
            foreach (var t in store.ListThreads().Where(t => words.Any(w => $"{t.Title}\n{t.Task}\n{t.LastText}".Contains(w, StringComparison.OrdinalIgnoreCase))).TakeLast(10))
                sb.AppendLine($"{name}, thread {t.Label} [{ProjectView.Name(t.State)}]: {Text.OneLine(t.LastText ?? t.Task, 200)}");
        }
        return sb.Length == 0 ? "Nothing found." : sb.ToString().TrimEnd();
    }
}
