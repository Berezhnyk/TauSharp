using TauSharp.Extensibility;
using TauSharp.Projects;

namespace TauSharp.Extensions.Projects;

/// <summary>
/// Runs the projects of a process. Create one, give it to every <see cref="ProjectsExtension"/>, and dispose it when the
/// process ends: projects that are still open then save their state, and no agent stays behind.
/// </summary>
/// <param name="runner">Counts the agents of everything in this process. The caller ends it after the engine. Null gives the engine its own.</param>
public sealed class ProjectEngine(AgentRunner? runner = null) : IAsyncDisposable
{
    private readonly AgentRunner _runner = runner ?? new();
    /// <summary>Conversations between two sessions.</summary>
    private readonly List<Conversation> _waiting = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, RunningProject> _open = [];
    private bool _disposed;

    internal IReadOnlyList<RunningProject> Open { get { lock (_open) return [.. _open.Values]; } }

    /// <summary>The conversation's session ends, and another one takes over.</summary>
    internal void HandOver(Conversation conversation, ISessionView session)
    {
        (conversation.File, conversation.SessionId) = (session.SessionFile, session.SessionId);
        lock (_waiting) _waiting.Add(conversation);
    }

    /// <summary>Finds the conversation that this session continues, or null when it starts a new one.</summary>
    internal Conversation? Continue(SessionStartEvent e, ISessionView session)
    {
        if (e.Reason == SessionStartReason.Startup) return null;
        lock (_waiting)
        {
            Conversation? found;
            if (e.Reason == SessionStartReason.Reload) found = _waiting.Find(c => c.SessionId == session.SessionId);
            else if (e.PreviousSessionFile is { } file) found = _waiting.Find(c => c.File == file);
            else
            {
                // A session kept in memory has no file to go by, so continue only when there is no doubt.
                var inMemory = _waiting.FindAll(c => c.File is null);
                found = inMemory.Count == 1 ? inMemory[0] : null;
            }
            if (found is not null) _waiting.Remove(found);
            return found;
        }
    }

    /// <summary>Opens a project for a conversation. Returns null when another process has it open.</summary>
    internal async Task<RunningProject?> OpenAsync(ProjectStore store, ProjectCatalog catalog, ConversationDirectory conversations, Conversation owner, IExtensionApi tau, IExtensionContext context)
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) throw new ProjectException("TauSharp is closing.");
            if (Open.FirstOrDefault(p => p.Host.Store.Root == store.Root) is { } running)
                return running.Owner == owner ? running : throw new ProjectException($"\"{store.Project.Name}\" is open in another conversation.");
            var sessions = new InProcessSessions(store, catalog, conversations);
            sessions.Use(tau, context);
            var host = await ProjectHost.OpenAsync(store, new HostOptions { Sessions = sessions, Runner = _runner, Catalog = catalog, PullRequests = new GitHubCli(), OnError = sessions.ReportError });
            if (host is null) return null;
            var project = new RunningProject(host, sessions, owner);
            owner.Projects.Add(project);
            lock (_open) _open.Add(store.Root, project);
            return project;
        }
        finally { _gate.Release(); }
    }

    internal async Task CloseAsync(RunningProject project)
    {
        await _gate.WaitAsync();
        try { await EndAsync(project); }
        finally { _gate.Release(); }
    }

    /// <summary>Ends a conversation: its threads save their state and stop. Other conversations are not affected.</summary>
    internal async Task CloseAllAsync(Conversation owner)
    {
        foreach (var project in owner.Projects.ToList()) await CloseAsync(project);
    }

    private async Task EndAsync(RunningProject project)
    {
        lock (_open) if (!_open.Remove(project.Host.Store.Root)) return;
        project.Owner.Projects.Remove(project);
        await project.Host.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _disposed = true;
            // One that fails to close must not keep the others open.
            await Task.WhenAll(Open.Select(EndAsync));
        }
        finally
        {
            _gate.Release();
            if (runner is null) await _runner.DisposeAsync();
        }
    }
}
