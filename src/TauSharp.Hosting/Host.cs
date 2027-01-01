using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensions.BuiltIn;
using TauSharp.Extensions.ComputerUse;
using TauSharp.Extensions.Mcp;
using TauSharp.Extensions.Projects;

namespace TauSharp.Hosting;

/// <summary>
/// The entry point of applications. Create the services once per process, then one <see cref="AgentRuntime"/> per open
/// conversation: <c>AgentRuntime.CreateAsync</c>, set its <c>UI</c>, subscribe, then <c>StartAsync</c>.
/// </summary>
public static class Host
{
    /// <summary>The extensions that come with TauSharp. Each session gets its own, and they share the engine.</summary>
    public static IReadOnlyList<ExtensionFactory> CreateBuiltInExtensions(ProjectEngine projects) =>
    [
        new("codemode", () => new CodemodeExtension()), new("tool-search", () => new ToolSearchExtension()), new("llama.cpp", () => new LlamaExtension()),
        new("local-models", () => new LocalModelsExtension()),
        new("mcp", () => new McpExtension()), new("projects", () => new ProjectsExtension(projects)),
        new("computer-use", () => new ComputerUseExtension()),
    ];

    /// <summary>Settings of the user, credentials, models and extensions, shared by all sessions. Dispose them after the last session, so that nothing keeps running.</summary>
    /// <param name="agentDir">Null uses <c>TAUSHARP_AGENT_DIR</c> or <c>~/.tausharp/agent</c>.</param>
    public static AgentServices CreateServices(string? agentDir = null)
    {
        agentDir = Path.GetFullPath(agentDir ?? AppPaths.DefaultAgentDir);
        var settings = new Settings(agentDir, null, false);
        if (settings.Str("httpProxy") is { Length: > 0 } proxy) ProviderHttp.Default = ProviderHttp.CreateClient(proxy);
        var models = new ModelRegistry(new FileCredentialStore(Path.Combine(agentDir, "auth.json")), Path.Combine(agentDir, "models.json"), Path.Combine(agentDir, "cache", "models"), BuiltInProviders.Create(() => AppPaths.DeviceId(agentDir)));
        var log = new EventLog(Path.Combine(agentDir, "logs"), () => LogMask.KnownSecrets(agentDir, models.Credentials)) { SlowMs = settings.Int("logs.slowMs", 30_000) };
        // Read at each start of an agent, so that a change applies without a restart.
        var projects = new ProjectEngine(() => new Settings(agentDir, null, false).Int("agents.maxRunning", 0));
        return new() { Log = log, AgentDir = agentDir, Models = models, Loader = new(Path.Combine(agentDir, "cache", "extensions")), BuiltIns = CreateBuiltInExtensions(projects), Owned = [projects] };
    }
}
