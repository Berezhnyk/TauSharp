using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;

namespace TauSharp.Extensions.BuiltIn.LocalModels;

/// <summary>LM Studio. Its own API tells what a model can do and with which context it is loaded.</summary>
sealed class LmStudioProvider : LocalProvider
{
    public override string Id => "lm-studio";
    public override string Name => "LM Studio";
    // Not "localhost", which Windows tries over IPv6 first, where LM Studio does not listen.
    protected override LocalServerInfo Server { get; } = new() { DefaultUrl = "http://127.0.0.1:1234", UrlVariable = "LM_STUDIO_BASE_URL" };
    protected override string KeyVariable => "LM_API_TOKEN";
    protected override string StartHint => "Start the server on LM Studio's Developer page or with \"lms server start\".";
    public override string ContextHint => "Load it in LM Studio with a context length of 32768 or more.";

    protected override async Task<IReadOnlyList<Model>> ListAsync(Connection server, CancellationToken ct)
    {
        // LM Studio answers unknown paths with 200 and an error, so the content decides which API it has.
        if ((await server.ReadAsync("/api/v1/models", null, ct)).Get("models") is JsonArray models)
            return [.. models.Where(m => m.Get("type").Str() == "llm" && m.Get("key").Str() is not null).Select(m =>
            {
                var loaded = (m.Get("loaded_instances") as JsonArray)?.FirstOrDefault();
                var abilities = m.Get("capabilities");
                return Chat(server, m.Get("key").Str()!, m.Get("display_name").Str(), loaded.Get("config").Get("context_length").Int(), m.Get("max_context_length").Int(), abilities.Get("vision").Bool() == true,
                    Strings(abilities.Get("reasoning").Get("allowed_options")), label: loaded is null ? null : "loaded");
            })];
        // Before version 0.4
        if ((await server.ReadAsync("/api/v0/models", null, ct)).Get("data") is JsonArray old)
            return [.. old.Where(m => m.Get("type").Str() is "llm" or "vlm" && m.Get("id").Str() is not null).Select(m =>
                Chat(server, m.Get("id").Str()!, null, m.Get("loaded_context_length").Int(), m.Get("max_context_length").Int(), m.Get("type").Str() == "vlm", label: m.Get("state").Str() == "loaded" ? "loaded" : null))];
        throw server.Unexpected();
    }
}

/// <summary>Ollama. It cuts prompts that exceed the context without an error, so the real size matters.</summary>
sealed partial class OllamaProvider : LocalProvider
{
    const int Port = 11434;
    public override string Id => "ollama";
    public override string Name => "Ollama";
    protected override LocalServerInfo Server { get; } = new() { DefaultUrl = UsualUrl(Environment.GetEnvironmentVariable("OLLAMA_HOST")), UrlVariable = "OLLAMA_BASE_URL", ProbePath = "/api/version" };
    protected override string KeyVariable => "OLLAMA_API_KEY";
    protected override string StartHint => "Start the Ollama app or run \"ollama serve\".";
    public override string ContextHint => "Raise the context length in Ollama's settings, or start it with OLLAMA_CONTEXT_LENGTH=32768 or more.";

    /// <summary>The address from Ollama's own <c>OLLAMA_HOST</c>, which may lack scheme and port or name all interfaces.</summary>
    internal static string UsualUrl(string? host)
    {
        var usual = $"http://127.0.0.1:{Port}";
        if (string.IsNullOrWhiteSpace(host)) return usual;
        host = host.Trim();
        var withScheme = host.Contains("://");
        if (host.StartsWith(':')) host = "127.0.0.1" + host;
        if (!Uri.TryCreate(withScheme ? host : "http://" + host, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return usual;
        var url = new UriBuilder(uri);
        if (url.Host is "0.0.0.0" or "[::]") url.Host = "127.0.0.1";
        if (!withScheme && !PortAtEnd.IsMatch(host.TrimEnd('/'))) url.Port = Port;
        return LocalServerInfo.NormalizeUrl(url.Uri.AbsoluteUri);
    }
    [GeneratedRegex(@":\d+$")] private static partial Regex PortAtEnd { get; }
    [GeneratedRegex(@"^\s*num_ctx\s+(\d+)", RegexOptions.Multiline)] private static partial Regex ContextParameter { get; }

    protected override async Task<IReadOnlyList<Model>> ListAsync(Connection server, CancellationToken ct)
    {
        if ((await server.ReadAsync("/api/tags", null, ct)).Get("models") is not JsonArray list) throw server.Unexpected();
        var running = (await server.ReadAsync("/api/ps", null, ct)).Get("models") as JsonArray ?? [];
        using var slots = new SemaphoreSlim(8);
        var models = await Task.WhenAll(list.Select(m => m.Get("name").Str()).OfType<string>().Select(async name =>
        {
            await slots.WaitAsync(ct);
            try
            {
                JsonNode? details;
                // One broken model must not hide the others.
                try { details = await server.ReadAsync("/api/show", new() { ["model"] = name }, ct); } catch (ProviderException e) when (e.Status is >= 500 or 400) { details = null; }
                return Read(server, name, details, running.FirstOrDefault(r => r.Get("name").Str() == name));
            }
            finally { slots.Release(); }
        }));
        return [.. models.OfType<Model>()];
    }

    Model? Read(Connection server, string name, JsonNode? details, JsonNode? running)
    {
        // Older versions do not report capabilities.
        var abilities = details.Get("capabilities") is JsonArray ? Strings(details.Get("capabilities")) : null;
        if (abilities?.Contains("completion") == false) return null;
        var maximum = (details.Get("model_info") as JsonObject)?.FirstOrDefault(p => p.Key.EndsWith(".context_length", StringComparison.Ordinal)).Value.Int();
        var cloud = details.Get("remote_host").Str() is { Length: > 0 };
        var context = running.Get("context_length").Int() ?? details.Get("serving_context_length").Int() ?? (cloud ? maximum : null);
        if (context is null && ContextParameter.Match(details.Get("parameters").Str() ?? "") is { Success: true } set) context = int.TryParse(set.Groups[1].Value, out var n) ? n : null;
        List<string> thinking = [];
        if (details.Get("thinking").Get("values") is JsonArray values) thinking = [.. values.Select(v => v.Bool() is { } on ? on ? "on" : "off" : v.Str()).OfType<string>()];
        else if (abilities?.Contains("thinking") == true) thinking = ["off", "low", "medium", "high"];
        return Chat(server, name, null, context, maximum, abilities?.Contains("vision") == true, thinking, abilities?.Contains("tools") != false, running is not null ? "loaded" : cloud ? "cloud" : null);
    }
}

/// <summary>Any other server with the OpenAI protocol, such as vLLM, SGLang, Jan or KoboldCpp.</summary>
sealed class OpenAICompatibleProvider : LocalProvider
{
    public override string Id => "openai-compatible";
    public override string Name => "OpenAI-compatible server";
    protected override LocalServerInfo Server { get; } = new() { UrlVariable = "OPENAI_COMPATIBLE_BASE_URL" };
    protected override string KeyVariable => "OPENAI_COMPATIBLE_API_KEY";
    protected override string StartHint => "Check the address and that the server is running.";
    public override string ContextHint => "Start the server with a context of 32768 tokens or more.";

    protected override async Task<IReadOnlyList<Model>> ListAsync(Connection server, CancellationToken ct)
    {
        if ((await server.ReadAsync("/v1/models", null, ct)).Get("data") is not JsonArray list) throw server.Unexpected();
        return [.. list.Where(m => m.Get("id").Str() is { } id && !IsEmbedding(id, m.Get("type").Str())).Select(m =>
            Chat(server, m.Get("id").Str()!, null, new[] { m.Get("max_model_len"), m.Get("meta").Get("n_ctx"), m.Get("context_length"), m.Get("context_window") }.Select(n => n.Int()).FirstOrDefault(n => n > 0)))];
    }

    // The protocol does not tell what a model is for, but the names of embedding models do.
    static bool IsEmbedding(string id, string? type) => type?.StartsWith("embedding", StringComparison.Ordinal) == true
        || id.Contains("embed", StringComparison.OrdinalIgnoreCase) || id.Contains("rerank", StringComparison.OrdinalIgnoreCase);
}
