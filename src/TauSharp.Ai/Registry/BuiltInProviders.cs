using TauSharp.Ai.Apis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TauSharp.Ai;

/// <summary>The bundled providers. Model data comes from the embedded catalog.</summary>
public static class BuiltInProviders
{
    /// <summary>Reads the bundled models of one provider.</summary>
    public static IReadOnlyList<Model> LoadCatalog(string provider)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream($"catalog/{provider}.json");
        if (s is null) return [];
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Model>>>(s, Json.Options)!.SelectMany(api => api.Value.Values).ToList();
    }

    static ProviderDefinition Simple(string id, string name, string[] variables, string? defaultModel = null) =>
        new() { Id = id, Name = name, KeyVariables = variables, DefaultModel = defaultModel, LoadModels = () => LoadCatalog(id) };

    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
    static string? Setting(Credential? c, string name) => c?.Env?.GetValueOrDefault(name) is { Length: > 0 } v ? v : Env(name);

    /// <param name="deviceId">Returns a stable id of this installation; only used by Sign in with ChatGPT.</param>
    public static IEnumerable<ProviderDefinition> Create(Func<string> deviceId) =>
    [
        new() { Id = "openrouter", Name = "OpenRouter", BaseUrl = "https://openrouter.ai/api/v1", KeyVariables = ["OPENROUTER_API_KEY"], OAuth = new OpenRouterOAuth(),
            DefaultModel = "moonshotai/kimi-k2.7-code", LoadModels = () => LoadCatalog("openrouter"), RefreshModels = OpenRouterModels, CacheRefreshedModels = true },
        new() { Id = "anthropic", Name = "Anthropic", BaseUrl = "https://api.anthropic.com", KeyVariables = ["ANTHROPIC_API_KEY"], DefaultModel = "claude-opus-5-5",
            LoadModels = () => LoadCatalog("anthropic"), ResolveAuth = Anthropic },
        new() { Id = "openai", Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", KeyVariables = ["OPENAI_API_KEY"], OAuth = new ChatGptOAuth(deviceId), DefaultModel = "gpt-6.2-sol", LoadModels = () => LoadCatalog("openai") },
        new() { Id = "openai-codex", Name = "OpenAI Codex", BaseUrl = "https://chatgpt.com/backend-api", CanLoginWithKey = false, DefaultModel = "gpt-6.2-sol", LoadModels = () => LoadCatalog("openai-codex") },
        new() { Id = "azure", Name = "Azure", KeyVariables = ["AZURE_OPENAI_API_KEY"], KeyLabel = "Azure OpenAI API key", RequiredSettings = [("AZURE_OPENAI_BASE_URL", "Azure OpenAI base URL")],
            DefaultModel = "gpt-6.2-sol", LoadModels = () => LoadCatalog("azure"), Prepare = AzureCompletions },
        new() { Id = "amazon-bedrock", Name = "Amazon Bedrock", KeyLabel = "Bedrock bearer token", DefaultModel = "us.anthropic.claude-opus-5-5", LoadModels = () => LoadCatalog("amazon-bedrock"), ResolveAuth = Bedrock },
        new() { Id = "google-vertex", Name = "Google Vertex AI", KeyLabel = "Google Cloud API key", DefaultModel = "gemini-4-argon", LoadModels = () => LoadCatalog("google-vertex"), ResolveAuth = Vertex },
        new() { Id = "github-copilot", Name = "GitHub Copilot", BaseUrl = "https://api.individual.githubcopilot.com", KeyVariables = ["COPILOT_GITHUB_TOKEN"], KeyLabel = "GitHub Copilot token",
            DefaultModel = "gpt-6.1-sol", LoadModels = () => LoadCatalog("github-copilot"), Prepare = Copilot },
        new() { Id = "cloudflare-ai-gateway", Name = "Cloudflare AI Gateway", KeyLabel = "Cloudflare API key", KeyVariables = ["CLOUDFLARE_API_KEY"],
            RequiredSettings = [("CLOUDFLARE_ACCOUNT_ID", "Cloudflare account ID"), ("CLOUDFLARE_GATEWAY_ID", "Cloudflare AI Gateway ID")],
            DefaultModel = "workers-ai/@cf/zai-org/glm-5.3", LoadModels = () => LoadCatalog("cloudflare-ai-gateway"), ResolveAuth = c => Cloudflare(c, true), Prepare = FillBaseUrl },
        new() { Id = "cloudflare-workers-ai", Name = "Cloudflare Workers AI", KeyLabel = "Cloudflare API key", KeyVariables = ["CLOUDFLARE_API_KEY"], RequiredSettings = [("CLOUDFLARE_ACCOUNT_ID", "Cloudflare account ID")],
            DefaultModel = "@cf/zai-org/glm-5.3", LoadModels = () => LoadCatalog("cloudflare-workers-ai"), ResolveAuth = c => Cloudflare(c, false), Prepare = FillBaseUrl },
        new() { Id = "opencode", Name = "OpenCode Zen", KeyVariables = ["OPENCODE_API_KEY"], DefaultModel = "kimi-k3.1-pro", LoadModels = () => LoadCatalog("opencode"), Prepare = OpenCode },
        new() { Id = "opencode-go", Name = "OpenCode Go", KeyVariables = ["OPENCODE_API_KEY"], DefaultModel = "kimi-k3.1-pro", LoadModels = () => LoadCatalog("opencode-go"), Prepare = OpenCode },
        Simple("ant-ling", "Ant Ling", ["ANT_LING_API_KEY"], "Ling-3.1-flash"),
        Simple("baseten", "Baseten", ["BASETEN_API_KEY"], "zai-org/GLM-5.3"),
        Simple("cerebras", "Cerebras", ["CEREBRAS_API_KEY"], "gpt-oss-120b"),
        Simple("deepseek", "DeepSeek", ["DEEPSEEK_API_KEY"], "deepseek-v4-pro"),
        Simple("fireworks", "Fireworks", ["FIREWORKS_API_KEY"], "accounts/fireworks/models/kimi-k3"),
        Simple("google", "Google", ["GEMINI_API_KEY"], "gemini-4-argon"),
        Simple("groq", "Groq", ["GROQ_API_KEY"], "openai/gpt-oss-120b"),
        Simple("huggingface", "Hugging Face", ["HF_TOKEN"], "moonshotai/Kimi-K2.7-Code"),
        Simple("kimi-coding", "Kimi For Coding", ["KIMI_API_KEY"], "kimi-for-coding"),
        Simple("meta", "Meta", ["META_API_KEY"], "muse-spark-1.3"),
        Simple("minimax-cn", "MiniMax CN", ["MINIMAX_CN_API_KEY"], "MiniMax-M3"),
        Simple("minimax", "MiniMax", ["MINIMAX_API_KEY"], "MiniMax-M3"),
        Simple("mistral", "Mistral", ["MISTRAL_API_KEY"], "mistral-medium-latest"),
        Simple("moonshotai-cn", "Moonshot AI CN", ["MOONSHOT_API_KEY"], "kimi-k2.7-code"),
        Simple("moonshotai", "Moonshot AI", ["MOONSHOT_API_KEY"], "kimi-k2.7-code"),
        Simple("nvidia", "NVIDIA", ["NVIDIA_API_KEY"], "nvidia/nemotron-3.5-super-vl-120b-a12b"),
        Simple("qwen-token-plan-cn", "Qwen Token Plan Team CN", ["QWEN_TOKEN_PLAN_TEAM_CN_API_KEY", "QWEN_TOKEN_PLAN_CN_API_KEY"], "qwen3.8-max"),
        Simple("qwen-token-plan-individual-cn", "Qwen Token Plan Individual CN", ["QWEN_TOKEN_PLAN_INDIVIDUAL_CN_API_KEY", "QWEN_TOKEN_PLAN_CN_API_KEY"], "qwen3.8-max"),
        Simple("qwen-token-plan-individual", "Qwen Token Plan Individual", ["QWEN_TOKEN_PLAN_INDIVIDUAL_API_KEY", "QWEN_TOKEN_PLAN_API_KEY"], "qwen3.8-max"),
        Simple("qwen-token-plan", "Qwen Token Plan Team", ["QWEN_TOKEN_PLAN_TEAM_API_KEY", "QWEN_TOKEN_PLAN_API_KEY"], "qwen3.8-max"),
        Simple("together", "Together", ["TOGETHER_API_KEY"], "moonshotai/Kimi-K3"),
        Simple("typesafe", "TypeSafe", ["TYPESAFE_API_KEY"]),
        Simple("vercel-ai-gateway", "Vercel AI Gateway", ["AI_GATEWAY_API_KEY"], "zai/glm-5.3"),
        Simple("xai", "xAI", ["XAI_API_KEY"], "grok-4.7"),
        Simple("xiaomi-token-plan-ams", "Xiaomi Token Plan AMS", ["XIAOMI_TOKEN_PLAN_AMS_API_KEY"], "mimo-v2.6-pro"),
        Simple("xiaomi-token-plan-cn", "Xiaomi Token Plan CN", ["XIAOMI_TOKEN_PLAN_CN_API_KEY"], "mimo-v2.6-pro"),
        Simple("xiaomi-token-plan-sgp", "Xiaomi Token Plan SGP", ["XIAOMI_TOKEN_PLAN_SGP_API_KEY"], "mimo-v2.6-pro"),
        Simple("xiaomi", "Xiaomi", ["XIAOMI_API_KEY"], "mimo-v2.6-pro"),
        Simple("zai-coding-cn", "Z.AI Coding CN", ["ZAI_CODING_CN_API_KEY"], "glm-5.3"),
        Simple("zai", "Z.AI", ["ZAI_API_KEY"], "glm-5.3"),
    ];

    static RequestAuth? Anthropic(Credential? c)
    {
        if (c?.Key is not null) return null; // the default handling covers stored keys
        if (Env("ANTHROPIC_AUTH_TOKEN") is { } token) return new(Headers: new Dictionary<string, string?> { ["Authorization"] = "Bearer " + token }, Source: "ANTHROPIC_AUTH_TOKEN");
        foreach (var name in (string[])["ANTHROPIC_OAUTH_TOKEN", "ANTHROPIC_API_KEY"])
            if (Env(name) is { } key) return new(key, Source: name);
        return null;
    }

    static RequestAuth? Bedrock(Credential? c)
    {
        if (c?.Key is not null) return null;
        var env = c?.Env;
        string? source = Env("AWS_BEARER_TOKEN_BEDROCK") is not null ? "AWS_BEARER_TOKEN_BEDROCK"
            : Setting(c, "AWS_PROFILE") is not null ? "AWS_PROFILE"
            : Env("AWS_ACCESS_KEY_ID") is not null && Env("AWS_SECRET_ACCESS_KEY") is not null ? "AWS access keys"
            : (Env("AWS_CONTAINER_CREDENTIALS_RELATIVE_URI") ?? Env("AWS_CONTAINER_CREDENTIALS_FULL_URI")) is not null ? "ECS task role"
            : Env("AWS_WEB_IDENTITY_TOKEN_FILE") is not null ? "web identity token" : c is not null ? "stored credential" : null;
        return source is null ? null : new(Env: env, Source: source);
    }

    static RequestAuth? Vertex(Credential? c)
    {
        if (c?.Key is not null) return null;
        if (Env("GOOGLE_CLOUD_API_KEY") is { } key) return new(key, Source: "GOOGLE_CLOUD_API_KEY");
        var file = Setting(c, "GOOGLE_APPLICATION_CREDENTIALS") ?? Path.Combine(OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "gcloud")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "gcloud"), "application_default_credentials.json");
        return File.Exists(file) && (Setting(c, "GOOGLE_CLOUD_PROJECT") ?? Env("GCLOUD_PROJECT")) is not null && Setting(c, "GOOGLE_CLOUD_LOCATION") is not null
            ? new(Env: c?.Env, Source: "application default credentials") : null;
    }

    static RequestAuth? Cloudflare(Credential? c, bool gateway)
    {
        var key = c?.Key is { } k ? ConfigValue.Resolve(k, c.Env) : Env("CLOUDFLARE_API_KEY");
        var account = Setting(c, "CLOUDFLARE_ACCOUNT_ID");
        var id = Setting(c, "CLOUDFLARE_GATEWAY_ID");
        if (key is null || account is null || gateway && id is null) return null;
        var env = new Dictionary<string, string> { ["CLOUDFLARE_ACCOUNT_ID"] = account };
        if (id is not null) env["CLOUDFLARE_GATEWAY_ID"] = id;
        var source = c is null ? "CLOUDFLARE_API_KEY" : "stored credential";
        return gateway
            ? new(Headers: new Dictionary<string, string?> { ["cf-aig-authorization"] = "Bearer " + key, ["Authorization"] = null, ["x-api-key"] = null }, Env: env, Source: source)
            : new(key, Env: env, Source: source);
    }

    static (Model, StreamOptions) FillBaseUrl(Model m, StreamOptions o, IReadOnlyList<Message> _) =>
        (m with { BaseUrl = m.BaseUrl.Replace("{CLOUDFLARE_ACCOUNT_ID}", o.GetEnv("CLOUDFLARE_ACCOUNT_ID")).Replace("{CLOUDFLARE_GATEWAY_ID}", o.GetEnv("CLOUDFLARE_GATEWAY_ID")) }, o);

    static (Model, StreamOptions) OpenCode(Model m, StreamOptions o, IReadOnlyList<Message> _) =>
        o.SessionId is null ? (m, o) : (m, o with { Headers = ProviderHttp.MergeHeaders([new("x-opencode-session", o.SessionId)], o.Headers) });

    static (Model, StreamOptions) Copilot(Model m, StreamOptions o, IReadOnlyList<Message> messages)
    {
        // The classifier endpoints live under /v1, unlike the chat endpoints.
        if (m.Type == "classifier") return (m with { BaseUrl = m.BaseUrl.TrimEnd('/') + "/v1" }, o);
        var h = new Dictionary<string, string?>
        {
            ["X-Initiator"] = messages.LastOrDefault(x => x is not SystemMessage) is null or UserMessage ? "user" : "agent",
            ["Openai-Intent"] = "conversation-edits",
        };
        if (messages.Any(x => x is UserMessage u && u.Content.Any(c => c is ImageContent) || x is ToolResultMessage t && t.Content.Any(c => c is ImageContent))) h["Copilot-Vision-Request"] = "true";
        return (m, o with { Headers = ProviderHttp.MergeHeaders(h, o.Headers) });
    }

    /// <summary>Foundry models use Chat Completions; the Responses adapter resolves endpoint and deployment itself.</summary>
    static (Model, StreamOptions) AzureCompletions(Model m, StreamOptions o, IReadOnlyList<Message> _)
    {
        if (m.Api != "openai-completions") return (m, o);
        var deployment = AzureOpenAIResponsesApi.Deployment(m, o);
        var inner = o.OnPayload;
        return (m with { BaseUrl = AzureOpenAIResponsesApi.BaseUrl(m, o) }, deployment == m.Id ? o : o with
        {
            OnPayload = async (body, model) => { body["model"] = deployment; return inner is null ? body : await inner(body, model) ?? body; },
        });
    }

    /// <summary>Limits the catalog to the chat models that the key may use, with the key's limits and prices.</summary>
    static async Task<IReadOnlyList<Model>> OpenRouterModels(RequestAuth? auth, CancellationToken ct)
    {
        var catalog = LoadCatalog("openrouter");
        if (auth?.ApiKey is null) return catalog;
        using var req = new HttpRequestMessage(HttpMethod.Get, (auth.BaseUrl ?? "https://openrouter.ai/api/v1").TrimEnd('/') + "/models/user");
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + auth.ApiKey);
        using var res = await ProviderHttp.Client().SendAsync(req, ct);
        if ((int)res.StatusCode is 401 or 403 or 404) return catalog;
        if (!res.IsSuccessStatusCode) throw new ProviderException($"OpenRouter model list request failed: {(int)res.StatusCode}");
        var data = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)).Get("data") as JsonArray ?? throw new ProviderException("Invalid OpenRouter model list");
        var allowed = data.Where(d => d.Get("id").Str() is not null).ToDictionary(d => d.Get("id").Str()!, d => d);
        static double Price(JsonNode? p, string n) => double.TryParse(p.Get(n).Str(), System.Globalization.CultureInfo.InvariantCulture, out var v) ? Math.Max(0, v * 1e6) : 0;
        return catalog.Where(m => m.Type != "chat" || allowed.ContainsKey(m.Id)).Select(m =>
        {
            if (m.Type != "chat") return m;
            var e = allowed[m.Id];
            var p = e.Get("pricing");
            return m with
            {
                ContextWindow = e.Get("top_provider").Get("context_length").Int() is > 0 and var a ? a : e.Get("context_length").Int() is > 0 and var b ? b : m.ContextWindow,
                MaxTokens = e.Get("top_provider").Get("max_completion_tokens").Int() is > 0 and var c ? c : m.MaxTokens,
                Cost = p is null ? m.Cost : new() { Input = Price(p, "prompt"), Output = Price(p, "completion"), CacheRead = Price(p, "input_cache_read"), CacheWrite = Price(p, "input_cache_write") },
            };
        }).ToList();
    }
}
