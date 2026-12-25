using TauSharp.Extensibility;
using TauSharp.Projects;

namespace TauSharp.Extensions.Projects;

/// <summary>
/// One conversation as the person sees it: a session and the ones that replace it through /new, /resume,
/// /fork or /reload. The harness creates a new extension for each, and a process can hold several
/// conversations, so the projects a conversation runs are handed from one session to the next.
/// </summary>
internal sealed class Conversation
{
    private static readonly List<Conversation> Waiting = [];
    private string? _file, _sessionId;

    /// <summary>Projects whose threads run on behalf of this conversation, also while it shows another session.</summary>
    public List<RunningProject> Projects { get; } = [];

    /// <summary>The project the last session coordinated.</summary>
    public string? Coordinating { get; set; }

    public void HandOver(ISessionView session)
    {
        (_file, _sessionId) = (session.SessionFile, session.SessionId);
        lock (Waiting) Waiting.Add(this);
    }

    /// <summary>Finds the conversation that this session continues, or null when it starts a new one.</summary>
    public static Conversation? Continue(SessionStartEvent e, ISessionView session)
    {
        if (e.Reason == SessionStartReason.Startup) return null;
        lock (Waiting)
        {
            Conversation? found;
            if (e.Reason == SessionStartReason.Reload) found = Waiting.Find(c => c._sessionId == session.SessionId);
            else if (e.PreviousSessionFile is { } file) found = Waiting.Find(c => c._file == file);
            else
            {
                // A session kept in memory has no file to go by, so continue only when there is no doubt.
                var inMemory = Waiting.FindAll(c => c._file is null);
                found = inMemory.Count == 1 ? inMemory[0] : null;
            }
            if (found is not null) Waiting.Remove(found);
            return found;
        }
    }
}

/// <summary>A project whose threads run in this process. Several can run side by side, each owned by one conversation.</summary>
internal sealed class RunningProject
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, RunningProject> Open = [];

    private RunningProject(ProjectHost host, InProcessSessions sessions, Conversation owner) => (Host, Sessions, Owner) = (host, sessions, owner);

    public ProjectHost Host { get; }
    public InProcessSessions Sessions { get; }
    public Conversation Owner { get; }

    /// <summary>Opens a project for a conversation. Returns null when another process has it open.</summary>
    public static async Task<RunningProject?> OpenAsync(ProjectStore store, ProjectCatalog catalog, ConversationDirectory conversations, Conversation owner, IExtensionApi tau, IExtensionContext context)
    {
        await Gate.WaitAsync();
        try
        {
            if (Open.TryGetValue(store.Root, out var running))
                return running.Owner == owner ? running : throw new ProjectException($"\"{store.Project.Name}\" is open in another conversation.");
            var sessions = new InProcessSessions(store, catalog, conversations);
            sessions.Use(tau, context);
            var host = await ProjectHost.OpenAsync(store, new HostOptions { Sessions = sessions, Catalog = catalog, PullRequests = new GitHubCli(), OnError = sessions.ReportError });
            if (host is null) return null;
            var project = new RunningProject(host, sessions, owner);
            owner.Projects.Add(project);
            return Open[store.Root] = project;
        }
        finally { Gate.Release(); }
    }

    public static async Task CloseAsync(RunningProject project)
    {
        await Gate.WaitAsync();
        try
        {
            if (!Open.TryRemove(project.Host.Store.Root, out _)) return;
            project.Owner.Projects.Remove(project);
            await project.Host.DisposeAsync();
        }
        finally { Gate.Release(); }
    }

    /// <summary>Ends a conversation: its threads save their state and stop. Other conversations are not affected.</summary>
    public static async Task CloseAllAsync(Conversation owner)
    {
        foreach (var project in owner.Projects.ToList()) await CloseAsync(project);
    }

    internal static IReadOnlyList<RunningProject> All => [.. Open.Values];
}
