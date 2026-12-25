using System.Text.Json;
using System.Text.Json.Nodes;
using TauSharp.Mcp;
using ModelContextProtocol.Protocol;

namespace TauSharp.Extensions.Mcp;

/// <summary>
/// MCP support of a session. Servers from <c>mcp.json</c> and from other extensions connect in the background when the
/// session starts; their tools are registered as <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>. The harness calls the
/// methods here at the matching points of a session. Members are safe to use from several threads.
/// </summary>
public sealed partial class McpSession(IMcpHost host, McpSessionOptions options) : IAsyncDisposable
{
    /// <summary>A server of the session. Disabled servers have no connection.</summary>
    private sealed class Server(McpServerEntry entry)
    {
        public McpServerEntry Entry { get; set; } = entry;
        public McpServerConnection? Connection { get; set; }
        /// <summary>Completes, without failing, when the latest connection attempt ended.</summary>
        public Task Ready { get; set; } = Task.CompletedTask;
        /// <summary>The configuration as registered by an extension, to notice changes.</summary>
        public string? Registered { get; init; }
        /// <summary>Tool names the server offers now.</summary>
        public HashSet<string> ToolNames { get; set; } = [];
        /// <summary>Access token when a sign-in became necessary; another process may store a new one.</summary>
        public string? TokenAtSignIn { get; set; }
        public string Name => Entry.Name;
        public bool Enabled => Entry.Config.Enabled;
    }

    private readonly McpCredentialStore credentials = new(options.App.CredentialsPath);
    private readonly McpServerLog log = new(options.App.LogPath);
    /// <summary>Guards the fields below.</summary>
    private readonly Lock gate = new();
    private readonly List<Server> servers = [];
    private IReadOnlyList<McpServerEntry> configured = [];
    private IReadOnlyList<string> configErrors = [];
    private IReadOnlyList<string> overridden = [];
    /// <summary>Which server and tool each registered name belongs to, so that names stay unique and stable.</summary>
    private readonly Dictionary<string, (string Server, string Tool)> owners = [];
    private readonly Dictionary<string, McpTool> definitions = [];
    private McpExposure? resourceExposure;
    private string? projectConfig;
    private string cwd = "";
    private bool autoEnableCodemode = true;
    private bool warnedUnreachable;
    private bool waitedForStartup;
    private CancellationTokenSource session = new();
    private Task startup = Task.CompletedTask;

    /// <summary>Load the configuration and start connecting. Returns without waiting for the servers.</summary>
    public async Task StartSessionAsync(string sessionCwd, bool projectTrusted, IMcpUi ui)
    {
        await EndSessionAsync().ConfigureAwait(false);
        var loaded = McpConfigFile.Load(options.App, sessionCwd, projectTrusted);
        Server[] enabled;
        lock (gate)
        {
            session = new CancellationTokenSource();
            cwd = sessionCwd;
            (configured, configErrors, projectConfig, autoEnableCodemode) = (loaded.Servers, loaded.Errors, loaded.ProjectConfig, loaded.AutoEnableCodemode);
            (warnedUnreachable, waitedForStartup) = (false, false);
            servers.AddRange(configured.Select(entry => new Server(entry)));
            servers.AddRange(RegisteredServers());
            enabled = [.. servers.Where(server => server.Enabled)];
            foreach (var server in enabled) Start(server);
            startup = ReportWhenReadyAsync(enabled, ui, session.Token, withConfig: true);
        }
        ActivateDiscovery(ui);
    }

    /// <summary>Disconnect every server. Completes once their processes ended.</summary>
    public async Task EndSessionAsync()
    {
        Server[] closing;
        lock (gate)
        {
            session.Cancel();
            closing = [.. servers];
            servers.Clear();
            foreach (var server in closing) Hide(server);
            SyncResourceTools();
        }
        await Task.WhenAll(closing.Select(CloseAsync)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await EndSessionAsync().ConfigureAwait(false);

    /// <summary>Another extension registered or removed a server: connect or disconnect it.</summary>
    public async Task ServersChangedAsync(IMcpUi ui)
    {
        Server[] removed, added;
        CancellationToken token;
        lock (gate)
        {
            if (session.IsCancellationRequested) return;
            token = session.Token;
            var next = RegisteredServers();
            removed = [.. servers.Where(server => server.Entry.Scope == McpScope.Extension && next.Find(other => other.Name == server.Name)?.Registered != server.Registered)];
            foreach (var server in removed)
            {
                servers.Remove(server);
                Hide(server);
            }
            added = [.. next.Where(server => Find(server.Name) is null)];
            servers.AddRange(added);
            foreach (var server in added.Where(server => server.Enabled)) Start(server);
            SyncResourceTools();
        }
        ActivateDiscovery(ui);
        await Task.WhenAll(removed.Select(CloseAsync)).ConfigureAwait(false);
        await ReportWhenReadyAsync([.. added.Where(server => server.Enabled)], ui, token, withConfig: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Before a prompt: waits, once per session, for servers whose tools are declared to the model, and returns the
    /// <c>mcp_servers</c> prompt section, or null for none.
    /// </summary>
    /// <param name="listedNamespaces">Namespaces that codemode's own prompt section lists already.</param>
    public async Task<string?> BeforePromptAsync(IMcpUi ui, IReadOnlySet<string>? listedNamespaces = null, CancellationToken cancellationToken = default)
    {
        Task[] waiting = [];
        lock (gate)
        {
            if (!waitedForStartup) waiting = [.. servers.Where(server => server.Enabled && server.Entry.Config.PossibleExposures.Contains(McpExposure.Direct)).Select(server => server.Ready)];
            waitedForStartup = true;
        }
        try
        {
            await Task.WhenAll(waiting).WaitAsync(options.StartupWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ui.Notify("MCP servers are still connecting; their tools become available once connected.");
        }
        ActivateDiscovery(ui);
        lock (gate)
        {
            return McpPrompt.Render(servers.Where(server => listedNamespaces?.Contains(McpNaming.Namespace(server.Name)) != true)
                .Select(server => (server.Entry.Config, server.Name, server.Connection?.Instructions)));
        }
    }

    /// <summary>Before a tool runs: waits for the servers it needs that are still connecting.</summary>
    public async Task BeforeToolCallAsync(string toolName, JsonObject input, CancellationToken cancellationToken = default)
    {
        Func<Server, bool> needs;
        if (host.GetTools().FirstOrDefault(tool => tool.Name == toolName)?.Reaches is { } reaches)
        {
            var words = reaches(input)?.Select(Comparable).ToArray();
            needs = server => words is null || words.Any(word => word.Contains(Comparable(McpNaming.Namespace(server.Name)), StringComparison.Ordinal));
        }
        else if (McpNaming.IsResourceTool(toolName)) needs = _ => true;
        else
        {
            string? owner;
            lock (gate) owner = owners.TryGetValue(toolName, out var found) ? found.Server : null;
            if (owner is null) return;
            needs = server => server.Name == owner;
        }
        while (true)
        {
            Task[] pending;
            lock (gate) pending = [.. servers.Where(server => server.Enabled && !server.Ready.IsCompleted && needs(server)).Select(server => server.Ready)];
            if (pending.Length == 0) return;
            await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        // Scripts match member names without case and punctuation.
        static string Comparable(string name) => string.Concat(name.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
    }

    /// <summary>At the start of a turn: picks up sign-ins done outside the session, such as with <c>tausharp mcp login</c>.</summary>
    public async Task TurnStartAsync(IMcpUi ui, CancellationToken cancellationToken = default)
    {
        Server[] waiting;
        lock (gate) waiting = [.. servers.Where(server => server.Connection is { State: McpServerState.NeedsAuth, OAuthUrl: not null })];
        foreach (var server in waiting)
        {
            var token = (await credentials.GetAsync(server.Name, server.Connection!.OAuthUrl!, cancellationToken).ConfigureAwait(false))?.AccessToken;
            if (token is null || token == server.TokenAtSignIn) continue;
            await ReconnectAsync(server).WaitAsync(cancellationToken).ConfigureAwait(false);
            ActivateDiscovery(ui);
        }
    }

    // ---- Connections. Methods without "Async" are called with the lock held. ----

    private Server? Find(string name) => servers.Find(server => server.Name == name);

    private List<Server> RegisteredServers()
    {
        var registered = new List<Server>();
        var notes = new List<string>();
        foreach (var (name, config, extension) in host.GetRegisteredServers())
        {
            if (configured.FirstOrDefault(entry => McpNaming.Namespace(entry.Name) == McpNaming.Namespace(name)) is { } winner)
            {
                notes.Add($"\"{name}\" registered by {extension} is overridden by \"{winner.Name}\" in {winner.Source}");
                continue;
            }
            try
            {
                registered.Add(new Server(new McpServerEntry(name, McpServerConfig.Parse(name, config, options.App.ClientMetadataDocument is not null), extension, McpScope.Extension)) { Registered = config.ToJsonString() });
            }
            catch (McpConfigException error)
            {
                notes.Add($"{extension}: {error.Message}");
            }
        }
        overridden = notes;
        return registered;
    }

    private void Start(Server server)
    {
        var connection = new McpServerConnection(server.Entry, new McpConnectionOptions
        {
            App = options.App,
            Cwd = cwd,
            Credentials = credentials,
            ProviderToken = host.GetProviderTokenAsync,
            Log = log,
            CreateTransport = options.CreateTransport,
        });
        server.Connection = connection;
        connection.ToolsListed += _ => RegisterTools(server, connection);
        Attempt(server, () => connection.ConnectAsync());
    }

    /// <summary>Run a connection attempt in the background. Its failure shows in the connection's state.</summary>
    private void Attempt(Server server, Func<Task> connect)
    {
        var connection = server.Connection!;
        var ready = Task.Run(async () =>
        {
            await connect().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (connection is { State: McpServerState.NeedsAuth, OAuthUrl: { } url })
                server.TokenAtSignIn = (await credentials.GetAsync(server.Name, url).ConfigureAwait(false))?.AccessToken;
        });
        server.Ready = ready.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        if (server.ToolNames.Count > 0 || !McpPrompt.HasIndirectTools(server.Entry.Config)) return;
        var pending = PendingAsync(server.Ready);
        // The host may never look at it.
        _ = pending.ContinueWith(task => task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        host.RegisterPendingNamespace(McpPrompt.NamespaceOf(server.Entry, connection.Instructions), pending);

        async Task PendingAsync(Task attempt)
        {
            await attempt.ConfigureAwait(false);
            if (connection.State == McpServerState.Failed) throw new InvalidOperationException(FirstLine(connection.Error ?? "unknown error"));
            if (connection.State == McpServerState.NeedsAuth) throw new InvalidOperationException($"it needs a sign-in (/mcp login {server.Name})");
        }
    }

    private async Task ReconnectAsync(Server server)
    {
        Task ready;
        lock (gate)
        {
            if (server.Connection is not { } connection) return;
            var previous = server.Ready;
            Attempt(server, async () =>
            {
                await previous.ConfigureAwait(false);
                await connection.ReconnectAsync().ConfigureAwait(false);
            });
            ready = server.Ready;
        }
        await ready.ConfigureAwait(false);
    }

    private static async Task CloseAsync(Server server)
    {
        if (server.Connection is { } connection) await connection.DisposeAsync().ConfigureAwait(false);
        await server.Ready.ConfigureAwait(false);
    }

    private async Task ReportWhenReadyAsync(Server[] waiting, IMcpUi ui, CancellationToken token, bool withConfig)
    {
        await Task.WhenAll(waiting.Select(server => server.Ready)).ConfigureAwait(false);
        if (token.IsCancellationRequested) return;
        var lines = withConfig ? configErrors.Select(error => $"config: {error}").ToList() : [];
        foreach (var server in waiting)
        {
            if (server.Connection is not { } connection) continue;
            if (connection.State is McpServerState.NeedsAuth or McpServerState.Failed) lines.Add($"{server.Name}: {Describe(server)}");
            var demoted = connection.Tools.Where(tool => IsDemoted(server, tool)).Select(tool => tool.Name).ToArray();
            if (demoted.Length > 0) lines.Add($"{server.Name}: {string.Join(", ", demoted)} only reachable from codemode (parameter names providers reject)");
        }
        if (lines.Count > 0) ui.Notify($"MCP servers need attention:\n{string.Join('\n', lines.Select(line => $"  {line}"))}\nRun /mcp to fix.", McpNoticeLevel.Warning);
    }

    // ---- Tools ----

    /// <summary>A direct tool whose parameter names providers reject is reached from codemode instead.</summary>
    private static bool IsDemoted(Server server, Tool tool) => server.Entry.Config.ExposureOf(tool.Name) == McpExposure.Direct && !McpSchemas.IsDeclarable(Node(tool.InputSchema));

    private void RegisterTools(Server server, McpServerConnection connection)
    {
        lock (gate)
        {
            // Disabled, replaced or ended meanwhile.
            if (server.Connection != connection || !servers.Contains(server)) return;
            var offered = connection.Tools.DistinctBy(tool => tool.Name).ToArray();
            // All tools whose names become the same get a hash, so that none depends on the order of the list.
            var ambiguous = offered.GroupBy(tool => McpNaming.ToolName(server.Name, tool.Name)).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
            var space = McpPrompt.NamespaceOf(server.Entry, connection.Instructions);
            var current = new HashSet<string>();
            foreach (var tool in offered)
            {
                var owner = (server.Name, tool.Name);
                var name = McpNaming.ToolName(server.Name, tool.Name, candidate => ambiguous.Contains(candidate) || (owners.TryGetValue(candidate, out var other) && other != owner));
                owners[name] = owner;
                current.Add(name);
                Register(Define(server, tool, name, space));
            }
            // Tools cannot be unregistered; those the server withdrew become unreachable.
            foreach (var name in server.ToolNames.Except(current)) Register(definitions[name] with { Exposure = McpExposure.Hidden });
            server.ToolNames = current;
            SyncResourceTools();
        }
    }

    private void Register(McpTool tool)
    {
        definitions[tool.Name] = tool;
        host.RegisterTool(tool);
    }

    private void Hide(Server server)
    {
        foreach (var name in server.ToolNames) Register(definitions[name] with { Exposure = McpExposure.Hidden });
        server.ToolNames = [];
    }

    private McpTool Define(Server server, Tool tool, string name, McpNamespace space)
    {
        var label = $"{server.Name}/{tool.Name}";
        var title = tool.Title ?? tool.Annotations?.Title;
        var demoted = IsDemoted(server, tool);
        var annotations = tool.Annotations is { } hints ? new McpToolAnnotations(hints.ReadOnlyHint, hints.DestructiveHint, hints.IdempotentHint, hints.OpenWorldHint) : null;
        return new McpTool
        {
            Name = name,
            Label = label,
            Description = tool.Description?.Trim() is { Length: > 0 } description ? description : title ?? $"MCP tool {tool.Name} from server {server.Name}",
            Parameters = McpSchemas.NormalizeInput(Node(tool.InputSchema) as JsonObject ?? []),
            OutputSchema = McpSchemas.Result(tool.OutputSchema is { } output ? Node(output) : null),
            Exposure = demoted ? McpExposure.Codemode : server.Entry.Config.ExposureOf(tool.Name),
            Declarable = !demoted,
            Namespace = space,
            Annotations = annotations,
            ExecuteAsync = async (arguments, onProgress, cancellationToken) =>
            {
                var result = await Resolve(server.Name, tool.Name).CallToolAsync(tool.Name, arguments,
                    onProgress is null ? null : value => onProgress(value.Message ?? $"Progress {value.Progress}{(value.Total is { } total ? $"/{total}" : "")}"), cancellationToken).ConfigureAwait(false);
                bool readable;
                lock (gate) readable = ServersWithResources().Any(other => other.Name == server.Name);
                var converted = await McpContent.ConvertAsync(server.Name, tool.Name, result, readable).ConfigureAwait(false);
                return new McpToolResult(converted.Content, converted.Structured, converted.IsError, server.Name, tool.Name, converted.FullOutputPath);
            },
        };
    }

    /// <summary>The connection for a call. The one a tool was registered with may have been replaced since.</summary>
    private McpServerConnection Resolve(string serverName, string tool)
    {
        lock (gate)
        {
            if (Find(serverName) is not { Enabled: true, Connection: { } connection } server) throw new InvalidOperationException($"MCP server \"{serverName}\" is disabled.");
            if (server.Entry.Config.ExposureOf(tool) == McpExposure.Hidden || (connection.State == McpServerState.Connected && connection.Tools.All(offered => offered.Name != tool)))
                throw new InvalidOperationException($"MCP tool \"{serverName}/{tool}\" is no longer available.");
            return connection;
        }
    }

    private IEnumerable<Server> ServersWithResources() => servers.Where(server => server is { Enabled: true, Connection.HasResources: true } && server.Entry.Config.Exposure != McpExposure.Hidden);

    /// <summary>Register the resource tools with the widest exposure of the servers they reach, or hide them.</summary>
    private void SyncResourceTools()
    {
        var exposures = ServersWithResources().Select(server => server.Entry.Config.Exposure).ToHashSet();
        var next = new[] { McpExposure.Direct, McpExposure.Codemode, McpExposure.Deferred }.Where(exposures.Contains).Append(McpExposure.Hidden).First();
        if (next == (resourceExposure ?? McpExposure.Hidden)) return;
        var wasDirect = resourceExposure == McpExposure.Direct;
        resourceExposure = next;
        foreach (var tool in McpResourceTools.Create(next, () =>
        {
            lock (gate) return [.. ServersWithResources().Select(server => server.Connection!)];
        })) Register(tool);
        if (wasDirect) host.SetActiveTools([.. host.GetActiveTools().Where(name => !McpNaming.IsResourceTool(name))]);
    }

    /// <summary>
    /// Activate the tool that reaches tools not declared to the model: codemode for <c>codemode</c> exposure, tool search
    /// for <c>deferred</c>. Warns once when neither can.
    /// </summary>
    private void ActivateDiscovery(IMcpUi ui)
    {
        string? warning = null;
        lock (gate)
        {
            var enabled = servers.Where(server => server.Enabled).ToArray();
            var needsCodemode = enabled.Any(server => server.Entry.Config.PossibleExposures.Contains(McpExposure.Codemode) || server.Connection?.Tools.Any(tool => IsDemoted(server, tool)) == true);
            var needsSearch = enabled.Any(server => server.Entry.Config.PossibleExposures.Contains(McpExposure.Deferred));
            if (!needsCodemode && !needsSearch) return;
            var reaching = host.GetTools().Where(tool => tool.Reaches is not null).Select(tool => tool.Name).ToHashSet();
            var active = host.GetActiveTools().ToList();
            var before = active.Count;
            if (needsCodemode && autoEnableCodemode) Activate(options.CodemodeTool);
            if (needsSearch) Activate(options.ToolSearchTool);
            if (active.Count > before) host.SetActiveTools(active);
            if (warnedUnreachable || new[] { options.CodemodeTool, options.ToolSearchTool }.Any(name => reaching.Contains(name) && active.Contains(name))) return;
            warnedUnreachable = true;
            var reason = needsCodemode && !autoEnableCodemode && reaching.Contains(options.CodemodeTool) ? " (autoEnableCodemode is false)" : "";
            warning = $"MCP tools are only reachable from the codemode or tool_search tool, but neither is active{reason}; they cannot be called.";

            void Activate(string name)
            {
                if (reaching.Contains(name) && !active.Contains(name)) active.Add(name);
            }
        }
        ui.Notify(warning, McpNoticeLevel.Warning);
    }

    private static JsonNode? Node(JsonElement element) => JsonSerializer.SerializeToNode(element);
    private static string FirstLine(string text) => text.Split('\n', 2)[0];
}
