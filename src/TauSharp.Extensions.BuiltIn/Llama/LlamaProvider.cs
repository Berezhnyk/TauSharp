using System.Text.Json.Nodes;
using TauSharp.Ai;

namespace TauSharp.Extensions.BuiltIn.Llama;

/// <summary>
/// The <c>llama.cpp</c> provider. The server URL comes from <c>/login</c> or <c>LLAMA_BASE_URL</c>, the optional key from the login or
/// <c>LLAMA_API_KEY</c>, and the models from the router.
/// </summary>
/// <param name="knownModels">The models listed before, which tell the thinking levels and context size of models that are not running now.</param>
sealed class LlamaProvider(Func<IEnumerable<Model>> knownModels)
{
    public const string Id = "llama.cpp", DefaultServerUrl = "http://127.0.0.1:9931";
    const string UrlVariable = "LLAMA_BASE_URL", KeyVariable = "LLAMA_API_KEY", NoKey = "local";
    static readonly string[] EffortLevels = ["minimal", "low", "medium", "high", "xhigh", "max"];

    public ProviderDefinition Definition => new()
    {
        Id = Id, Name = "llama.cpp", BaseUrl = DefaultServerUrl + "/v1",
        LocalServer = new() { DefaultUrl = DefaultServerUrl, UrlVariable = UrlVariable, ProbePath = "/health" },
        KeyLabel = "API key (optional)",
        ResolveAuth = ResolveAuth,
        RefreshModels = async (auth, ct) => auth?.BaseUrl is { } url ? await RefreshAsync(CreateClient(auth), LlamaClient.InferenceUrl(url), ct) : [],
        CacheRefreshedModels = true,
    };

    static string? Variable(string name) => Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } v ? v : null;

    /// <summary>Null when no valid server URL is configured.</summary>
    public static RequestAuth? ResolveAuth(Credential? stored)
    {
        var url = stored?.Env?.GetValueOrDefault(UrlVariable)?.Trim() is { Length: > 0 } own ? own : Variable(UrlVariable);
        if (url is null) return null;
        try { url = LlamaClient.NormalizeUrl(url); } catch (ArgumentException) { return null; }
        var key = stored?.Key is { Length: > 0 } k ? ConfigValue.Resolve(k, stored.Env) : null;
        var env = new Dictionary<string, string>(stored?.Env ?? []) { [UrlVariable] = url };
        return new(key ?? Variable(KeyVariable) ?? NoKey, BaseUrl: url + "/v1", Env: env, Source: stored is null ? UrlVariable : "stored credential");
    }

    public static LlamaClient CreateClient(RequestAuth auth) => new(auth.BaseUrl!, auth.ApiKey == NoKey ? null : auth.ApiKey);

    async Task<IReadOnlyList<Model>> RefreshAsync(LlamaClient client, string baseUrl, CancellationToken ct)
    {
        var catalog = await client.ListAsync(ct);
        var autoload = false;
        if (catalog.Any(m => m.Status == "unloaded"))
            try { autoload = (await client.PropsAsync(null, ct)).Autoload; } catch (Exception) when (!ct.IsCancellationRequested) { }
        // Kinds come from the whole catalog, because a preset that cannot be selected still claims its repositories.
        var entries = CatalogEntry.Sorted(CatalogEntry.Classify(catalog).Where(e => e.Model.IsLoaded || autoload && e.Model.Status == "unloaded" && !e.Model.Failed));
        var known = knownModels().Where(m => m.Provider == Id).ToList();
        int? KnownContext(string id) => known.FirstOrDefault(m => m.Id == id)?.ContextWindow;
        // Running models report their chat template without loading or waking anything. Others keep the thinking support found while they last ran.
        var chat = await Task.WhenAll(entries.Where(e => IsChat(e.Model)).Select(async e => ToChat(e, baseUrl,
            e.Model.IsLoaded ? Thinking.FromProps(await client.PropsAsync(e.Model.Id, ct)) : Thinking.FromModel(known.FirstOrDefault(m => m.Id == e.Model.Id && m.Type == "chat")), KnownContext(e.Model.Id))));
        return [.. chat, .. entries.Select(e => ToClassifier(e, baseUrl, KnownContext(e.Model.Id)))];
    }

    /// <summary>How a model thinks and how to ask for it.</summary>
    sealed record Thinking(bool Reasoning, Dictionary<string, string?>? Levels, JsonObject Compat)
    {
        static readonly string[] Keys = ["supportsReasoningEffort", "thinkingFormat", "chatTemplateKwargs"];
        static Thinking None => new(false, null, new() { ["supportsReasoningEffort"] = false });

        /// <summary>
        /// A template with distinct effort levels gets exactly those. One that only reads <c>enable_thinking</c> gets on and off; the
        /// server reports no capability for that, so the template is searched.
        /// </summary>
        public static Thinking FromProps(LlamaProps props)
        {
            var levels = props.EffortLevels ?? [];
            if (EffortLevels.Any(levels.Contains))
            {
                // A null "off" would hide it, so a template without a "none" level leaves it unmapped.
                var map = new Dictionary<string, string?>();
                if (levels.Contains("none")) map["off"] = "none";
                foreach (var level in EffortLevels) map[level] = levels.Contains(level) ? level : null;
                return new(true, map, new()
                {
                    ["supportsReasoningEffort"] = false, ["thinkingFormat"] = "chat-template",
                    // enable_thinking is explicit, so that a level turns thinking on even where the server turns it off.
                    ["chatTemplateKwargs"] = new JsonObject { ["enable_thinking"] = new JsonObject { ["$var"] = "thinking.enabled" }, ["reasoning_effort"] = new JsonObject { ["$var"] = "thinking.effort" } },
                });
            }
            if (props.ChatTemplate?.Contains("enable_thinking") != true) return None;
            return new(true, new() { ["off"] = "off", ["minimal"] = null, ["low"] = null, ["medium"] = "medium", ["high"] = null, ["xhigh"] = null, ["max"] = null },
                new() { ["supportsReasoningEffort"] = false, ["thinkingFormat"] = "qwen-chat-template" });
        }

        public static Thinking FromModel(Model? m) => m is null ? None
            : new(m.Reasoning, m.ThinkingLevelMap, new((m.CompatSettings ?? []).Where(p => Keys.Contains(p.Key)).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))));
    }

    static int ContextWindow(LlamaModel m, int? known) =>
        new[] { m.RuntimeContext, m.ContextArgument(), known, m.TrainedContext ?? m.ContextLength }.FirstOrDefault(n => n > 0) ?? 128000;

    // Since llama.cpp 0.6.0 the catalog names decision models, also unloaded ones. Decision-only models cannot generate text.
    static bool IsDecision(LlamaModel m) => m.OutputModalities?.Contains("decisions") == true;
    static bool IsChat(LlamaModel m) => !IsDecision(m) || m.OutputModalities!.Contains("text");

    static Model ToChat(CatalogEntry e, string baseUrl, Thinking thinking, int? knownContext)
    {
        var context = ContextWindow(e.Model, knownContext);
        var compat = new JsonObject { ["supportsStore"] = false, ["supportsUsageInStreaming"] = true, ["supportsStrictMode"] = false, ["maxTokensField"] = "max_tokens" };
        return new()
        {
            Id = e.Model.Id, Name = e.Model.Id, Api = "openai-completions", Provider = Id, BaseUrl = baseUrl,
            Reasoning = thinking.Reasoning, ThinkingLevelMap = thinking.Levels, Input = e.Model.AcceptsImages ? ["text", "image"] : ["text"],
            ContextWindow = context, MaxTokens = context, Rank = e.Rank, Label = e.Label, CompatSettings = Json.Merge(compat, thinking.Compat),
        };
    }

    /// <summary>Decision models answer through the server's System One endpoint, chat models through <see cref="LlamaClassifyApi"/>.</summary>
    static Model ToClassifier(CatalogEntry e, string baseUrl, int? knownContext)
    {
        var decision = IsDecision(e.Model);
        var image = decision && e.Model.AcceptsImages;
        return new()
        {
            Id = e.Model.Id, Name = e.Model.Id, Type = "classifier", Api = decision ? "typesafe-system-one" : LlamaClassifyApi.ApiId, Provider = Id, BaseUrl = decision ? baseUrl : LlamaClient.Root(baseUrl),
            Input = image ? ["text", "image"] : ["text"], ContextWindow = ContextWindow(e.Model, knownContext), Rank = e.Rank, Label = e.Label,
            CompatSettings = image ? new() { ["imageInput"] = "images", ["sendImageOptInHeader"] = false } : null,
        };
    }
}
