using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Mcp;

/// <summary>How a server's tools reach the model.</summary>
public enum McpExposure
{
    /// <summary>Callable from codemode scripts, not declared to the model.</summary>
    Codemode,
    /// <summary>Not declared until tool search loads them.</summary>
    Deferred,
    /// <summary>Declared to the model like built-in tools.</summary>
    Direct,
    /// <summary>Registered but unreachable.</summary>
    Hidden,
}

public static class McpExposures
{
    public const string Names = "\"codemode\", \"deferred\", \"direct\", \"hidden\"";

    public static string ToName(this McpExposure exposure) => exposure.ToString().ToLowerInvariant();

    public static bool TryParse(string? name, out McpExposure exposure)
    {
        McpExposure? parsed = name switch
        {
            "codemode" or "codemode-deferred" => McpExposure.Codemode,
            "deferred" => McpExposure.Deferred,
            "direct" => McpExposure.Direct,
            "hidden" => McpExposure.Hidden,
            _ => null,
        };
        exposure = parsed ?? default;
        return parsed is not null;
    }
}

/// <summary>An entry of <c>mcpServers</c> is invalid; the message says why.</summary>
public sealed class McpConfigException(string message) : Exception(message);

public enum McpClientRegistration { Auto, Dcr, Cimd }

public sealed record McpOAuthConfig
{
    public string? ClientId { get; init; }
    /// <summary>As configured; may name an environment variable or a command.</summary>
    public string? ClientSecret { get; init; }
    public int? CallbackPort { get; init; }
    public string? CallbackUrl { get; init; }
    public string? Scope { get; init; }
    public string? ClientName { get; init; }
    public McpClientRegistration ClientRegistration { get; init; }
    public Uri? AuthServerMetadataUrl { get; init; }
}

/// <summary>One validated <c>mcpServers</c> entry: a <see cref="McpStdioServerConfig"/> or a <see cref="McpHttpServerConfig"/>.</summary>
public abstract partial record McpServerConfig
{
    /// <summary>The only protocol revision that can be configured: the stateless one.</summary>
    public const string StatelessProtocol = "2026-07-28";
    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    /// <summary>The entry as written, including fields TauSharp does not know.</summary>
    public required JsonObject Raw { get; init; }
    public bool Enabled { get; init; } = true;
    public string? Description { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Speak only the stateless protocol revision, also to servers that support both.</summary>
    public bool StatelessOnly { get; init; }
    public McpExposure Exposure { get; init; }
    /// <summary>Exposure of single tools by name or <c>*</c> pattern, in the order written.</summary>
    public IReadOnlyList<KeyValuePair<string, McpExposure>> ToolExposure { get; init; } = [];

    /// <summary>The command line or URL, for display.</summary>
    public abstract string Transport { get; }

    /// <summary>Exposures the server's tools can have, known before it connects.</summary>
    public IReadOnlySet<McpExposure> PossibleExposures => ToolExposure.Select(entry => entry.Value).Append(Exposure).ToHashSet();

    /// <summary>Exposure of one tool: its exact entry, else the first matching pattern, else the server's exposure.</summary>
    public McpExposure ExposureOf(string tool)
    {
        foreach (var (name, exposure) in ToolExposure)
            if (name == tool) return exposure;
        foreach (var (name, exposure) in ToolExposure)
            if (name.Contains('*') && McpNaming.MatchesPattern(name, tool)) return exposure;
        return Exposure;
    }

    /// <summary>Whether an entry overrides a server defined elsewhere: it has no <c>command</c>, <c>url</c> or <c>type</c>.</summary>
    public static bool IsOverride(JsonObject entry) => entry["command"] is null && entry["url"] is null && entry["type"] is null;

    /// <summary>Validate one entry. Throws <see cref="McpConfigException"/>.</summary>
    /// <param name="allowMetadataDocument">Whether the application has a Client ID Metadata Document, for <c>cimd</c>.</param>
    public static McpServerConfig Parse(string name, JsonNode? node, bool allowMetadataDocument = false)
    {
        if (!ServerName().IsMatch(name)) throw new McpConfigException($"invalid server name \"{name}\" (use letters, digits, \"_\" and \"-\")");
        if (node is not JsonObject entry) throw new McpConfigException($"server \"{name}\" must be an object");
        try
        {
            return ParseEntry(entry, allowMetadataDocument);
        }
        catch (McpConfigException error)
        {
            throw new McpConfigException($"server \"{name}\": {error.Message}");
        }
    }

    private static McpServerConfig ParseEntry(JsonObject entry, bool allowMetadataDocument)
    {
        var type = entry["type"] is null ? null : String(entry, "type");
        if (type == "sse") throw new McpConfigException("legacy SSE transport is not supported; use the streamable HTTP URL");
        McpServerConfig config;
        if (entry["url"] is not null && type is null or "http" or "streamable-http")
        {
            var url = String(entry, "url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new McpConfigException("url must be an http or https URL");
            var headers = StringMap(entry, "headers");
            var provider = ParseAuthProvider(entry["auth"], uri, entry["oauth"] is not null, headers);
            config = new McpHttpServerConfig { Raw = entry, Url = uri, Headers = headers, OAuth = ParseOAuth(entry["oauth"], allowMetadataDocument), AuthProvider = provider };
        }
        else if (entry["command"] is not null && type is null or "stdio")
        {
            var command = String(entry, "command");
            if (string.IsNullOrWhiteSpace(command)) throw new McpConfigException("command must not be empty");
            config = new McpStdioServerConfig
            {
                Raw = entry,
                Command = command,
                Args = entry["args"] switch
                {
                    null => [],
                    JsonArray array when array.All(IsString) => [.. array.Select(item => item!.GetValue<string>())],
                    _ => throw new McpConfigException("args must be an array of strings"),
                },
                Env = StringMap(entry, "env"),
                Cwd = OptionalString(entry, "cwd"),
            };
        }
        else throw new McpConfigException("needs either \"command\" (stdio) or \"url\" (streamable HTTP)");

        var protocol = OptionalString(entry, "protocol");
        if (protocol is not (null or "auto" or StatelessProtocol)) throw new McpConfigException($"protocol must be \"auto\" or \"{StatelessProtocol}\"");
        return config with
        {
            Enabled = entry["enabled"] switch
            {
                null => true,
                JsonValue value when value.TryGetValue<bool>(out var enabled) => enabled,
                _ => throw new McpConfigException("enabled must be a boolean"),
            },
            Description = OptionalString(entry, "description"),
            Timeout = entry["timeout"] is null ? TimeSpan.FromSeconds(60) : ParseTimeout(entry["timeout"]),
            StatelessOnly = protocol == StatelessProtocol,
            Exposure = entry["exposure"] is null ? McpExposure.Codemode : ParseExposure(entry["exposure"], "exposure"),
            ToolExposure = entry["toolExposure"] switch
            {
                null => [],
                JsonObject map => [.. map.Select(item => KeyValuePair.Create(item.Key, ParseExposure(item.Value, $"toolExposure \"{item.Key}\"")))],
                _ => throw new McpConfigException("toolExposure must map tool names to exposures"),
            },
        };
    }

    private static TimeSpan ParseTimeout(JsonNode? node)
    {
        // CancellationTokenSource timers reach about 49 days; longer values are as good as that.
        const double max = 4_000_000;
        return node is JsonValue value && value.GetValueKind() == JsonValueKind.Number
            && double.TryParse(value.ToJsonString(), CultureInfo.InvariantCulture, out var seconds) && seconds > 0
                ? TimeSpan.FromSeconds(Math.Min(seconds, max))
                : throw new McpConfigException("timeout must be a positive number of seconds");
    }

    private static McpExposure ParseExposure(JsonNode? node, string field) =>
        IsString(node) && McpExposures.TryParse(node!.GetValue<string>(), out var exposure)
            ? exposure
            : throw new McpConfigException($"{field} must be one of {McpExposures.Names}");

    private static string? ParseAuthProvider(JsonNode? node, Uri url, bool hasOAuth, IReadOnlyDictionary<string, string> headers)
    {
        if (node is null) return null;
        if (node is not JsonObject auth || !IsString(auth["provider"]) || string.IsNullOrWhiteSpace(auth["provider"]!.GetValue<string>()))
            throw new McpConfigException("auth must be an object with a \"provider\"");
        if (hasOAuth) throw new McpConfigException("auth cannot be combined with oauth");
        if (headers.Keys.Any(IsAuthorization)) throw new McpConfigException("auth cannot be combined with an Authorization header");
        if (!IsHttpsOrLoopback(url)) throw new McpConfigException("auth requires an https URL, or http on localhost, 127.0.0.1, or [::1]");
        return auth["provider"]!.GetValue<string>();
    }

    private static McpOAuthConfig? ParseOAuth(JsonNode? node, bool allowMetadataDocument)
    {
        if (node is null) return null;
        if (node is not JsonObject oauth) throw new McpConfigException("oauth must be an object");
        int? port = null;
        if (oauth["callbackPort"] is { } portNode)
        {
            if (portNode is not JsonValue value || !value.TryGetValue<int>(out var number) || number is < 1 or > 65535)
                throw new McpConfigException("oauth.callbackPort must be a port number");
            port = number;
        }
        var callbackUrl = OptionalString(oauth, "callbackUrl", "oauth.");
        if (callbackUrl is not null)
        {
            if (!Uri.TryCreate(callbackUrl, UriKind.Absolute, out var uri) || uri.Scheme != "http" || !IsLoopback(uri)
                || callbackUrl.Contains('?') || callbackUrl.Contains('#'))
                throw new McpConfigException("oauth.callbackUrl must be an http URI on localhost, 127.0.0.1, or [::1] without query or fragment");
            if (!uri.IsDefaultPort && port is not null && uri.Port != port)
                throw new McpConfigException("oauth.callbackUrl and oauth.callbackPort name different ports");
        }
        var clientId = OptionalString(oauth, "clientId", "oauth.");
        var clientName = OptionalString(oauth, "clientName", "oauth.");
        if (clientName is not null && clientName.Trim() == "") throw new McpConfigException("oauth.clientName must be a non-empty string");
        var registration = OptionalString(oauth, "clientRegistration", "oauth.") switch
        {
            null or "auto" => McpClientRegistration.Auto,
            "dcr" => McpClientRegistration.Dcr,
            "cimd" => McpClientRegistration.Cimd,
            _ => throw new McpConfigException("oauth.clientRegistration must be \"auto\", \"dcr\", or \"cimd\""),
        };
        if (registration == McpClientRegistration.Cimd)
        {
            if (clientId is not null || clientName is not null)
                throw new McpConfigException("oauth.clientRegistration \"cimd\" cannot be combined with oauth.clientId or oauth.clientName");
            if (!allowMetadataDocument)
                throw new McpConfigException("oauth.clientRegistration \"cimd\" is not supported: there is no Client ID Metadata Document");
            if (callbackUrl is not null && !IsMetadataDocumentCallback(new Uri(callbackUrl)))
                throw new McpConfigException("oauth.clientRegistration \"cimd\" requires oauth.callbackUrl on localhost or 127.0.0.1 with path /callback");
        }
        var metadataUrl = OptionalString(oauth, "authServerMetadataUrl", "oauth.");
        Uri? metadata = null;
        if (metadataUrl is not null && (!Uri.TryCreate(metadataUrl, UriKind.Absolute, out metadata) || !IsHttpsOrLoopback(metadata)))
            throw new McpConfigException("oauth.authServerMetadataUrl must be an https URL, or http on localhost, 127.0.0.1, or [::1]");
        return new McpOAuthConfig
        {
            ClientId = clientId,
            ClientSecret = OptionalString(oauth, "clientSecret", "oauth."),
            CallbackPort = port,
            CallbackUrl = callbackUrl,
            Scope = OptionalString(oauth, "scope", "oauth."),
            ClientName = clientName,
            ClientRegistration = registration,
            AuthServerMetadataUrl = metadata,
        };
    }

    /// <summary>Whether a Client ID Metadata Document lists the redirect URI: <c>/callback</c> on localhost or 127.0.0.1, on any port.</summary>
    internal static bool IsMetadataDocumentCallback(Uri callback) => callback.Host is "localhost" or "127.0.0.1" && callback.AbsolutePath == "/callback";

    internal static bool IsAuthorization(string header) => header.Equals("Authorization", StringComparison.OrdinalIgnoreCase);
    private static bool IsLoopback(Uri url) => LoopbackHosts.Contains(url.Host);
    private static bool IsHttpsOrLoopback(Uri url) => url.Scheme == "https" || (url.Scheme == "http" && IsLoopback(url));
    private static bool IsString(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String;

    private static string String(JsonObject entry, string key, string prefix = "") =>
        IsString(entry[key]) ? entry[key]!.GetValue<string>() : throw new McpConfigException($"{prefix}{key} must be a string");

    private static string? OptionalString(JsonObject entry, string key, string prefix = "") =>
        entry[key] is null ? null : String(entry, key, prefix);

    private static IReadOnlyDictionary<string, string> StringMap(JsonObject entry, string key) => entry[key] switch
    {
        null => new Dictionary<string, string>(),
        JsonObject map when map.All(item => IsString(item.Value)) => map.ToDictionary(item => item.Key, item => item.Value!.GetValue<string>()),
        _ => throw new McpConfigException($"{key} must map names to strings"),
    };

    [GeneratedRegex(@"^[A-Za-z0-9_-]+\z")]
    private static partial Regex ServerName();
}

/// <summary>A server started as a local program that speaks MCP over stdin and stdout.</summary>
public sealed record McpStdioServerConfig : McpServerConfig
{
    public required string Command { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
    public string? Cwd { get; init; }
    public override string Transport => string.Join(' ', Args.Prepend(Command));
}

/// <summary>A server reached over streamable HTTP.</summary>
public sealed record McpHttpServerConfig : McpServerConfig
{
    public required Uri Url { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
    public McpOAuthConfig? OAuth { get; init; }
    /// <summary>Model provider whose current credential is sent as the bearer token.</summary>
    public string? AuthProvider { get; init; }
    public bool HasAuthorizationHeader => Headers.Keys.Any(IsAuthorization);
    /// <summary>Servers sign in with OAuth unless the config supplies an Authorization header or a provider.</summary>
    public bool UsesOAuth => AuthProvider is null && !HasAuthorizationHeader;
    public override string Transport => Url.OriginalString;
}
