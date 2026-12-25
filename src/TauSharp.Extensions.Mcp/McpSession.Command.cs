using TauSharp.Mcp;

namespace TauSharp.Extensions.Mcp;

/// <summary>The <c>/mcp</c> command.</summary>
public sealed partial class McpSession
{
    public const string CommandDescription = "Manage MCP servers: sign in, reconnect, enable or disable, and change exposure";
    private const string Usage = "Usage: /mcp, /mcp login [server], /mcp logout [server], /mcp reconnect [server]";
    private static readonly string[] Actions = ["login", "logout", "reconnect"];

    private static readonly McpChoice[] ExposureChoices =
    [
        new("codemode", "codemode", "called from codemode scripts, which find them with api()"),
        new("deferred", "deferred", "not declared until tool_search loads them, then called directly"),
        new("direct", "direct", "declared to the model like built-in tools"),
        new("hidden", "hidden", "unreachable"),
    ];

    /// <summary>Run <c>/mcp</c> with its arguments.</summary>
    public async Task RunCommandAsync(string arguments, IMcpUi ui, CancellationToken cancellationToken = default)
    {
        var words = arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            if (ui.IsInteractive) await ManageAsync(ui, cancellationToken).ConfigureAwait(false);
            else
            {
                await startup.WaitAsync(cancellationToken).ConfigureAwait(false);
                ui.Notify(FormatStatus());
            }
            return;
        }
        if (words.Length > 2 || !Actions.Contains(words[0]))
        {
            ui.Notify(Usage, McpNoticeLevel.Warning);
            return;
        }
        var action = words[0];
        await startup.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (await PickAsync(action, words.ElementAtOrDefault(1), ui, cancellationToken).ConfigureAwait(false) is not { } server) return;
        switch (action)
        {
            case "login":
                var failure = await SignInAsync(server, ui, cancellationToken).ConfigureAwait(false);
                if (failure is null) ui.Notify($"Signed in to MCP server \"{server.Name}\" ({server.Connection?.Tools.Count ?? 0} tools).");
                else ui.Notify(failure, McpNoticeLevel.Error);
                break;
            case "logout":
                var removed = await server.Connection!.SignOutAsync(cancellationToken).ConfigureAwait(false);
                ui.Notify(removed ? $"Signed out of MCP server \"{server.Name}\"." : $"No stored credentials for MCP server \"{server.Name}\".");
                break;
            case "reconnect":
                await ReconnectAsync(server).WaitAsync(cancellationToken).ConfigureAwait(false);
                ActivateDiscovery(ui);
                var connected = server.Connection?.State == McpServerState.Connected;
                ui.Notify(connected ? $"Reconnected to MCP server \"{server.Name}\" ({Describe(server)})." : $"MCP server \"{server.Name}\" {Describe(server)}", connected ? McpNoticeLevel.Info : McpNoticeLevel.Error);
                break;
        }
    }

    /// <summary>Completions of the arguments typed so far.</summary>
    public IReadOnlyList<McpChoice> Complete(string prefix)
    {
        var words = prefix.TrimStart().Split(' ');
        if (words.Length == 1) return [.. Actions.Where(action => action.StartsWith(words[0], StringComparison.Ordinal)).Select(action => new McpChoice(action + " ", action))];
        if (words.Length > 2 || !Actions.Contains(words[0])) return [];
        lock (gate)
        {
            return [.. servers.Where(server => IsEligible(words[0], server) && server.Name.StartsWith(words[1], StringComparison.Ordinal))
                .Select(server => new McpChoice($"{words[0]} {server.Name}", server.Name, Describe(server)))];
        }
    }

    /// <summary>Every server with its state, for sessions without dialogs.</summary>
    public string FormatStatus()
    {
        lock (gate)
        {
            var lines = servers.Select(server =>
            {
                var hint = server.Connection?.State switch
                {
                    McpServerState.NeedsAuth when server.Enabled => $", run /mcp login {server.Name}",
                    McpServerState.Disconnected => ", reconnects on next call",
                    _ => "",
                };
                var error = server is { Enabled: true, Connection: { Error: { } text, State: not McpServerState.Connected } } ? $"\n    {text.ReplaceLineEndings("\n    ")}" : "";
                return $"{server.Name}: {Describe(server, withError: false)}{hint} ({server.Entry.Config.Exposure.ToName()}){error}";
            }).Concat(Notices()).ToArray();
            return lines.Length > 0 ? string.Join('\n', lines) : $"No MCP servers configured. Add them to {options.App.GlobalConfigPath} or {options.App.ProjectDirName}/mcp.json.";
        }
    }

    private IEnumerable<string> Notices() => configErrors.Select(error => $"config error: {error}").Concat(overridden.Select(note => $"overridden: {note}"));

    private static bool IsEligible(string action, Server server) => action == "reconnect" ? server.Connection is not null : server.Connection?.OAuthUrl is not null;

    /// <summary>The named server, or the only one the action fits, or the one the user picks.</summary>
    private async Task<Server?> PickAsync(string action, string? name, IMcpUi ui, CancellationToken cancellationToken)
    {
        var none = action == "reconnect" ? "No enabled MCP server to reconnect." : "No enabled MCP server uses OAuth. Only HTTP servers without an Authorization header do.";
        Server[] candidates;
        lock (gate)
        {
            candidates = [.. servers.Where(server => name is null || server.Name == name)];
            if (name is not null && candidates.Length == 0) none = $"No MCP server named \"{name}\".";
            candidates = [.. candidates.Where(server => IsEligible(action, server))];
        }
        if (candidates.Length == 0)
        {
            ui.Notify(none, McpNoticeLevel.Error);
            return null;
        }
        if (candidates.Length == 1) return candidates[0];
        var preferred = candidates.Where(server => action == "reconnect"
            ? server.Connection?.State is McpServerState.Failed or McpServerState.Disconnected
            : server.Connection?.State == McpServerState.NeedsAuth).ToArray();
        if (preferred.Length == 1) return preferred[0];
        if (!ui.IsInteractive)
        {
            ui.Notify($"Name one of: {string.Join(", ", candidates.Select(server => server.Name))}", McpNoticeLevel.Error);
            return null;
        }
        var choice = await ui.SelectAsync("MCP server", [.. candidates.Select(server => new McpChoice(server.Name, server.Name, Describe(server)))], cancellationToken).ConfigureAwait(false);
        return candidates.FirstOrDefault(server => server.Name == choice?.Value);
    }

    /// <summary>Returns why the sign-in failed, or null.</summary>
    private async Task<string?> SignInAsync(Server server, IMcpUi ui, CancellationToken cancellationToken)
    {
        if (server.Connection is not { } connection) return $"MCP server \"{server.Name}\" is disabled.";
        if (!ui.IsInteractive) return $"Signing in to MCP server \"{server.Name}\" requires interactive mode.";
        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Token);
            await connection.SignInAsync(new McpSignInPrompt
            {
                ShowAuthorizationUrl = url =>
                {
                    ui.Notify($"Sign in to MCP server \"{server.Name}\" in your browser:\n{url.AbsoluteUri}");
                    options.OpenUrl(url);
                },
                PromptForRedirectUrl = token => ui.InputAsync(
                    $"Waiting for sign-in to \"{server.Name}\". If the browser cannot reach this machine, paste the URL it was redirected to.", "http://127.0.0.1:.../callback?code=...", token),
            }, cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return "Sign-in cancelled.";
        }
        catch (Exception error)
        {
            return $"Sign-in failed: {error.Message}";
        }
        await ReconnectAsync(server).ConfigureAwait(false);
        ActivateDiscovery(ui);
        return connection.State == McpServerState.Connected ? null : $"Signed in, but MCP server \"{server.Name}\" {Describe(server)}";
    }

    // ---- Manager ----

    private async Task ManageAsync(IMcpUi ui, CancellationToken cancellationToken)
    {
        while (true)
        {
            McpChoice[] choices;
            string title;
            lock (gate)
            {
                choices = [.. servers.OrderBy(Rank).ThenBy(server => server.Name, StringComparer.Ordinal).Select(server => new McpChoice(server.Name, server.Name,
                    $"{Describe(server)} · {server.Entry.Config.Exposure.ToName()} · {(server.Entry.Override is null ? server.Entry.Scope.ToString().ToLowerInvariant() : "global, project override")}"))];
                title = string.Join('\n', Notices().Prepend("MCP servers"));
            }
            if (choices.Length == 0)
            {
                ui.Notify(FormatStatus());
                return;
            }
            if (await ui.SelectAsync(title, choices, cancellationToken).ConfigureAwait(false) is not { } picked) return;
            string? message = null;
            while (true)
            {
                Server? server;
                lock (gate) server = Find(picked.Value);
                if (server is null) break;
                var (details, actions) = Menu(server, message);
                if (await ui.SelectAsync(details, actions, cancellationToken).ConfigureAwait(false) is not { } action) break;
                message = await RunActionAsync(server, action.Value, ui, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private (string Details, McpChoice[] Actions) Menu(Server server, string? message)
    {
        lock (gate)
        {
            var (entry, connection) = (server.Entry, server.Connection);
            var state = connection?.State;
            var saved = entry.Scope == McpScope.Extension ? "for this session" : $"saved to {entry.Override ?? entry.Source}";
            var inProject = entry.Scope == McpScope.Global && entry.Override is null && projectConfig is not null;
            var actions = new List<McpChoice>();
            if (!server.Enabled)
            {
                actions.Add(new("enable", "Enable", saved));
                if (inProject) actions.Add(new("enable-project", "Enable in this project", $"saved to {projectConfig}"));
            }
            else
            {
                if (state == McpServerState.NeedsAuth && connection!.OAuthUrl is not null) actions.Add(new("signin", "Sign in", "opens the browser"));
                if (state == McpServerState.Connected) actions.Add(new("tools", "Tools", $"{connection!.Tools.Count} offered"));
                if (state is not McpServerState.Connecting) actions.Add(new("reconnect", "Reconnect"));
                if (state == McpServerState.Connected && connection!.OAuthUrl is not null) actions.Add(new("signout", "Sign out", "deletes the stored credentials"));
                actions.Add(new("exposure", "Exposure", entry.Config.Exposure.ToName()));
                actions.Add(new("disable", "Disable", saved));
                if (inProject) actions.Add(new("disable-project", "Disable in this project", $"saved to {projectConfig}"));
            }
            var details = new[]
            {
                $"MCP server {server.Name}",
                entry.Config.Transport,
                $"{entry.Scope.ToString().ToLowerInvariant()}: {entry.Source}",
                entry.Override is { } path ? $"project override: {path}" : null,
                $"State: {Describe(server, withError: false)}",
                state == McpServerState.Connected ? null : connection?.Error,
                message,
            };
            return (string.Join('\n', details.OfType<string>()), [.. actions]);
        }
    }

    /// <summary>Returns a message to show in the menu, or null.</summary>
    private async Task<string?> RunActionAsync(Server server, string action, IMcpUi ui, CancellationToken cancellationToken)
    {
        switch (action)
        {
            case "signin":
                return await SignInAsync(server, ui, cancellationToken).ConfigureAwait(false);
            case "signout":
                await server.Connection!.SignOutAsync(cancellationToken).ConfigureAwait(false);
                return null;
            case "reconnect":
                await ReconnectAsync(server).WaitAsync(cancellationToken).ConfigureAwait(false);
                ActivateDiscovery(ui);
                return null;
            case "tools":
                var exposure = server.Entry.Config.Exposure;
                await ui.SelectAsync($"Tools of {server.Name} (exposure {exposure.ToName()})", [.. server.Connection!.Tools.Select(tool =>
                {
                    var own = server.Entry.Config.ExposureOf(tool.Name);
                    return new McpChoice(tool.Name, tool.Name, $"{(own == exposure ? "" : $"[{own.ToName()}] ")}{FirstLine(tool.Description ?? "")}");
                })], cancellationToken).ConfigureAwait(false);
                return null;
            case "exposure":
                var choice = await ui.SelectAsync($"Exposure of {server.Name} (now {server.Entry.Config.Exposure.ToName()})", ExposureChoices, cancellationToken).ConfigureAwait(false);
                return McpExposures.TryParse(choice?.Value, out var chosen) && chosen != server.Entry.Config.Exposure ? SetExposure(server, chosen, ui) : null;
            default:
                return await SetEnabledAsync(server, action.StartsWith("enable", StringComparison.Ordinal), action.EndsWith("-project", StringComparison.Ordinal), ui).ConfigureAwait(false);
        }
    }

    /// <summary>Save a change to the file that defines the server; servers of extensions change for the session only.</summary>
    private string? Save(Server server, McpServerPatch patch, bool inProject)
    {
        var entry = server.Entry;
        if (entry.Scope != McpScope.Extension)
        {
            var path = inProject ? projectConfig! : entry.Override ?? entry.Source;
            try
            {
                McpConfigFile.Update(path, server.Name, patch, asOverride: inProject || entry.Override is not null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or McpConfigException or System.Text.Json.JsonException)
            {
                return $"Could not update {path}: {error.Message}";
            }
            if (inProject) entry = entry with { Override = path };
        }
        // The project may override it again later, so the raw entry has to follow.
        var raw = (System.Text.Json.Nodes.JsonObject)entry.Config.Raw.DeepClone();
        if (patch.Enabled is { } enabled) raw["enabled"] = enabled;
        if (patch.Exposure is { } exposure) raw["exposure"] = exposure.ToName();
        server.Entry = entry with { Config = entry.Config with { Raw = raw, Enabled = patch.Enabled ?? entry.Config.Enabled, Exposure = patch.Exposure ?? entry.Config.Exposure } };
        return null;
    }

    private async Task<string?> SetEnabledAsync(Server server, bool enabled, bool inProject, IMcpUi ui)
    {
        McpServerConnection? closing = null;
        lock (gate)
        {
            if (Save(server, new McpServerPatch(Enabled: enabled), inProject) is { } failed) return failed;
            if (enabled && server.Connection is null) Start(server);
            else if (!enabled)
            {
                (closing, server.Connection) = (server.Connection, null);
                Hide(server);
                SyncResourceTools();
            }
        }
        if (closing is not null) await closing.DisposeAsync().ConfigureAwait(false);
        await server.Ready.ConfigureAwait(false);
        ActivateDiscovery(ui);
        return null;
    }

    private string? SetExposure(Server server, McpExposure exposure, IMcpUi ui)
    {
        lock (gate)
        {
            if (Save(server, new McpServerPatch(Exposure: exposure), inProject: false) is { } failed) return failed;
        }
        if (server.Connection is { State: McpServerState.Connected } connection) RegisterTools(server, connection);
        lock (gate)
        {
            SyncResourceTools();
            // Tools that are no longer direct leave the declared set.
            host.SetActiveTools([.. host.GetActiveTools().Where(name => !server.ToolNames.Contains(name) || definitions[name].Exposure == McpExposure.Direct)]);
        }
        ActivateDiscovery(ui);
        return null;
    }

    /// <summary>Servers that need the user come first.</summary>
    private static int Rank(Server server) => !server.Enabled ? 5 : server.Connection?.State switch
    {
        McpServerState.NeedsAuth => 0,
        McpServerState.Failed => 1,
        McpServerState.Disconnected => 2,
        McpServerState.Connected => 4,
        _ => 3,
    };

    private static string Describe(Server server, bool withError = true) => !server.Enabled ? "disabled" : server.Connection switch
    {
        null => "starting",
        { State: McpServerState.NeedsAuth } => "needs sign-in",
        { State: McpServerState.Failed } failed => withError ? $"failed: {FirstLine(failed.Error ?? "unknown error")}" : "failed",
        { State: McpServerState.Connected } connected => $"connected, {connected.Tools.Count} tool{(connected.Tools.Count == 1 ? "" : "s")}{(connected.HasResources ? ", resources" : "")}",
        var other => other.State.ToString().ToLowerInvariant(),
    };
}
