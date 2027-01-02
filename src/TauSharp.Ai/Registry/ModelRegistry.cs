using TauSharp.Ai.Apis;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TauSharp.Ai;

/// <summary>
/// All providers and models, composed from the bundled catalog, extension registrations and <c>models.json</c> (strongest last).
/// Also the entry point for requests: it resolves credentials and picks the protocol adapter.
/// </summary>
public sealed class ModelRegistry
{
    sealed record Composed(string Id, string Name, ProviderDefinition Base, Lazy<IReadOnlyList<Model>> Models, JsonObject? Config, bool Custom);

    readonly Lock _lock = new();
    readonly OrderedDictionary<string, ProviderDefinition> _builtIn = [];
    // Sessions share this registry, so each keeps its own registrations. The last one counts.
    readonly OrderedDictionary<string, List<(object? Owner, ProviderDefinition Value)>> _registered = [];
    readonly OrderedDictionary<string, List<(object? Owner, JsonObject Value)>> _configs = [];
    readonly Dictionary<string, IReadOnlyList<Model>> _refreshed = [];
    readonly Dictionary<string, string> _keyOverrides = [];
    readonly Dictionary<string, Composed> _composed = [];
    readonly ConcurrentDictionary<string, IChatApi> _chat = [];
    readonly ConcurrentDictionary<string, IImageApi> _image = [];
    readonly ConcurrentDictionary<string, IClassifierApi> _classifier = [];
    readonly string? _modelsJson, _cacheDir;
    JsonObject _file = [];

    public ICredentialStore Credentials { get; }
    /// <summary>Problems found in <c>models.json</c>.</summary>
    public IReadOnlyList<string> Errors { get; private set; } = [];
    public event Action? Changed;
    /// <summary>
    /// Gets a provider and a model, or null for anything else from the provider, and returns why requests to it are not allowed, or null.
    /// Every request goes through this, also summaries and those of extensions, and refused providers give no credentials.
    /// </summary>
    public Func<string, string?, string?>? Refuse { get; init; }

    public ModelRegistry(ICredentialStore credentials, string? modelsJson = null, string? cacheDir = null, IEnumerable<ProviderDefinition>? providers = null)
    {
        Credentials = credentials; _modelsJson = modelsJson; _cacheDir = cacheDir;
        foreach (var api in (IChatApi[])[new AnthropicMessagesApi(), new OpenAICompletionsApi(), new OpenAIResponsesApi(), new AzureOpenAIResponsesApi(),
            new OpenAICodexResponsesApi(), new GoogleGenerativeAIApi(), new GoogleVertexApi(), new MistralApi(), new BedrockApi()]) Register(api);
        foreach (var api in (IImageApi[])[new OpenRouterImagesApi(), new OpenRouterChatImagesApi()]) Register(api);
        foreach (var api in (IClassifierApi[])[new SystemOneApi(), new CloudflareSystemOneApi(), new OpenAIDecisionsApi()]) Register(api);
        foreach (var p in providers ?? BuiltInProviders.Create(() => Guid.NewGuid().ToString())) _builtIn[p.Id] = p;
        ReloadModelsJson();
    }

    // ---- Registration ----

    public void Register(IChatApi api) => _chat[api.Id] = api;
    public void Register(IImageApi api) => _image[api.Id] = api;
    public void Register(IClassifierApi api) => _classifier[api.Id] = api;
    /// <param name="owner">Who registers, such as a session. A provider stays until all its owners have removed it.</param>
    public void Register(ProviderDefinition provider, object? owner = null) => Change(() => { if (!Put(_registered, provider.Id, owner, provider)) _refreshed.Remove(provider.Id); });
    /// <summary>Adds a provider or overrides parts of an existing one; <paramref name="config"/> has the shape of a <c>models.json</c> provider.</summary>
    public void Register(string id, JsonObject config, object? owner = null) => Change(() => Put(_configs, id, owner, (JsonObject)config.DeepClone()));
    /// <summary>Removes an owner's registrations and restores what they replaced.</summary>
    public void Unregister(string id, object? owner = null) => Change(() =>
    {
        Drop(_registered, id, owner); Drop(_configs, id, owner);
        if (!_registered.ContainsKey(id) && !_configs.ContainsKey(id)) _refreshed.Remove(id);
    });
    /// <summary>Returns whether another owner has registered the same id, whose live model list then stays.</summary>
    static bool Put<T>(OrderedDictionary<string, List<(object? Owner, T Value)>> all, string id, object? owner, T value)
    {
        if (!all.TryGetValue(id, out var list)) all[id] = list = [];
        list.RemoveAll(r => r.Owner == owner);
        list.Add((owner, value));
        return list.Count > 1;
    }
    static void Drop<T>(OrderedDictionary<string, List<(object? Owner, T Value)>> all, string id, object? owner)
    {
        if (all.TryGetValue(id, out var list) && list.RemoveAll(r => r.Owner == owner) > 0 && list.Count == 0) all.Remove(id);
    }
    public void ClearRegistrations() => Change(() => { _registered.Clear(); _configs.Clear(); });
    /// <summary>A key for this process only, from <c>--api-key</c>.</summary>
    public void SetKeyOverride(string provider, string key) => Change(() => _keyOverrides[provider] = key);

    void Change(Action a) { lock (_lock) { a(); _composed.Clear(); } Changed?.Invoke(); }

    public void ReloadModelsJson()
    {
        var errors = new List<string>();
        JsonObject providers = [];
        if (_modelsJson is not null && File.Exists(_modelsJson))
        {
            try { providers = Json.ParseObject(File.ReadAllText(_modelsJson)).Get("providers") as JsonObject ?? []; }
            catch (Exception e) when (e is JsonException or IOException) { errors.Add($"{_modelsJson}: {e.Message}"); }
            foreach (var (id, p) in providers.ToList())
            {
                if (p is not JsonObject) { errors.Add($"{_modelsJson}: provider \"{id}\" must be an object"); providers.Remove(id); continue; }
                if (_builtIn.ContainsKey(id)) continue;
                var hasModels = p.Get("models") is JsonArray { Count: > 0 };
                if (hasModels && p.Get("baseUrl").Str() is null && (p.Get("models") as JsonArray)!.Any(m => m.Get("baseUrl").Str() is null)) errors.Add($"{_modelsJson}: provider \"{id}\" needs a baseUrl");
                if (hasModels && p.Get("api").Str() is null && (p.Get("models") as JsonArray)!.Any(m => m.Get("api").Str() is null)) errors.Add($"{_modelsJson}: provider \"{id}\" needs an api, such as \"openai-completions\"");
            }
        }
        Change(() => { _file = providers; Errors = errors; });
    }

    // ---- Lookup ----

    public IReadOnlyList<string> ProviderIds { get { lock (_lock) return _builtIn.Keys.Concat(_registered.Keys).Concat(_configs.Keys).Concat(_file.Select(f => f.Key)).Distinct().ToList(); } }
    public string ProviderName(string id) => Compose(id)?.Name ?? id;
    public ProviderDefinition? GetProvider(string id) => Compose(id)?.Base;
    /// <summary>The login flow of a provider, including one configured in <c>models.json</c>.</summary>
    public IOAuthFlow? GetOAuth(string id) => Compose(id) is not { } p ? null : p.Config.Get("oauth") is JsonObject o ? new ConfiguredOAuthFlow(p.Name, o) : p.Base.OAuth;
    public IReadOnlyList<Model> GetModels(string provider) => Compose(provider)?.Models.Value ?? [];
    /// <summary>Every known model of every type.</summary>
    public IReadOnlyList<Model> AllTypes => ProviderIds.SelectMany(GetModels).ToList();
    /// <summary>Every known chat model.</summary>
    public IReadOnlyList<Model> All => AllTypes.Where(m => m.Type == "chat").ToList();
    /// <summary>Models of any type whose provider is configured.</summary>
    public IReadOnlyList<Model> AvailableTypes => ProviderIds.Where(HasAuth).SelectMany(GetModels).ToList();
    /// <summary>Chat models whose provider is configured.</summary>
    public IReadOnlyList<Model> Available => AvailableTypes.Where(m => m.Type == "chat").ToList();
    public Model? Find(string provider, string id, string type = "chat") => GetModels(provider).FirstOrDefault(m => m.Id == id && m.Type == type);

    Composed? Compose(string id)
    {
        lock (_lock)
        {
            if (_composed.TryGetValue(id, out var c)) return c;
            var def = _registered.GetValueOrDefault(id)?[^1].Value ?? _builtIn.GetValueOrDefault(id);
            var ext = _configs.GetValueOrDefault(id)?[^1].Value;
            var file = _file[id] as JsonObject;
            if (def is null && ext is null && file is null) return null;
            var custom = def is null;
            def ??= new ProviderDefinition { Id = id };
            var refreshed = _refreshed.GetValueOrDefault(id);
            // Most callers only ask for names and credentials, and reading the lists of all providers takes a large part of the start.
            var models = new Lazy<IReadOnlyList<Model>>(() =>
            {
                lock (_lock)
                {
                    var list = (refreshed ?? LoadCached(def) ?? def.Models).ToList();
                    var baseUrl = def.BaseUrl;
                    foreach (var (cfg, replace) in new[] { (ext, true), (file, false) })
                        if (cfg is not null) list = Apply(id, cfg, list, ref baseUrl, replace);
                    return list;
                }
            }, LazyThreadSafetyMode.PublicationOnly); // A lock of its own could wait for _lock and the other way round.
            var merged = ext is null && file is null ? null : Json.Merge((JsonObject)(ext?.DeepClone() ?? new JsonObject()), file);
            return _composed[id] = new(id, merged.Get("name").Str() ?? def.Name, def, models, merged, custom);
        }
    }

    static List<Model> Apply(string id, JsonObject cfg, List<Model> models, ref string? baseUrl, bool replaceModels)
    {
        var url = cfg.Get("baseUrl").Str();
        var compat = cfg.Get("compat") as JsonObject;
        if (url is not null) { baseUrl = url; models = models.Select(m => m with { BaseUrl = url }).ToList(); }
        if (compat is not null) models = models.Select(m => m with { CompatSettings = Json.Merge((JsonObject)(m.CompatSettings?.DeepClone() ?? new JsonObject()), compat) }).ToList();
        if (cfg.Get("models") is JsonArray list)
        {
            var previous = models;
            if (replaceModels) models = [];
            foreach (var entry in list.OfType<JsonObject>())
            {
                var o = (JsonObject)entry.DeepClone();
                var modelId = o["id"].Str();
                if (modelId is null) continue;
                var type = o["type"].Str() ?? "chat";
                var old = previous.FirstOrDefault(m => m.Id == modelId && m.Type == type);
                o["provider"] = id; o["type"] = type;
                o["name"] ??= modelId;
                if ((o["api"].Str() ?? (type == "chat" ? cfg.Get("api").Str() : null) ?? old?.Api ?? (type == "chat" ? previous.FirstOrDefault(m => m.Type == "chat")?.Api : null)) is { } api) o["api"] = api;
                if ((o["baseUrl"].Str() ?? url ?? old?.BaseUrl ?? baseUrl ?? previous.FirstOrDefault()?.BaseUrl) is { } u) o["baseUrl"] = u;
                if (compat is not null) o["compat"] = Json.Merge((JsonObject)compat.DeepClone(), o["compat"] as JsonObject);
                models.RemoveAll(m => m.Id == modelId && m.Type == type);
                models.Add(Json.FromNode<Model>(o)!);
            }
        }
        foreach (var (key, type) in new[] { ("modelOverrides", "chat"), ("imageModelOverrides", "image"), ("classifierModelOverrides", "classifier") })
            foreach (var (modelId, over) in cfg.Get(key) as JsonObject ?? [])
                if (over is JsonObject oo && models.FindIndex(m => m.Id == modelId && m.Type == type) is >= 0 and var i)
                {
                    var node = (JsonObject)Json.ToNode(models[i])!;
                    foreach (var (k, v) in oo)
                        if (k is "cost" or "compat" or "promptCache" or "thinkingLevelMap" or "headers" && v is JsonObject vo) node[k] = Json.Merge((JsonObject)(node[k]?.DeepClone() ?? new JsonObject()), vo);
                        else node[k] = v?.DeepClone();
                    models[i] = Json.FromNode<Model>(node)!;
                }
        return models;
    }

    // ---- Authentication ----

    /// <summary>Whether requests to the provider can authenticate. Does not run key commands or refresh tokens.</summary>
    public bool HasAuth(string id) => AuthSource(id) is not null;

    /// <summary>Where the credential comes from, for display. Null when the provider is not configured.</summary>
    public string? AuthSource(string id)
    {
        lock (_lock) if (_keyOverrides.ContainsKey(id)) return "--api-key";
        if (Compose(id) is not { } p) return null;
        var stored = Credentials.Get(id);
        if (stored is { IsOAuth: true } && GetOAuth(id) is not null) return "OAuth";
        if (stored is { IsOAuth: false, Key: { } k }) return ConfigValue.IsConfigured(k, stored.Env) && p.Base.RequiredSettings.All(r => IsSet(r.Variable, stored, p)) && (p.Base.LocalServer is null || p.Base.ResolveAuth?.Invoke(stored) is not null) ? "stored credential" : null;
        if (p.Config.Get("apiKey").Str() is { } ck) return ConfigValue.IsConfigured(ck) ? "models.json" : null;
        if (p.Base.ResolveAuth?.Invoke(stored) is { } r) return r.Source ?? "configured";
        if (p.Base.ResolveAuth is null && p.Base.KeyVariables.FirstOrDefault(v => Environment.GetEnvironmentVariable(v) is { Length: > 0 }) is { } name)
            return p.Base.RequiredSettings.All(r => IsSet(r.Variable, null, p)) ? name : null;
        return Keyless(p) ? "no key needed" : null;
    }

    static bool IsSet(string variable, Credential? c, Composed p) =>
        c?.Env?.ContainsKey(variable) == true || Environment.GetEnvironmentVariable(variable) is { Length: > 0 }
        || variable == "AZURE_OPENAI_BASE_URL" && (p.Config.Get("baseUrl") is not null || Environment.GetEnvironmentVariable("AZURE_OPENAI_RESOURCE_NAME") is { Length: > 0 });

    // A custom provider without any key setting is a local server. So is a known one whose address is in models.json.
    static bool Keyless(Composed p) => (p.Custom || p.Base.LocalServer is not null && p.Config.Get("baseUrl") is not null) && p.Config.Get("apiKey") is null && p.Config.Get("oauth") is null;

    /// <summary>Resolves request credentials, refreshing OAuth tokens that are about to expire. Null when nothing is configured.</summary>
    public async Task<RequestAuth?> ResolveAuthAsync(string id, CancellationToken ct = default)
    {
        if (Refuse?.Invoke(id, null) is not null) return null;
        lock (_lock) if (_keyOverrides.TryGetValue(id, out var key)) return new(key, Env: Credentials.Get(id)?.Env, Source: "--api-key");
        if (Compose(id) is not { } p) return null;
        var stored = Credentials.Get(id);
        if (stored is { IsOAuth: true } && GetOAuth(id) is { } flow)
        {
            static bool Expiring(Credential c) => c.Expires is { } e && DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds() >= e;
            if (Expiring(stored))
                // Not cancellable once started: the provider may already have rotated the refresh token.
                stored = await Credentials.ModifyAsync(id, async current =>
                {
                    if (current is not { IsOAuth: true } || !Expiring(current)) return null;
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    try { return await flow.RefreshAsync(current, limit.Token); }
                    catch (Exception e) { throw new ProviderException($"Could not refresh the {p.Name} login: {ProviderErrors.Describe(e)}. Run /login {id} again.", inner: e); }
                }, ct);
            return stored is { IsOAuth: true } ? flow.ToAuth(stored) : null;
        }
        if (stored is { IsOAuth: false, Key: { } k } && p.Base.ResolveAuth?.Invoke(stored) is null)
            return new(ConfigValue.Resolve(k, stored.Env) ?? throw new ProviderException($"The stored key for {p.Name} did not resolve. Run /login {id} again."), Env: stored.Env, Source: "stored credential");
        if (p.Config.Get("apiKey").Str() is { } ck) return new(ConfigValue.ResolveOrThrow(ck, $"API key for provider \"{id}\""), Source: "models.json");
        if (p.Base.ResolveAuth?.Invoke(stored) is { } custom) return custom;
        if (p.Base.ResolveAuth is null)
            foreach (var name in p.Base.KeyVariables)
                if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } v) return new(v, Env: stored?.Env, Source: name);
        return Keyless(p) ? new("none", Source: "no key needed") : null;
    }

    async Task<(Model, StreamOptions)> PrepareAsync(Model model, StreamOptions o, IReadOnlyList<Message> messages, CancellationToken ct)
    {
        if (Refuse?.Invoke(model.Provider, model.Id) is { } reason) throw new ProviderException(reason);
        var p = Compose(model.Provider);
        var auth = o.ApiKey is not null ? new RequestAuth(o.ApiKey) : await ResolveAuthAsync(model.Provider, ct);
        if (auth is null && p is not null)
            throw new ProviderException($"No API key found for {p.Name}. Use /login {p.Id}" + (p.Base.KeyVariables.Count > 0 ? $" or set {p.Base.KeyVariables[0]}." : "."));
        IEnumerable<KeyValuePair<string, string?>> Resolve(IEnumerable<KeyValuePair<string, string?>>? h, string what) =>
            (h ?? []).Select(e => KeyValuePair.Create(e.Key, e.Value is null ? null : (string?)ConfigValue.ResolveOrThrow(e.Value, $"{what} header \"{e.Key}\"", auth?.Env)));
        var configHeaders = (p?.Config.Get("headers") as JsonObject)?.Select(h => KeyValuePair.Create(h.Key, h.Value.Str()));
        var headers = ProviderHttp.MergeHeaders(auth?.Headers);
        if (p?.Config.Get("authHeader").Bool() == true && auth?.ApiKey is not null) headers["Authorization"] = "Bearer " + auth.ApiKey;
        headers = ProviderHttp.MergeHeaders(headers, Resolve(configHeaders, model.Provider), Resolve(model.Headers, model.Key), o.Headers);
        var sampling = model.SamplingParamsByThinkingLevel.Get(model.Clamp(o.Reasoning).Wire()) as JsonObject;
        o = o with
        {
            ApiKey = auth?.ApiKey, Headers = headers,
            Env = o.Env is null ? auth?.Env : auth?.Env is null ? o.Env : auth.Env.Concat(o.Env).GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.Last().Value),
            SamplingParams = sampling is null ? o.SamplingParams : Json.Merge((JsonObject)sampling.DeepClone(), o.SamplingParams),
        };
        model = model with { Headers = null, BaseUrl = auth?.BaseUrl ?? model.BaseUrl };
        return p?.Base.Prepare?.Invoke(model, o, messages) ?? (model, o);
    }

    // ---- Requests ----

    public AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions? options = null, CancellationToken ct = default) =>
        AssistantStream.Defer(model, async () =>
        {
            var api = _chat.GetValueOrDefault(model.Api) ?? throw new ProviderException($"No implementation for the API \"{model.Api}\" of {model.Key}");
            var (m, o) = await PrepareAsync(model, options ?? new(), messages, ct);
            return api.Stream(m, messages, o, ct);
        }, ct);

    public async Task<ImageResult> GenerateImagesAsync(Model model, ImageRequest request, StreamOptions? options = null, CancellationToken ct = default)
    {
        var api = _image.GetValueOrDefault(model.Api) ?? throw new ProviderException($"No implementation for the image API \"{model.Api}\" of {model.Key}");
        var (m, o) = await PrepareAsync(model, options ?? new(), [], ct);
        return await api.GenerateAsync(m, request, o, ct);
    }

    public async Task<JsonObject> ClassifyAsync(Model model, JsonObject state, JsonObject questions, StreamOptions? options = null, CancellationToken ct = default)
    {
        var api = _classifier.GetValueOrDefault(model.Api) ?? throw new ProviderException($"No implementation for the classifier API \"{model.Api}\" of {model.Key}");
        var (m, o) = await PrepareAsync(model, options ?? new(), [], ct);
        return await api.ClassifyAsync(m, state, questions, o, ct);
    }

    // ---- Live model lists ----

    string? CacheFile(string id) => _cacheDir is null ? null : Path.Combine(_cacheDir, $"models-{string.Concat(id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'))}.json");

    IReadOnlyList<Model>? LoadCached(ProviderDefinition p)
    {
        if (!p.CacheRefreshedModels || CacheFile(p.Id) is not { } f || !File.Exists(f)) return null;
        try { return Json.Read<List<Model>>(File.ReadAllText(f)); }
        catch (Exception e) when (e is JsonException or IOException) { return null; }
    }

    /// <summary>Reloads the model lists of configured providers that have a live one. Returns errors by provider.</summary>
    public async Task<IReadOnlyDictionary<string, string>> RefreshAsync(IEnumerable<string>? providers = null, CancellationToken ct = default)
    {
        var errors = new ConcurrentDictionary<string, string>();
        await Task.WhenAll((providers ?? ProviderIds).Select(async id =>
        {
            if (Compose(id) is not { } p || p.Base.RefreshModels is not { } refresh || !HasAuth(id) || Refuse?.Invoke(id, null) is not null) return;
            try
            {
                var auth = await ResolveAuthAsync(id, ct);
                if (p.Config.Get("baseUrl").Str() is { } url) auth = (auth ?? new()) with { BaseUrl = url };
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(15));
                var models = await refresh(auth, limit.Token);
                if (p.Base.CacheRefreshedModels && CacheFile(id) is { } f) AtomicFile.WriteAllText(f, Json.Write(models));
                Change(() => _refreshed[id] = models);
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { errors[id] = e is OperationCanceledException ? "timed out" : ProviderErrors.Describe(e); }
        }));
        return errors;
    }

    /// <summary>Forgets a provider's live list, for example after logout.</summary>
    public void ForgetRefreshed(string id) { if (CacheFile(id) is { } f && File.Exists(f)) File.Delete(f); Change(() => _refreshed.Remove(id)); }
}
