using System.Text.Json.Nodes;

namespace TauSharp.Ai;

public enum CacheRetention { None, Short, Long }

/// <summary>Per-request options shared by all chat APIs.</summary>
public sealed record StreamOptions
{
    public string? ApiKey { get; init; }
    /// <summary>Extra headers. A null value removes a default header of the same name.</summary>
    public IReadOnlyDictionary<string, string?>? Headers { get; init; }
    /// <summary>Provider-scoped values that win over process environment variables.</summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }
    public ThinkingLevel Reasoning { get; init; } = ThinkingLevel.Off;
    public IReadOnlyDictionary<ThinkingLevel, int>? ThinkingBudgets { get; init; }
    public int? MaxTokens { get; init; }
    public double? Temperature { get; init; }
    public JsonObject? SamplingParams { get; init; }
    public string? ToolChoice { get; init; }
    public CacheRetention CacheRetention { get; init; } = CacheRetention.Short;
    public string? SessionId { get; init; }
    /// <summary>Images that a classifier judges together with the state.</summary>
    public IReadOnlyList<ImageContent> ClassifierImages { get; init; } = [];
    /// <summary>Longest silence allowed before headers and between body chunks.</summary>
    public TimeSpan? IdleTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public int MaxRetries { get; init; }
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(60);
    public HttpClient? Http { get; init; }

    /// <summary>Inspect or replace the request body. Return null to keep it.</summary>
    public Func<JsonObject, Model, ValueTask<JsonObject?>>? OnPayload { get; init; }
    public Func<Dictionary<string, string?>, Model, ValueTask>? OnHeaders { get; init; }
    public Func<int, IReadOnlyDictionary<string, string>, Model, ValueTask>? OnResponse { get; init; }
    public Func<JsonNode, Model, ValueTask>? OnProviderEvent { get; init; }

    public string? GetEnv(string name) => Env is not null && Env.TryGetValue(name, out var v) ? v : Environment.GetEnvironmentVariable(name) is { Length: > 0 } e ? e : null;

    /// <summary>The output limit, reduced so that input and output fit the context window.</summary>
    public int OutputLimit(Model model, IReadOnlyList<Message> messages)
    {
        var want = MaxTokens ?? model.MaxTokens;
        if (model.ContextWindow <= 0) return Math.Max(1, want);
        var input = TokenEstimate.Context(messages).Tokens;
        var room = model.ContextWindow - input - Math.Max(4096, (long)(input * 0.15));
        if (room < 32768) room = Math.Min(32768, model.ContextWindow - input - 4096);
        return (int)Math.Min(want, Math.Max(1, room));
    }
}

/// <summary>A chat protocol, such as Anthropic Messages. Implementations are stateless and registered by <see cref="Id"/>.</summary>
public interface IChatApi
{
    string Id { get; }
    AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions options, CancellationToken ct);
}

public sealed record ImageRequest(IReadOnlyList<ContentBlock> Input, string? AspectRatio = null, string? Size = null);
public sealed record ImageResult(IReadOnlyList<ContentBlock> Output, Usage? Usage);

/// <summary>An image-generation protocol. Throws <see cref="ProviderException"/> on failure.</summary>
public interface IImageApi
{
    string Id { get; }
    Task<ImageResult> GenerateAsync(Model model, ImageRequest request, StreamOptions options, CancellationToken ct);
}

/// <summary>A decision-model protocol. State and questions are JSON; answers are keyed by question id.</summary>
public interface IClassifierApi
{
    string Id { get; }
    Task<JsonObject> ClassifyAsync(Model model, JsonObject state, JsonObject questions, StreamOptions options, CancellationToken ct);
}
