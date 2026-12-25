using System.Text.Json;
using System.Text.Json.Nodes;
using TauSharp.Mcp;

namespace TauSharp.Extensions.Mcp;

/// <summary>What the <c>tausharp mcp</c> shell commands need from the harness.</summary>
public sealed record McpCliOptions
{
    public required McpApp App { get; init; }
    public required string Cwd { get; init; }
    /// <summary>Whether the user trusts the project in <see cref="Cwd"/>; its <c>mcp.json</c> is ignored otherwise.</summary>
    public bool ProjectTrusted { get; init; }
    public Func<string, CancellationToken, Task<string?>>? ProviderToken { get; init; }
    public Action<Uri> OpenUrl { get; init; } = Browser.Open;
    public TextWriter Output { get; init; } = Console.Out;
    public TextWriter Error { get; init; } = Console.Error;
    /// <summary>Reads a pasted redirect address. Defaults to the terminal when there is one.</summary>
    public Func<CancellationToken, Task<string?>>? ReadLine { get; init; } = Console.IsInputRedirected ? null : token => Task.Run(Console.In.ReadLine, token).WaitAsync(token);
}

/// <summary>
/// The <c>tausharp mcp</c> shell commands: add, remove and check servers and sign in to them without a session. Agents can
/// run them too.
/// </summary>
public sealed class McpCli(McpCliOptions options)
{
    private sealed class UsageException(string message) : Exception(message);

    private readonly McpApp app = options.App;
    private readonly McpCredentialStore credentials = new(options.App.CredentialsPath);
    private readonly string projectConfig = options.App.ProjectConfigPath(options.Cwd);

    private string Help => $$"""
        Usage:
          {{app.Name}} mcp add <server> [options] -- <command> [args...]
          {{app.Name}} mcp add <server> [options] --url <url>
          {{app.Name}} mcp remove <server> [-l]
          {{app.Name}} mcp list [--json]
          {{app.Name}} mcp login <server> [-l] [--timeout <seconds>]
          {{app.Name}} mcp logout <server> [-l]

        Reads {{app.GlobalConfigPath}} and, in trusted projects, {{app.ProjectDirName}}/mcp.json.

          -l, --local             Use {{app.ProjectDirName}}/mcp.json in the current project

        Options for add:
          --url <url>             Streamable HTTP server URL (instead of a command)
          --env <KEY=VALUE>       Environment variable for a stdio server (repeatable)
          --cwd <dir>             Working directory for a stdio server
          --header <KEY=VALUE>    HTTP header (repeatable)
          --bearer-token-env-var <NAME>  Send "Authorization: Bearer ${NAME}"
          --oauth-client-id <id>  Pre-registered OAuth client id
          --oauth-client-secret <secret>  May be ${NAME} or !command
          --oauth-callback-port <port>  Fixed OAuth callback port
          --oauth-client-name <name>  Client name sent when registering
          --oauth-client-registration <mode>  auto (default), cimd, or dcr
          --exposure <mode>       codemode (default), deferred, direct, or hidden
          --description <text>    What the server offers, shown in the system prompt

        Other options:
          --json                  Print the list as JSON
          --timeout <seconds>     Time limit for the whole sign-in (default: 300)
        """;

    /// <summary>Run the arguments after <c>tausharp mcp</c>. Returns the exit code.</summary>
    public async Task<int> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        var own = arguments.TakeWhile(argument => argument != "--").ToArray();
        if (arguments.Count == 0 || arguments[0] == "help" || own.Contains("--help") || own.Contains("-h"))
        {
            options.Output.WriteLine(Help);
            return 0;
        }
        string[] rest = [.. arguments.Skip(1)];
        try
        {
            return arguments[0] switch
            {
                "add" => Add(rest),
                "remove" => Remove(rest),
                "list" => await ListAsync(rest, cancellationToken).ConfigureAwait(false),
                "login" => await LoginAsync(rest, cancellationToken).ConfigureAwait(false),
                "logout" => await LogoutAsync(rest, cancellationToken).ConfigureAwait(false),
                var unknown => throw new UsageException($"Unknown mcp command \"{unknown}\"."),
            };
        }
        catch (UsageException error)
        {
            options.Error.WriteLine($"{error.Message}\nUse \"{app.Name} mcp --help\" for usage.");
            return 1;
        }
        catch (Exception error) when (error is McpConfigException or IOException or UnauthorizedAccessException or JsonException)
        {
            options.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private int Add(string[] arguments)
    {
        string[] httpOnly = ["header", "bearer-token-env-var", "oauth-client-id", "oauth-client-secret", "oauth-callback-port", "oauth-client-name", "oauth-client-registration"];
        string[] stdioOnly = ["env", "cwd"];
        var parsed = Parse(arguments, ["local"], ["url", "exposure", "description", .. httpOnly, .. stdioOnly], maxPositional: 2);
        var command = parsed.Positional.Skip(1).ToArray();
        var url = parsed.Value("url");
        if (parsed.Positional.Count == 0 || (url is null) == (command.Length == 0)) throw new UsageException($"Usage: {app.Name} mcp add <server> [options] (--url <url> | -- <command> [args...])");
        if ((url is null ? httpOnly : stdioOnly).FirstOrDefault(parsed.Has) is { } misplaced)
            throw new UsageException($"--{misplaced} only applies to {(url is null ? "HTTP servers (--url)" : "stdio servers")}.");
        var name = parsed.Positional[0];
        var entry = new JsonObject();
        if (url is not null)
        {
            entry["url"] = url;
            var headers = Pairs(parsed, "header");
            if (parsed.Value("bearer-token-env-var") is { } variable) headers["Authorization"] = $"Bearer ${{{variable}}}";
            if (headers.Count > 0) entry["headers"] = headers;
            var oauth = new JsonObject();
            foreach (var (option, key) in new[] { ("oauth-client-id", "clientId"), ("oauth-client-secret", "clientSecret"), ("oauth-client-name", "clientName"), ("oauth-client-registration", "clientRegistration") })
                if (parsed.Value(option) is { } value) oauth[key] = value;
            if (parsed.Value("oauth-callback-port") is { } port) oauth["callbackPort"] = int.TryParse(port, out var number) ? number : throw new UsageException("--oauth-callback-port must be a port number.");
            if (oauth.Count > 0) entry["oauth"] = oauth;
        }
        else
        {
            entry["command"] = command[0];
            if (command.Length > 1) entry["args"] = new JsonArray([.. command.Skip(1).Select(argument => (JsonNode)argument)]);
            var env = Pairs(parsed, "env");
            if (env.Count > 0) entry["env"] = env;
            if (parsed.Value("cwd") is { } cwd) entry["cwd"] = cwd;
        }
        if (parsed.Value("exposure") is { } exposure) entry["exposure"] = exposure;
        if (parsed.Value("description") is { } description) entry["description"] = description;
        var config = McpServerConfig.Parse(name, entry, app.ClientMetadataDocument is not null);

        var local = parsed.Has("local");
        var path = local ? projectConfig : app.GlobalConfigPath;
        var replaced = McpConfigFile.Add(path, name, config);
        options.Output.WriteLine($"{(replaced ? "Replaced" : "Added")} {(local ? "project" : "global")} MCP server \"{name}\" in {path}.");
        if (local && !options.ProjectTrusted) options.Output.WriteLine($"The project is not trusted, so {path} is ignored until you start {app.Name} in the project and trust it.");
        options.Output.WriteLine($"Check it with: {app.Name} mcp list{(config is McpHttpServerConfig { UsesOAuth: true } ? $". If it requires sign-in: {app.Name} mcp login {name}" : "")}");
        return 0;
    }

    private int Remove(string[] arguments)
    {
        var parsed = Parse(arguments, ["local"], []);
        if (parsed.Positional is not [var name]) throw new UsageException($"Usage: {app.Name} mcp remove <server> [-l]");
        var (path, scope) = parsed.Has("local") ? (projectConfig, "project") : (app.GlobalConfigPath, "global");
        if (McpConfigFile.Remove(path, name))
        {
            options.Output.WriteLine($"Removed {scope} MCP server \"{name}\" from {path}.");
            return 0;
        }
        options.Error.WriteLine($"No {scope} MCP server named \"{name}\" in {path}.");
        return 1;
    }

    private async Task<int> ListAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var parsed = Parse(arguments, ["json"], []);
        if (parsed.Positional.Count > 0) throw new UsageException($"Usage: {app.Name} mcp list [--json]");
        var loaded = Load();
        var reports = await Task.WhenAll(loaded.Servers.Select(entry => CheckAsync(entry, cancellationToken))).ConfigureAwait(false);
        var failed = loaded.Errors.Count > 0 || reports.Any(report => (string?)report["state"] is not ("connected" or "disabled"));
        var note = UntrustedNote();
        if (parsed.Has("json"))
        {
            var output = new JsonObject { ["servers"] = new JsonArray([.. reports]), ["errors"] = new JsonArray([.. loaded.Errors.Select(error => (JsonNode)error)]) };
            if (note is not null) output["note"] = note;
            options.Output.WriteLine(output.ToJsonString(new JsonSerializerOptions(McpContent.Readable) { WriteIndented = true }));
            return failed ? 1 : 0;
        }
        if (reports.Length == 0 && loaded.Errors.Count == 0) options.Output.WriteLine($"No MCP servers configured. Add them to {app.GlobalConfigPath} or {app.ProjectDirName}/mcp.json.");
        foreach (var (entry, report) in loaded.Servers.Zip(reports))
        {
            var tools = (JsonArray)report["tools"]!;
            var state = (string)report["state"]!;
            options.Output.WriteLine($"{entry.Name}: {state switch { "connected" => $"connected, {tools.Count} tool{(tools.Count == 1 ? "" : "s")}", "needs-auth" => "needs sign-in", _ => state }} ({entry.Config.Exposure.ToName()}, {entry.Scope.ToString().ToLowerInvariant()})");
            options.Output.WriteLine($"  {entry.Config.Transport}");
            if (entry.Override is not null) options.Output.WriteLine($"  project override: {entry.Override}");
            if (state == "needs-auth")
                options.Output.WriteLine(entry.Config is McpHttpServerConfig { AuthProvider: { } provider } ? $"  sign in with: /login {provider} in {app.Name}" : $"  sign in with: {app.Name} mcp login {entry.Name}");
            if (tools.Count > 0)
                options.Output.WriteLine($"  tools: {string.Join(", ", tools.Select(tool => entry.Config.ExposureOf((string)tool!) is var own && own != entry.Config.Exposure ? $"{(string)tool!} [{own.ToName()}]" : (string)tool!))}");
            if (report["resources"] is not null) options.Output.WriteLine("  offers resources");
            if (report["error"] is { } error) options.Output.WriteLine($"  {((string)error!).ReplaceLineEndings("\n  ")}");
        }
        foreach (var error in loaded.Errors) options.Output.WriteLine($"config error: {error}");
        if (note is not null) options.Output.WriteLine(note);
        return failed ? 1 : 0;
    }

    private async Task<JsonObject> CheckAsync(McpServerEntry entry, CancellationToken cancellationToken)
    {
        var report = new JsonObject
        {
            ["name"] = entry.Name,
            ["scope"] = entry.Scope.ToString().ToLowerInvariant(),
            ["source"] = entry.Source,
            ["enabled"] = entry.Config.Enabled,
            ["exposure"] = entry.Config.Exposure.ToName(),
            ["transport"] = entry.Config.Transport,
            ["state"] = "disabled",
            ["tools"] = new JsonArray(),
        };
        if (entry.Override is not null) report["override"] = entry.Override;
        if (!entry.Config.Enabled) return report;
        var connection = Connect(entry);
        await using (connection.ConfigureAwait(false))
        {
            // The connection keeps the state and error.
            await connection.ConnectAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
            report["state"] = connection.State == McpServerState.NeedsAuth ? "needs-auth" : connection.State.ToString().ToLowerInvariant();
            report["tools"] = new JsonArray([.. connection.Tools.Select(tool => (JsonNode)tool.Name)]);
            if (connection.HasResources) report["resources"] = true;
            if (connection is { State: not McpServerState.Connected, Error: { } error }) report["error"] = error;
            return report;
        }
    }

    private async Task<int> LoginAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var (entry, parsed) = Target("login", arguments, ["timeout"]);
        if (!double.TryParse(parsed.Value("timeout") ?? "300", System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds is not (> 0 and < 1_000_000))
            throw new UsageException("--timeout must be a positive number of seconds.");
        var connection = Connect(entry);
        await using (connection.ConfigureAwait(false))
        {
            // Connecting first tells whether a sign-in is needed, and for what.
            await connection.ConnectAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (connection.State == McpServerState.Connected)
            {
                options.Output.WriteLine($"Already signed in to MCP server \"{entry.Name}\" ({connection.Tools.Count} tools).");
                return 0;
            }
            if (connection.State != McpServerState.NeedsAuth) return Fail($"MCP server \"{entry.Name}\" failed to connect: {connection.Error}");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                await connection.SignInAsync(new McpSignInPrompt
                {
                    ShowAuthorizationUrl = url =>
                    {
                        options.Output.WriteLine($"Sign in to MCP server \"{entry.Name}\" in your browser:\n{url.AbsoluteUri}");
                        options.OpenUrl(url);
                    },
                    PromptForRedirectUrl = options.ReadLine is not { } read ? null : token =>
                    {
                        options.Error.Write("If the browser cannot reach this machine, paste the URL it was redirected to: ");
                        return read(token);
                    },
                }, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Fail($"Sign-in to MCP server \"{entry.Name}\" was cancelled or not completed within {seconds} seconds.");
            }
            catch (Exception error)
            {
                return Fail($"Sign-in to MCP server \"{entry.Name}\" failed: {error.Message}");
            }
            await connection.ReconnectAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (connection.State != McpServerState.Connected) return Fail($"Signed in, but MCP server \"{entry.Name}\" failed to connect: {connection.Error ?? "it asks for sign-in again"}");
            options.Output.WriteLine($"Signed in to MCP server \"{entry.Name}\" ({connection.Tools.Count} tools).");
            return 0;
        }
    }

    private async Task<int> LogoutAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var (entry, _) = Target("logout", arguments, []);
        var removed = await credentials.RemoveAsync(entry.Name, ((McpHttpServerConfig)entry.Config).Url, cancellationToken).ConfigureAwait(false);
        options.Output.WriteLine(removed ? $"Signed out of MCP server \"{entry.Name}\"." : $"No stored credentials for MCP server \"{entry.Name}\".");
        return 0;
    }

    /// <summary>The OAuth server a login or logout names.</summary>
    private (McpServerEntry Entry, Arguments Parsed) Target(string command, string[] arguments, string[] values)
    {
        var parsed = Parse(arguments, ["local"], values);
        if (parsed.Positional is not [var name]) throw new UsageException($"Usage: {app.Name} mcp {command} <server> [-l]");
        var loaded = Load();
        if (loaded.Servers.FirstOrDefault(server => server.Name == name) is not { } entry)
            throw new McpConfigException($"No MCP server named \"{name}\". Configured: {(loaded.Servers.Count == 0 ? "none" : string.Join(", ", loaded.Servers.Select(server => server.Name)))}.{(UntrustedNote() is { } note ? $" {note}" : "")}");
        if (parsed.Has("local") && entry.Scope != McpScope.Project) throw new McpConfigException($"MCP server \"{name}\" is defined in {entry.Source}, not in the project; omit --local.");
        if (entry.Config is McpHttpServerConfig { AuthProvider: { } provider }) throw new McpConfigException($"MCP server \"{name}\" uses the credentials of provider \"{provider}\". Run /{command} {provider} in {app.Name}.");
        if (entry.Config is not McpHttpServerConfig { UsesOAuth: true }) throw new McpConfigException($"MCP server \"{name}\" does not use OAuth. Only HTTP servers without an Authorization header do.");
        return (entry, parsed);
    }

    private LoadedMcpConfig Load() => McpConfigFile.Load(app, options.Cwd, options.ProjectTrusted);

    private string? UntrustedNote() => !options.ProjectTrusted && File.Exists(projectConfig)
        ? $"{projectConfig} is ignored because the project is not trusted. Start {app.Name} in the project to trust it." : null;

    private McpServerConnection Connect(McpServerEntry entry) => new(entry, new McpConnectionOptions
    {
        App = app,
        Cwd = options.Cwd,
        Credentials = credentials,
        ProviderToken = options.ProviderToken,
        Log = new McpServerLog(app.LogPath),
    });

    private int Fail(string message)
    {
        options.Error.WriteLine(message);
        return 1;
    }

    private static JsonObject Pairs(Arguments parsed, string option)
    {
        var pairs = new JsonObject();
        foreach (var pair in parsed.Options.GetValueOrDefault(option) ?? [])
        {
            var split = pair.Split('=', 2);
            if (split.Length < 2 || split[0] == "") throw new UsageException($"--{option} expects KEY=VALUE, got \"{pair}\".");
            pairs[split[0]] = split[1];
        }
        return pairs;
    }

    private sealed record Arguments(List<string> Positional, Dictionary<string, List<string>> Options)
    {
        public bool Has(string option) => Options.ContainsKey(option);
        public string? Value(string option) => Options.GetValueOrDefault(option)?[^1];
    }

    /// <summary>
    /// Options end at <c>--</c>, or once there are <paramref name="maxPositional"/> other arguments, so that the options of a
    /// server's command are left alone.
    /// </summary>
    private static Arguments Parse(string[] arguments, string[] flags, string[] values, int maxPositional = int.MaxValue)
    {
        var parsed = new Arguments([], []);
        for (var index = 0; index < arguments.Length; index++)
        {
            var argument = arguments[index] == "-l" ? "--local" : arguments[index];
            if (argument == "--" || parsed.Positional.Count >= maxPositional)
            {
                parsed.Positional.AddRange(arguments[(argument == "--" ? index + 1 : index)..]);
                break;
            }
            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                parsed.Positional.Add(argument);
                continue;
            }
            var name = argument[2..];
            if (flags.Contains(name)) parsed.Options[name] = [];
            else if (!values.Contains(name)) throw new UsageException($"Unknown option {arguments[index]}.");
            else if (++index == arguments.Length) throw new UsageException($"{argument} needs a value.");
            else if (parsed.Options.TryGetValue(name, out var list)) list.Add(arguments[index]);
            else parsed.Options[name] = [arguments[index]];
        }
        return parsed;
    }
}
