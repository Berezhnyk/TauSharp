using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TauSharp.CodingAgent;
using TauSharp.Mcp;

namespace TauSharp.Desktop.Hosting;

/// <summary>The servers of one <c>mcp.json</c>.</summary>
/// <param name="Folder">Null for the user's own file, which counts in every folder.</param>
/// <param name="Trusted">Servers are programs, so those of a folder run only once the user trusts it.</param>
public sealed record McpFile(string? Folder, string Path, bool Trusted, IReadOnlyList<McpServerEntry> Servers, IReadOnlyList<string> Errors);

/// <summary>What a server answered when it was tried.</summary>
/// <param name="SignedIn">A sign-in is saved, which can be deleted.</param>
public sealed record McpCheck(McpServerState State, IReadOnlyList<McpToolInfo> Tools, string? Error = null, bool SignedIn = false);

public sealed record McpToolInfo(string Name, string? Description);

/// <summary>
/// Reads and changes the <c>mcp.json</c> files and tries their servers, without a session. Sessions have their own connections and
/// take over a change when they reload. The methods read files and start programs, so call them off the UI thread.
/// </summary>
public sealed class McpServers(string agentDir, Func<string, CancellationToken, Task<string?>> providerToken, Func<bool> trustsAll) : IAsyncDisposable
{
    private readonly McpApp _app = new(agentDir);
    private readonly McpCredentialStore _credentials = new(new McpApp(agentDir).CredentialsPath);
    private readonly McpServerLog _log = new(new McpApp(agentDir).LogPath);
    private readonly CancellationTokenSource _closing = new();
    private readonly ConcurrentDictionary<Task, byte> _running = new();

    public string UserFile => _app.GlobalConfigPath;

    public McpFile Load(string? folder)
    {
        if (folder is null)
        {
            var own = McpConfigFile.Load(_app, agentDir, projectTrusted: false);
            return new(null, UserFile, true, own.Servers, own.Errors);
        }
        var path = _app.ProjectConfigPath(folder);
        var trusted = !TrustStore.IsNeeded(folder) || (new TrustStore(agentDir).Get(folder) ?? trustsAll());
        // Reading the file is harmless. Its servers only start with trust.
        var loaded = McpConfigFile.Load(_app, folder, projectTrusted: true);
        return new(folder, path, trusted, [.. loaded.Servers.Where(s => s.Scope == McpScope.Project || s.Override is not null)], [.. loaded.Errors.Where(e => e.StartsWith(path, StringComparison.Ordinal))]);
    }

    /// <summary>Whether a folder has a file of its own.</summary>
    public bool HasFile(string folder) => File.Exists(_app.ProjectConfigPath(folder));

    /// <summary>Connects once to see whether the server works and what it offers.</summary>
    public Task<McpCheck> CheckAsync(McpServerEntry server, string cwd, CancellationToken ct) => Track(async token =>
    {
        await using var connection = Connect(server, cwd);
        await connection.ConnectAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        token.ThrowIfCancellationRequested();
        return await ResultAsync(connection, token);
    }, ct);

    /// <summary>Signs in through the browser and connects again. Throws when it does not succeed.</summary>
    public Task<McpCheck> SignInAsync(McpServerEntry server, string cwd, Action<Uri> openPage, CancellationToken ct) => Track(async token =>
    {
        await using var connection = Connect(server, cwd);
        // Connecting first tells for what a sign-in is needed.
        await connection.ConnectAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        token.ThrowIfCancellationRequested();
        if (connection.State == McpServerState.NeedsAuth)
        {
            await connection.SignInAsync(new() { ShowAuthorizationUrl = openPage }, token);
            await connection.ReconnectAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            token.ThrowIfCancellationRequested();
        }
        return await ResultAsync(connection, token);
    }, ct);

    public async Task SignOutAsync(McpServerEntry server)
    {
        if (server.Config is McpHttpServerConfig http) await _credentials.RemoveAsync(server.Name, http.Url);
    }

    /// <summary>Changes settings of a server in the file that has them.</summary>
    public void Update(McpServerEntry server, McpServerPatch patch) => McpConfigFile.Update(server.Override ?? server.Source, server.Name, patch, asOverride: server.Override is not null);

    public void Remove(McpServerEntry server) => McpConfigFile.Remove(server.Override ?? server.Source, server.Name);

    /// <summary>Adds servers to a file, or none of them when one is invalid or its name is taken.</summary>
    public void Add(string? folder, IReadOnlyList<KeyValuePair<string, JsonObject>> servers)
    {
        var path = folder is null ? UserFile : _app.ProjectConfigPath(folder);
        var valid = servers.Select(s => (s.Key, Config: Validate(folder, s.Key, s.Value, null))).ToList();
        for (var i = 0; i < valid.Count; i++)
            if (valid.Take(i).Any(v => McpNaming.Namespace(v.Key) == McpNaming.Namespace(valid[i].Key))) throw new McpConfigException($"The name \"{valid[i].Key}\" is there twice.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        foreach (var (name, config) in valid) McpConfigFile.Add(path, name, config);
    }

    public void Replace(McpServerEntry server, string? folder, string name, JsonObject entry) => McpConfigFile.Replace(server.Source, server.Name, name, Validate(folder, name, entry, server.Name));

    private McpServerConfig Validate(string? folder, string name, JsonObject entry, string? before)
    {
        var config = McpServerConfig.Parse(name, entry, _app.ClientMetadataDocument is not null);
        if (folder is not null && config is McpHttpServerConfig { AuthProvider: not null }) throw new McpConfigException("The sign-in of a model provider can only be used by servers for all folders.");
        var there = McpConfigFile.Load(_app, folder ?? agentDir, folder is not null).Servers.Where(s => s.Name != before);
        foreach (var other in there.Where(s => McpNaming.Namespace(s.Name) == McpNaming.Namespace(name)))
        {
            // A folder may replace a server of the user under the same name.
            if (other.Name == name && folder is not null && other is { Scope: McpScope.Global, Override: null }) continue;
            throw new McpConfigException(other.Name == name ? $"There is already a server with the name \"{name}\"." : $"\"{name}\" is too similar to the name of the server \"{other.Name}\".");
        }
        return config;
    }

    private McpServerConnection Connect(McpServerEntry server, string cwd) => new(server, new() { App = _app, Cwd = cwd, Credentials = _credentials, ProviderToken = providerToken, Log = _log });

    private async Task<McpCheck> ResultAsync(McpServerConnection connection, CancellationToken ct) => new(connection.State,
        [.. connection.Tools.Select(t => new McpToolInfo(t.Name, t.Description))], connection.State == McpServerState.Connected ? null : connection.Error,
        connection.OAuthUrl is { } url && await _credentials.GetAsync(connection.Name, url, ct) is not null);

    /// <summary>Remembers what runs, so that no server is left behind when the app closes.</summary>
    private async Task<McpCheck> Track(Func<CancellationToken, Task<McpCheck>> run, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        var task = Task.Run(() => run(stop.Token), CancellationToken.None);
        _running[task] = 0;
        try { return await task; }
        finally { _running.TryRemove(task, out _); }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        await Task.WhenAll(_running.Keys).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}

/// <summary>Reads what people type or paste when they add a server.</summary>
public static class McpInput
{
    /// <summary>Splits a command line. Double or single quotes hold a part with spaces together, and a doubled quote inside is a quote itself.</summary>
    public static IReadOnlyList<string> Split(string line)
    {
        var parts = new List<string>();
        var part = new StringBuilder();
        var (open, any) = ('\0', false);
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (open != '\0')
            {
                if (c != open) part.Append(c);
                else if (i + 1 < line.Length && line[i + 1] == open) { part.Append(c); i++; }
                else open = '\0';
            }
            else if (c is '"' or '\'') (open, any) = (c, true);
            else if (!char.IsWhiteSpace(c)) { part.Append(c); any = true; }
            else if (any) { parts.Add(part.ToString()); part.Clear(); any = false; }
        }
        if (open != '\0') throw new McpConfigException("A quote in the command is not closed.");
        if (any) parts.Add(part.ToString());
        return parts;
    }

    /// <summary>The reverse of <see cref="Split"/>.</summary>
    public static string Join(IEnumerable<string> parts) =>
        string.Join(' ', parts.Select(p => p.Length > 0 && !p.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'') ? p : $"\"{p.Replace("\"", "\"\"")}\""));

    /// <summary>One value per line, such as <c>NAME=value</c>.</summary>
    public static JsonObject Pairs(string text, params char[] separators)
    {
        var pairs = new JsonObject();
        foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            var at = line.IndexOfAny(separators);
            if (at <= 0) throw new McpConfigException($"\"{line}\" needs a name, \"{separators[0]}\" and a value.");
            pairs[line[..at].Trim()] = line[(at + 1)..].Trim();
        }
        return pairs;
    }

    /// <summary>
    /// The servers in a piece of configuration as READMEs show it: a whole file, only its servers, or a single one. Comments and
    /// trailing commas are fine, and the outer braces may be missing.
    /// </summary>
    /// <param name="name">For a single server without a name of its own.</param>
    public static IReadOnlyList<KeyValuePair<string, JsonObject>> Servers(string text, string name)
    {
        text = text.Trim().TrimEnd(',');
        var root = Read(text) ?? Read("{" + text + "}") ?? throw new McpConfigException("This is not JSON. Paste the part that has \"mcpServers\", or a single server in braces.");
        if (root["mcp"] is JsonObject inner && !IsServer(inner)) root = inner;
        if ((root["mcpServers"] ?? root["servers"]) is JsonObject listed) root = listed;
        if (IsServer(root)) return name.Length > 0 ? [new(name, root)] : throw new McpConfigException("Give this server a name.");
        var found = root.Where(p => p.Value is JsonObject o && IsServer(o)).Select(p => KeyValuePair.Create(p.Key, (JsonObject)p.Value!)).ToList();
        // One that was left out silently would be missed much later.
        if (root.FirstOrDefault(p => found.All(f => f.Key != p.Key)) is { Key: { } odd }) throw new McpConfigException($"\"{odd}\" has no \"command\" or \"url\".");
        return found.Count > 0 ? found : throw new McpConfigException("There is no server in this text.");

        static bool IsServer(JsonObject o) => o["command"] is JsonValue || o["url"] is JsonValue;
        static JsonObject? Read(string json)
        {
            try { return JsonNode.Parse(json, documentOptions: new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, AllowDuplicateProperties = false }) as JsonObject; }
            catch (JsonException) { return null; }
        }
    }
}
