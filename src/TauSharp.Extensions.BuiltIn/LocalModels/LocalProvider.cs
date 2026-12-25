using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using TauSharp.Ai;

namespace TauSharp.Extensions.BuiltIn.LocalModels;

/// <summary>A server on the user's computer or network that speaks the OpenAI protocol. Subclasses read its own model list.</summary>
abstract class LocalProvider
{
    /// <summary>Taken for models whose real context size the server does not tell yet.</summary>
    public const int AssumedContext = 32768;
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    static readonly string[] Efforts = ["minimal", "low", "medium", "high", "xhigh", "max"];

    public abstract string Id { get; }
    public abstract string Name { get; }
    protected abstract LocalServerInfo Server { get; }
    protected abstract string KeyVariable { get; }
    /// <summary>What to do when the server does not answer.</summary>
    protected abstract string StartHint { get; }
    /// <summary>How to give models a larger context.</summary>
    public abstract string ContextHint { get; }
    protected abstract Task<IReadOnlyList<Model>> ListAsync(Connection server, CancellationToken ct);

    public ProviderDefinition Definition => new()
    {
        Id = Id, Name = Name, BaseUrl = Server.DefaultUrl is { } url ? url + "/v1" : null, LocalServer = Server, KeyVariables = [KeyVariable],
        ResolveAuth = ResolveAuth,
        RefreshModels = async (auth, ct) => auth?.BaseUrl is { } url ? await ListAsync(new(this, LocalServerInfo.NormalizeUrl(url), auth.ApiKey), ct) : [],
        CacheRefreshedModels = true,
    };

    RequestAuth? ResolveAuth(Credential? stored)
    {
        if (Server.ConfiguredUrl(stored) is not { } url) return null;
        var key = stored?.Key is { Length: > 0 } k ? ConfigValue.Resolve(k, stored.Env) : Environment.GetEnvironmentVariable(KeyVariable);
        return new(string.IsNullOrWhiteSpace(key) ? null : key, BaseUrl: url + "/v1", Env: stored?.Env, Source: stored is null ? Server.UrlVariable : "stored credential");
    }

    /// <param name="context">The context size the model runs with. Null when unknown.</param>
    /// <param name="maximum">The largest context the model supports.</param>
    /// <param name="thinking">Accepted settings: effort levels, <c>on</c> and <c>off</c>.</param>
    protected Model Chat(Connection server, string id, string? name = null, int? context = null, int? maximum = null, bool images = false, IReadOnlyCollection<string>? thinking = null, bool tools = true, string? label = null)
    {
        var window = context is > 0 ? context.Value : maximum is > 0 ? Math.Min(maximum.Value, AssumedContext) : AssumedContext;
        var levels = Levels(thinking ?? []);
        return new()
        {
            Id = id, Name = name ?? id, Api = "openai-completions", Provider = Id, BaseUrl = server.Url + "/v1", Input = images ? ["text", "image"] : ["text"],
            Reasoning = levels is not null, ThinkingLevelMap = levels, ContextWindow = window, MaxTokens = window,
            // The agent works through tools, so models without them come last.
            Rank = tools ? null : 1, Label = tools ? label : label is null ? "no tools" : label + ", no tools",
            CompatSettings = new()
            {
                ["supportsStore"] = false, ["supportsDeveloperRole"] = false, ["supportsUsageInStreaming"] = true, ["supportsStrictMode"] = false,
                ["supportsLongCacheRetention"] = false, ["maxTokensField"] = "max_tokens", ["supportsReasoningEffort"] = levels is not null,
            },
        };
    }

    /// <summary>What to send as <c>reasoning_effort</c> per level. Null hides a level. Models that can only switch thinking on offer it as medium.</summary>
    static Dictionary<string, string?>? Levels(IReadOnlyCollection<string> settings)
    {
        var named = Efforts.Any(settings.Contains);
        if (!named && !settings.Contains("on")) return null;
        var map = Efforts.ToDictionary(e => e, e => settings.Contains(e) || !named && e == "medium" ? e : null);
        map["off"] = settings.Contains("off") || settings.Contains("none") ? "none" : null;
        return map;
    }

    /// <summary>Reads JSON from the server and explains failures in the user's terms.</summary>
    protected sealed class Connection(LocalProvider provider, string url, string? key)
    {
        public string Url => url;

        /// <summary>Null when the server has no such page.</summary>
        public async Task<JsonNode?> ReadAsync(string path, JsonObject? body, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(RequestTimeout);
            try
            {
                using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url + path);
                if (key is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
                if (body is not null) request.Content = new StringContent(body.ToJsonString(Json.Options), System.Text.Encoding.UTF8, "application/json");
                using var response = await ProviderHttp.Client().SendAsync(request, limit.Token);
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return null;
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new ProviderException(key is null ? $"{provider.Name} at {url} wants an API key. Connect again and enter it." : $"{provider.Name} at {url} does not accept the API key.", (int)response.StatusCode);
                if (!response.IsSuccessStatusCode) throw new ProviderException($"{provider.Name} at {url} answered with an error (HTTP {(int)response.StatusCode}).", (int)response.StatusCode);
                try { return JsonNode.Parse(await response.Content.ReadAsStringAsync(limit.Token)); } catch (JsonException) { return null; }
            }
            catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new ProviderException($"{provider.Name} does not answer at {url}. {provider.StartHint}", inner: e);
            }
        }

        public ProviderException Unexpected() => new($"The server at {url} answers, but not like {provider.Name}. Check the address.");
    }

    protected static List<string> Strings(JsonNode? list) => (list as JsonArray)?.Select(x => x.Str()).OfType<string>().ToList() ?? [];
}
