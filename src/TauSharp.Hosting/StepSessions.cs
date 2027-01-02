using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensions.Projects;
using TauSharp.Factory;
using TauSharp.Projects;

namespace TauSharp.Hosting;

/// <summary>Starts the agents of jobs. They belong to no conversation.</summary>
internal sealed class StepSessions(Func<JobRights, AgentServices> services) : IStepSessions
{
    public async Task<IAgentSession> StartAsync(StepSessionRequest request, Action<AgentEvent> onEvent, CancellationToken ct)
    {
        var (s, rights, cwd) = (services(request.Rights), request.Rights, request.WorkingDirectory);
        var settings = new Settings(s.AgentDir, cwd, rights.Trusted);
        var resources = new ResourceLoader(s, settings, cwd, new());
        await resources.ReloadAsync();
        resources.AppendSystemPrompt = string.Join("\n\n", new[] { resources.AppendSystemPrompt, request.SystemPrompt }.Where(x => !string.IsNullOrEmpty(x)));
        ct.ThrowIfCancellationRequested();
        var tools = request.Tools.Select(ToolAdapter.ToDefinition).ToList();
        var session = await TauSharp.CodingAgent.AgentSession.CreateAsync(new()
        {
            Services = s, Settings = settings, Resources = resources,
            Store = request.SessionFile is { } file ? SessionStore.Open(file) : SessionStore.Create(cwd, request.SessionDirectory),
            // MCP tools are allowed unless a list names some, so without any in the conversation they are excluded.
            Tools = new([.. rights.Tools, .. tools.Select(t => t.Name)], rights.Tools.Any(t => t.StartsWith("mcp__", StringComparison.Ordinal)) ? null : ["mcp__*", "list_mcp_resources", "list_mcp_resource_templates", "read_mcp_resource"]),
            CustomTools = tools,
            // A step starts no jobs or threads of its own.
            IncludeExtension = name => name is not ("factory" or "projects"),
        });
        try
        {
            var ui = new ThreadUI(Theme.Dark, onEvent);
            session.UI = ui;
            session.Name = request.Title;
            await session.StartAsync(request.SessionFile is null ? TauSharp.Extensibility.SessionStartReason.New : TauSharp.Extensibility.SessionStartReason.Resume);
            // Extensions have registered their providers by now.
            await session.SetModelAsync(await FindAsync(s.Models, rights.Model!, ct), Enum.TryParse<ThinkingLevel>(rights.Thinking, true, out var level) ? level : null, false);
            return new InProcessSession(session, ui, onEvent);
        }
        catch { await session.DisposeAsync(); throw; }
    }

    private static async Task<Model> FindAsync(ModelRegistry models, string key, CancellationToken ct)
    {
        var (provider, id) = (key[..key.IndexOf('/')], key[(key.IndexOf('/') + 1)..]);
        if (models.Refuse?.Invoke(provider, id) is { } reason) throw new FactoryException(reason);
        if (models.Find(provider, id) is { } known) return known;
        // A local server lists its models only when it is asked.
        await models.RefreshAsync([provider], ct);
        return models.Find(provider, id) ?? throw new FactoryException($"The model {key} is not there any more.");
    }
}
