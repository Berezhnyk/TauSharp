using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace TauSharp.Mcp;

public enum McpServerState
{
    Connecting,
    Connected,
    /// <summary>The connection dropped; the next call reconnects.</summary>
    Disconnected,
    NeedsAuth,
    Failed,
    Closed,
}

/// <summary>What a connection needs from the application.</summary>
public sealed record McpConnectionOptions
{
    public required McpApp App { get; init; }
    /// <summary>Working directory of the session: the workspace root, and what a server's <c>cwd</c> is relative to.</summary>
    public required string Cwd { get; init; }
    public required McpCredentialStore Credentials { get; init; }
    /// <summary>Current token of a model provider, for servers with <c>auth.provider</c>.</summary>
    public Func<string, CancellationToken, Task<string?>>? ProviderToken { get; init; }
    public McpServerLog? Log { get; init; }
    /// <summary>Creates transports in place of stdio and HTTP, for tests.</summary>
    public Func<McpServerEntry, IClientTransport>? CreateTransport { get; init; }
}

/// <summary>
/// One configured server. It connects on first use and reconnects when a call finds the connection gone. Members are
/// safe to use from several threads.
/// </summary>
public sealed partial class McpServerConnection(McpServerEntry entry, McpConnectionOptions options) : IAsyncDisposable
{
    private const int StderrTailChars = 2_000;
    private static readonly TimeSpan[] ConnectRetryDelays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1)];
    private static readonly TimeSpan[] ListenRetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];
    /// <summary>Bounds the second start of a server that rejected <c>initialize</c>, which must not hold up the error.</summary>
    private static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(10);

    private readonly Lock gate = new();
    private readonly CancellationTokenSource shutdown = new();
    private Session? session;
    private Task<Session>? opening;
    private McpChallenge? challenge;

    public McpServerEntry Entry => entry;
    public string Name => entry.Name;
    public McpServerState State { get; private set; } = McpServerState.Connecting;
    public string? Error { get; private set; }
    public IReadOnlyList<Tool> Tools { get; private set; } = [];
    /// <summary>Whether the server offers resources. They are listed on demand, since listing can take long.</summary>
    public bool HasResources { get; private set; }
    public string? Instructions { get; private set; }
    /// <summary>The server's URL when it authenticates with OAuth.</summary>
    public Uri? OAuthUrl => entry.Config is McpHttpServerConfig { UsesOAuth: true } http ? http.Url : null;

    /// <summary>The state, error or tools changed.</summary>
    public event Action<McpServerConnection>? Changed;
    /// <summary>The server's tools were listed, on connecting and when the server announces a change.</summary>
    public event Action<McpServerConnection>? ToolsListed;

    /// <summary>Connect unless connected. Concurrent callers share one attempt.</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default) => await OpenAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Drop the connection and connect again, for example with new credentials.</summary>
    public async Task ReconnectAsync(CancellationToken cancellationToken = default)
    {
        await DropAsync().ConfigureAwait(false);
        await ConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <param name="onProgress">Receives the server's progress, which also restarts the request timeout.</param>
    public Task<CallToolResult> CallToolAsync(string tool, JsonObject arguments, Action<ProgressNotificationValue>? onProgress = null, CancellationToken cancellationToken = default) =>
        RequestAsync((client, restartTimeout, token) => client.CallToolAsync(
            tool,
            arguments.ToDictionary(item => item.Key, item => (object?)JsonSerializer.SerializeToElement(item.Value)),
            new ProgressHandler(value =>
            {
                restartTimeout();
                onProgress?.Invoke(value);
            }),
            new RequestOptions { Meta = LogLevelMeta(client) },
            token), readOnly: false, cancellationToken);

    public Task<ReadResourceResult> ReadResourceAsync(string uri, CancellationToken cancellationToken = default) =>
        RequestAsync((client, _, token) => client.ReadResourceAsync(new ReadResourceRequestParams { Uri = uri }, token), readOnly: true, cancellationToken);

    public Task<ListResourcesResult> ListResourcesAsync(string? cursor, CancellationToken cancellationToken = default) =>
        RequestAsync((client, _, token) => client.ListResourcesAsync(new ListResourcesRequestParams { Cursor = cursor }, token), readOnly: true, cancellationToken);

    /// <summary>Servers that do not implement templates have none.</summary>
    public Task<ListResourceTemplatesResult> ListResourceTemplatesAsync(string? cursor, CancellationToken cancellationToken = default) =>
        RequestAsync(async (client, _, token) =>
        {
            try
            {
                return await client.ListResourceTemplatesAsync(new ListResourceTemplatesRequestParams { Cursor = cursor }, token).ConfigureAwait(false);
            }
            catch (McpProtocolException error) when (error.ErrorCode == McpErrorCode.MethodNotFound)
            {
                return new ListResourceTemplatesResult();
            }
        }, readOnly: true, cancellationToken);

    /// <summary>Sign in through the browser and store the credentials. The caller reconnects afterwards.</summary>
    public async Task SignInAsync(McpSignInPrompt prompt, CancellationToken cancellationToken = default)
    {
        if (entry.Config is not McpHttpServerConfig { UsesOAuth: true } http) throw new InvalidOperationException($"MCP server \"{Name}\" does not use OAuth");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
        var secret = await ClientSecretAsync(http, cancel.Token).ConfigureAwait(false);
        var previous = await options.Credentials.GetAsync(Name, http.Url, cancel.Token).ConfigureAwait(false);
        using var callback = LoopbackCallback.Listen(http.OAuth, previous?.RedirectUri);
        var cache = new TokenCache(options.Credentials, Name, http.Url, callback.RedirectUri) { PreviousScope = challenge?.Scope is null ? null : previous?.Scope };
        var transport = await CreateHttpTransportAsync(http, McpOAuth.ForSignIn(options.App, http, secret, cache, challenge, callback, prompt), interactive: true, cancel.Token).ConfigureAwait(false);
        await using (transport.ConfigureAwait(false))
        {
            try
            {
                // The SDK signs in when the server rejects the first request; the connection itself is not kept.
                var client = await McpClient.CreateAsync(new InitializeFirst(transport), ClientOptions(null, Timeout.InfiniteTimeSpan), cancellationToken: cancel.Token).ConfigureAwait(false);
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch when (cache.Stored)
            {
                // Signed in; reconnecting reports what else is wrong.
            }
        }
        if (!cache.Stored) throw new InvalidOperationException("the server did not ask for authorization");
        challenge = null;
    }

    /// <summary>Delete the stored credentials and disconnect. Returns whether there were any.</summary>
    public async Task<bool> SignOutAsync(CancellationToken cancellationToken = default)
    {
        if (OAuthUrl is not { } url) return false;
        var removed = await options.Credentials.RemoveAsync(Name, url, cancellationToken).ConfigureAwait(false);
        await DropAsync().ConfigureAwait(false);
        if (!shutdown.IsCancellationRequested) SetState(McpServerState.NeedsAuth);
        return removed;
    }

    /// <summary>Close the connection for good. Completes once the server's process or session ended.</summary>
    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync().ConfigureAwait(false);
        await DropAsync().ConfigureAwait(false);
        SetState(McpServerState.Closed);
    }

    private async Task<Session> OpenAsync(CancellationToken cancellationToken)
    {
        Task<Session> task;
        lock (gate)
        {
            if (shutdown.IsCancellationRequested) throw new InvalidOperationException($"MCP server \"{Name}\" is shut down");
            if (session is { IsOpen: true } current) return current;
            // Runs on the pool, so that it never completes, or calls back, while the lock is held.
            task = opening ??= Task.Run(ConnectWithRetriesAsync);
        }
        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task DropAsync()
    {
        Task<Session>? pending;
        Session? current;
        lock (gate) (pending, current, session) = (opening, session, null);
        if (pending is not null)
        {
            await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (gate) (current, session) = (session ?? current, null);
        }
        if (current is not null) await current.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<Session> ConnectWithRetriesAsync()
    {
        SetState(McpServerState.Connecting);
        var stateless = entry.Config.StatelessOnly;
        var http = entry.Config is McpHttpServerConfig;
        Exception? rejected = null;
        var attempt = 0;
        while (true)
        {
            var stderr = new StderrTail();
            try
            {
                var opened = await ConnectOnceAsync(stateless, rejected is null ? entry.Config.Timeout : RestartTimeout, stderr).ConfigureAwait(false);
                lock (gate)
                {
                    shutdown.Token.ThrowIfCancellationRequested();
                    session = opened;
                    opening = null;
                }
                challenge = null;
                Publish(opened, McpServerState.Connected);
                _ = WatchCloseAsync(opened);
                if (opened.Client.NegotiatedProtocolVersion == McpServerConfig.StatelessProtocol && opened.Client.ServerCapabilities.Tools?.ListChanged == true)
                    _ = WatchToolsAsync(opened);
                return opened;
            }
            catch (Exception error)
            {
                // A server that only speaks the stateless revision rejects `initialize`, and may exit after that.
                if (!stateless && rejected is null && !shutdown.IsCancellationRequested && RejectsInitialize(error))
                {
                    (rejected, stateless) = (error, true);
                    continue;
                }
                if (http && rejected is null && attempt < ConnectRetryDelays.Length && IsTransient(error) && !shutdown.IsCancellationRequested)
                {
                    await Task.Delay(ConnectRetryDelays[attempt++], shutdown.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (!shutdown.IsCancellationRequested) continue;
                }
                lock (gate) opening = null;
                throw ConnectFailed(rejected ?? error, NeedsSignIn(error), stderr.ToString());
            }
        }
    }

    private Exception ConnectFailed(Exception error, bool needsSignIn, string stderr)
    {
        if (shutdown.IsCancellationRequested)
        {
            SetState(McpServerState.Closed);
            return new OperationCanceledException($"MCP server \"{Name}\" was shut down while connecting");
        }
        if (needsSignIn)
        {
            SetState(McpServerState.NeedsAuth);
            return SignInRequired();
        }
        var message = Describe(error);
        SetState(McpServerState.Failed, stderr == "" ? message : $"{message}\n{stderr}");
        return new McpException($"MCP server \"{Name}\" failed to connect: {Error}", error);
    }

    private async Task<Session> ConnectOnceAsync(bool stateless, TimeSpan timeout, StderrTail stderr)
    {
        var token = shutdown.Token;
        var transport = await CreateTransportAsync(stderr, token).ConfigureAwait(false);
        McpClient? client = null;
        var initializeFirst = stateless ? null : new InitializeFirst(transport);
        try
        {
            client = await McpClient.CreateAsync(
                initializeFirst ?? transport,
                ClientOptions(stateless ? McpServerConfig.StatelessProtocol : null, timeout),
                cancellationToken: token).ConfigureAwait(false);
            var opened = new Session(client, transport, stderr);
            // Servers without the tools capability, with prompts or resources only, do not answer tools/list.
            if (client.ServerCapabilities.Tools is not null) opened.Tools = await ListToolsAsync(opened).ConfigureAwait(false);
            client.RegisterNotificationHandler(NotificationMethods.ToolListChangedNotification, (_, _) =>
            {
                _ = RefreshToolsAsync(opened);
                return ValueTask.CompletedTask;
            });
            return opened;
        }
        catch (Exception error)
        {
            var connected = client is not null;
            if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
            if (transport is IAsyncDisposable disposable) await disposable.DisposeAsync().ConfigureAwait(false);
            // When the server exits right after rejecting `initialize`, the SDK reports only the exit.
            if (!connected && initializeFirst?.Rejection is { } rejection && error is not McpProtocolException)
                throw new McpProtocolException(rejection.Error.Message, error, (McpErrorCode)rejection.Error.Code);
            throw;
        }
    }

    private McpClientOptions ClientOptions(string? protocol, TimeSpan timeout) => new()
    {
        ClientInfo = new Implementation { Name = options.App.Name, Version = options.App.Version },
        ProtocolVersion = protocol,
        InitializationTimeout = timeout,
        Capabilities = new ClientCapabilities { Roots = new RootsCapability() },
        Handlers = new McpClientHandlers
        {
            RootsHandler = (_, _) => ValueTask.FromResult(new ListRootsResult
            {
                Roots = [new Root { Uri = new Uri(options.Cwd).AbsoluteUri, Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(options.Cwd)) }],
            }),
            NotificationHandlers =
            [
                new(NotificationMethods.LoggingMessageNotification, (message, _) =>
                {
                    options.Log?.Write(Name, message.Params);
                    return ValueTask.CompletedTask;
                }),
            ],
        },
    };

    private async Task<IClientTransport> CreateTransportAsync(StderrTail stderr, CancellationToken cancellationToken)
    {
        if (options.CreateTransport is { } create) return create(entry);
        if (entry.Config is McpHttpServerConfig http)
        {
            var oauth = http.UsesOAuth ? McpOAuth.ForConnection(options.App, Name, http, await ClientSecretAsync(http, cancellationToken).ConfigureAwait(false), options.Credentials) : null;
            return await CreateHttpTransportAsync(http, oauth, interactive: false, cancellationToken).ConfigureAwait(false);
        }
        var stdio = (McpStdioServerConfig)entry.Config;
        var env = new Dictionary<string, string?>();
        foreach (var (name, value) in stdio.Env) env[name] = await ConfigValue.ResolveAsync(value, $"MCP server \"{Name}\" env \"{name}\"", cancellationToken).ConfigureAwait(false);
        var cwd = Path.GetFullPath(ExpandHome(stdio.Cwd ?? "."), options.Cwd);
        if (!Directory.Exists(cwd)) throw new McpConfigException($"cwd {cwd} does not exist");
        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = Name,
            Command = ExpandHome(stdio.Command),
            Arguments = [.. stdio.Args.Select(ExpandHome)],
            WorkingDirectory = cwd,
            EnvironmentVariables = env,
            StandardErrorLines = stderr.Add,
            // Some servers keep running after their input ends, and would hold up the exit of the harness for longer.
            ShutdownTimeout = TimeSpan.FromSeconds(2),
        });
    }

    private async Task<HttpClientTransport> CreateHttpTransportAsync(McpHttpServerConfig http, ModelContextProtocol.Authentication.ClientOAuthOptions? oauth, bool interactive, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>();
        foreach (var (name, value) in http.Headers) headers[name] = await ConfigValue.ResolveAsync(value, $"MCP server \"{Name}\" header \"{name}\"", cancellationToken).ConfigureAwait(false);
        var handler = new McpHttpHandler
        {
            Server = Name,
            Config = http,
            Credentials = options.Credentials,
            ProviderToken = options.ProviderToken,
            Interactive = interactive,
            KnownChallenge = challenge,
            OnChallenge = received => challenge = received,
            InnerHandler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) },
        };
        return new HttpClientTransport(new HttpClientTransportOptions
        {
            Name = Name,
            Endpoint = http.Url,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = headers,
            OAuth = oauth,
        }, new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, ownsHttpClient: true);
    }

    private async Task<string?> ClientSecretAsync(McpHttpServerConfig http, CancellationToken cancellationToken) => http.OAuth?.ClientSecret is { } secret
        ? await ConfigValue.ResolveAsync(secret, $"MCP server \"{Name}\" oauth.clientSecret", cancellationToken).ConfigureAwait(false)
        : null;

    /// <summary>
    /// Run a request with the server's timeout, connecting when needed. A request the server refused because it no longer
    /// knows the session did not run, so it is repeated once on a new one. <paramref name="readOnly"/> requests are also
    /// repeated once after a transient HTTP error; tool calls are not, since they may have run.
    /// </summary>
    private async Task<T> RequestAsync<T>(Func<McpClient, Action, CancellationToken, ValueTask<T>> run, bool readOnly, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var current = await OpenAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await WithTimeoutAsync(current, run, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is not (McpProtocolException or TimeoutException))
            {
                if (NeedsSignIn(error))
                {
                    await RemoveAsync(current).ConfigureAwait(false);
                    SetState(McpServerState.NeedsAuth);
                    throw SignInRequired();
                }
                if (attempt == 1 && current.Client.SessionId is not null && StatusOf(error) == HttpStatusCode.NotFound)
                {
                    await RemoveAsync(current).ConfigureAwait(false);
                    continue;
                }
                if (attempt == 1 && readOnly && IsTransient(error))
                {
                    await Task.Delay(ConnectRetryDelays[0], cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (error is McpException) throw;
                throw new McpException($"MCP server \"{Name}\": {Describe(error)}", error);
            }
        }
    }

    private async Task<T> WithTimeoutAsync<T>(Session current, Func<McpClient, Action, CancellationToken, ValueTask<T>> run, CancellationToken cancellationToken)
    {
        using var expired = new CancellationTokenSource(entry.Config.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(expired.Token, cancellationToken, current.Closed);
        try
        {
            // The progress handler may still run after the request ended.
            return await run(current.Client, () => { try { expired.CancelAfter(entry.Config.Timeout); } catch (ObjectDisposedException) { } }, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (expired.IsCancellationRequested) throw new TimeoutException($"MCP server \"{Name}\" did not answer within {entry.Config.Timeout.TotalSeconds} seconds");
            throw new IOException("the connection closed before the server answered");
        }
    }

    private async Task RemoveAsync(Session closed)
    {
        lock (gate)
        {
            if (session == closed) session = null;
        }
        await closed.DisposeAsync().ConfigureAwait(false);
    }

    private async Task WatchCloseAsync(Session opened)
    {
        await opened.Client.Completion.ConfigureAwait(false);
        opened.MarkClosed();
        lock (gate)
        {
            // Dropped on purpose or replaced already.
            if (session != opened) return;
            session = null;
        }
        await opened.DisposeAsync().ConfigureAwait(false);
        lock (gate)
        {
            if (session is not null || opening is not null || shutdown.IsCancellationRequested) return;
        }
        var stderr = opened.Stderr.ToString();
        SetState(McpServerState.Disconnected, stderr == "" ? "Connection closed" : $"Connection closed\n{stderr}");
    }

    private async Task<IReadOnlyList<Tool>> ListToolsAsync(Session current) => await WithTimeoutAsync(current, async (client, _, token) =>
    {
        var tools = await client.ListToolsAsync(new RequestOptions { Meta = LogLevelMeta(client) }, token).ConfigureAwait(false);
        return (IReadOnlyList<Tool>)[.. tools.Select(tool => tool.ProtocolTool)];
    }, shutdown.Token).ConfigureAwait(false);

    private async Task RefreshToolsAsync(Session current)
    {
        // One listing at a time, so that an older answer never replaces a newer one.
        await current.Listing.WaitAsync().ConfigureAwait(false);
        try
        {
            current.Tools = await ListToolsAsync(current).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (IsCurrent(current)) SetState(McpServerState.Connected, $"Failed to refresh tools: {Describe(error)}");
            return;
        }
        finally
        {
            current.Listing.Release();
        }
        if (IsCurrent(current)) Publish(current, McpServerState.Connected);
    }

    /// <summary>
    /// Stateless servers announce tool changes only on a <c>subscriptions/listen</c> request that stays open. Reopen it
    /// when it ends, and list the tools again, since changes in between were missed.
    /// </summary>
    private async Task WatchToolsAsync(Session current)
    {
        var ends = 0;
        for (var opened = 0; IsCurrent(current); opened++)
        {
            var started = Environment.TickCount64;
            try
            {
                if (opened > 0) _ = RefreshToolsAsync(current);
                await current.Client.SendRequestAsync(new JsonRpcRequest
                {
                    Method = RequestMethods.SubscriptionsListen,
                    Params = new JsonObject { ["notifications"] = new JsonObject { ["toolsListChanged"] = true } },
                }, current.Closed).ConfigureAwait(false);
            }
            catch (McpProtocolException error) when (error.ErrorCode is McpErrorCode.MethodNotFound or McpErrorCode.InvalidParams)
            {
                return;
            }
            catch (Exception)
            {
                // Reopened below, like a stream that ended.
            }
            ends = Environment.TickCount64 - started > ListenRetryDelays[^1].TotalMilliseconds ? 1 : ends + 1;
            if (ends > ListenRetryDelays.Length) return;
            await Task.Delay(ListenRetryDelays[ends - 1], current.Closed).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private bool IsCurrent(Session candidate)
    {
        lock (gate) return session == candidate && candidate.IsOpen && !shutdown.IsCancellationRequested;
    }

    private void Publish(Session current, McpServerState state)
    {
        Tools = current.Tools;
        HasResources = current.Client.ServerCapabilities.Resources is not null;
        Instructions = current.Client.ServerInstructions?.Trim() is { Length: > 0 } text ? text : null;
        (State, Error) = (state, null);
        ToolsListed?.Invoke(this);
        Changed?.Invoke(this);
    }

    private void SetState(McpServerState state, string? error = null)
    {
        (State, Error) = (state, error);
        Changed?.Invoke(this);
    }

    private McpSignInRequiredException SignInRequired() => new(entry.Config is McpHttpServerConfig { AuthProvider: { } provider }
        ? $"MCP server \"{Name}\" requires sign-in. Run /login {provider} to sign in."
        : $"MCP server \"{Name}\" requires sign-in. Run /mcp to sign in.");

    /// <summary>OAuth servers that reject a request even after a refresh need the user.</summary>
    private bool NeedsSignIn(Exception error) => Chain(error).Any(inner => inner is McpSignInRequiredException)
        || (OAuthUrl is not null && StatusOf(error) == HttpStatusCode.Unauthorized);

    private static bool RejectsInitialize(Exception error) => error is McpProtocolException
        || (error is not McpSignInRequiredException && StatusOf(error) is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.NotImplemented);

    /// <summary>Network failures and overloaded or restarting servers, which are worth another attempt.</summary>
    private static bool IsTransient(Exception error) => Chain(error).OfType<HttpRequestException>().FirstOrDefault() is { } http
        && (http.StatusCode is null || (int)http.StatusCode is 408 or 429 or (>= 500 and not 501));

    private static HttpStatusCode? StatusOf(Exception error) => Chain(error).Select(inner => inner switch
    {
        HttpRequestException http => http.StatusCode,
        ClientTransportClosedException { Details: HttpClientCompletionDetails details } => details.HttpStatusCode,
        _ => null,
    }).FirstOrDefault(status => status is not null);

    private static IEnumerable<Exception> Chain(Exception? error)
    {
        for (; error is not null; error = error.InnerException) yield return error;
    }

    /// <summary>The SDK wraps the reason a program did not start.</summary>
    private static string Describe(Exception error) => error switch
    {
        IOException { InnerException: System.ComponentModel.Win32Exception inner } => inner.Message,
        // The SDK reports the end of a server in three ways, depending on whether it sees the end of the input, of the output or of the process first.
        ClientTransportClosedException { Details: StdioClientCompletionDetails { ExitCode: { } code } } => $"the server closed the connection (exit code {code})",
        IOException when ProcessExitPattern().Match(error.Message) is { Success: true } exit =>
            "the server closed the connection" + (exit.Groups[1].Success ? $" (exit code {exit.Groups[1].Value})" : ""),
        ClientTransportClosedException { Details: StdioClientCompletionDetails } or IOException { Message: "Failed to send message.", InnerException: IOException } => "the server closed the connection",
        _ => error.Message,
    };

    [GeneratedRegex(@"^MCP server process exited unexpectedly(?: \(exit code: (\d+)\))?")]
    private static partial Regex ProcessExitPattern();

    private static JsonObject? LogLevelMeta(McpClient client) => client.NegotiatedProtocolVersion == McpServerConfig.StatelessProtocol
        ? new JsonObject { [MetaKeys.LogLevel] = "info" }
        : null;

    private static string ExpandHome(string value) =>
        value == "~" || value.StartsWith("~/", StringComparison.Ordinal) || (OperatingSystem.IsWindows() && value.StartsWith("~\\", StringComparison.Ordinal))
            ? Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), value[1..])
            : value;

    /// <summary>An open connection to the server.</summary>
    private sealed class Session(McpClient client, IClientTransport transport, StderrTail stderr) : IAsyncDisposable
    {
        private readonly CancellationTokenSource closed = new();
        private readonly Lazy<Task> disposal = new(async () =>
        {
            await client.DisposeAsync().ConfigureAwait(false);
            if (transport is IAsyncDisposable disposable) await disposable.DisposeAsync().ConfigureAwait(false);
        });

        public McpClient Client => client;
        public StderrTail Stderr => stderr;
        public IReadOnlyList<Tool> Tools { get; set; } = [];
        public SemaphoreSlim Listing { get; } = new(1, 1);
        /// <summary>Cancelled once the connection is gone.</summary>
        public CancellationToken Closed => closed.Token;
        public bool IsOpen => !closed.IsCancellationRequested && !client.Completion.IsCompleted;

        public void MarkClosed() => closed.Cancel();

        public async ValueTask DisposeAsync()
        {
            MarkClosed();
            await disposal.Value.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>The last lines a server wrote to stderr.</summary>
    private sealed class StderrTail
    {
        private readonly StringBuilder text = new();

        public void Add(string line)
        {
            lock (text)
            {
                text.Append(line).Append('\n');
                if (text.Length > StderrTailChars) text.Remove(0, text.Length - StderrTailChars);
            }
        }

        public override string ToString()
        {
            lock (text) return text.ToString().Trim();
        }
    }

    /// <summary><see cref="Progress{T}"/> would deliver on the pool, out of order.</summary>
    private sealed class ProgressHandler(Action<ProgressNotificationValue> report) : IProgress<ProgressNotificationValue>
    {
        public void Report(ProgressNotificationValue value) => report(value);
    }

    /// <summary>
    /// Makes the SDK start with <c>initialize</c>. By default it first asks for the stateless revision with
    /// <c>server/discover</c>, which some older servers never answer, or break on.
    /// </summary>
    private sealed class InitializeFirst(IClientTransport inner) : IClientTransport
    {
        public string Name => inner.Name;

        /// <summary>The server's error answer to <c>initialize</c>.</summary>
        public JsonRpcError? Rejection { get; private set; }

        public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) =>
            new Transport(await inner.ConnectAsync(cancellationToken).ConfigureAwait(false), error => Rejection ??= error);

        /// <summary>Watches for error messages as they are read.</summary>
        private sealed class Reader(ChannelReader<JsonRpcMessage> inner, Action<JsonRpcError> onError) : ChannelReader<JsonRpcMessage>
        {
            public override Task Completion => inner.Completion;
            public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) => inner.WaitToReadAsync(cancellationToken);

            public override bool TryRead([MaybeNullWhen(false)] out JsonRpcMessage item)
            {
                if (!inner.TryRead(out item)) return false;
                if (item is JsonRpcError error) onError(error);
                return true;
            }
        }

        private sealed class Transport(ITransport inner, Action<JsonRpcError> onError) : ITransport
        {
            public string? SessionId => inner.SessionId;
            public ChannelReader<JsonRpcMessage> MessageReader { get; } = new Reader(inner.MessageReader, onError);

            public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default) => message is JsonRpcRequest { Method: RequestMethods.ServerDiscover }
                ? throw new McpProtocolException("Not asked", McpErrorCode.MethodNotFound)
                : inner.SendMessageAsync(message, cancellationToken);

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
