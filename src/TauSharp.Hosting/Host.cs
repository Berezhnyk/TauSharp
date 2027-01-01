using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensions.BuiltIn;
using TauSharp.Extensions.ComputerUse;
using TauSharp.Extensions.Factory;
using TauSharp.Extensions.Mcp;
using TauSharp.Extensions.Projects;
using TauSharp.Factory;
using TauSharp.Projects;

namespace TauSharp.Hosting;

/// <summary>
/// The entry point of applications. Create the services once per process, then one <see cref="AgentRuntime"/> per open
/// conversation: <c>AgentRuntime.CreateAsync</c>, set its <c>UI</c>, subscribe, then <c>StartAsync</c>.
/// </summary>
public static class Host
{
    /// <summary>The extensions that come with TauSharp. Each session gets its own, and they share the engines.</summary>
    public static IReadOnlyList<ExtensionFactory> CreateBuiltInExtensions(ProjectEngine projects, FactoryEngine factory) =>
    [
        new("codemode", () => new CodemodeExtension()), new("tool-search", () => new ToolSearchExtension()), new("llama.cpp", () => new LlamaExtension()),
        new("local-models", () => new LocalModelsExtension()),
        new("mcp", () => new McpExtension()), new("projects", () => new ProjectsExtension(projects)), new("factory", () => new FactoryExtension(factory)),
        new("computer-use", () => new ComputerUseExtension()),
    ];

    /// <summary>Settings of the user, credentials, models and extensions, shared by all sessions. Dispose them after the last session, so that nothing keeps running.</summary>
    /// <param name="agentDir">Null uses <c>TAUSHARP_AGENT_DIR</c> or <c>~/.tausharp/agent</c>.</param>
    public static AgentServices CreateServices(string? agentDir = null)
    {
        agentDir = Path.GetFullPath(agentDir ?? AppPaths.DefaultAgentDir);
        var settings = new Settings(agentDir, null, false);
        if (settings.Str("httpProxy") is { Length: > 0 } proxy) ProviderHttp.Default = ProviderHttp.CreateClient(proxy);
        // Read at each use, so that a change applies without a restart. Only the user's own settings count here, not those of a project.
        Settings User() => new(agentDir, null, false);
        var credentials = new FileCredentialStore(Path.Combine(agentDir, "auth.json"));
        ModelRegistry Models(Func<string, string?, string?>? refuse) =>
            new(credentials, Path.Combine(agentDir, "models.json"), Path.Combine(agentDir, "cache", "models"), BuiltInProviders.Create(() => AppPaths.DeviceId(agentDir))) { Refuse = refuse };
        var models = Models(null);
        var log = new EventLog(Path.Combine(agentDir, "logs"), () => LogMask.KnownSecrets(agentDir, models.Credentials)) { SlowMs = settings.Int("logs.slowMs", 30_000) };
        var loader = new ExtensionLoader(Path.Combine(agentDir, "cache", "extensions"));

        // One limit for the agents of projects and jobs together.
        var runner = new AgentRunner(() => User().Int("agents.maxRunning", 0));
        var projects = new ProjectEngine(runner);
        string? RefuseCloud(string provider, string? model) => LocalModels.Refuse(User(), provider, model);
        AgentServices? services = null;
        // It has its own registry, because the other one is shared with conversations that may use cloud models.
        var withoutCloud = new Lazy<AgentServices>(() => new() { Log = log, AgentDir = agentDir, Models = Models(RefuseCloud), Loader = loader, BuiltIns = services!.BuiltIns });
        var factory = new FactoryEngine(new()
        {
            Root = Path.Combine(agentDir, "factory"), Runner = runner, RefuseCloud = RefuseCloud,
            Sessions = new StepSessions(rights => rights.NoCloudModels ? withoutCloud.Value : services!),
            CodeSteps = ReleaseWriteUp.CodeSteps(proxy: settings.Str("httpProxy") is { Length: > 0 } p ? p : null), Workflows = [ReleaseWriteUp.Workflow],
            MaxRunning = () => User().Int("factory.maxRunning", 3),
            OnError = e => log.Handled("Running jobs", e),
        });
        return services = new() { Log = log, AgentDir = agentDir, Models = models, Loader = loader, BuiltIns = CreateBuiltInExtensions(projects, factory), Owned = [factory, projects, runner], OnStart = factory.Start };
    }
}
