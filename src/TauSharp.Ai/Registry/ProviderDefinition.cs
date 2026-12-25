using System.Text.Json.Nodes;

namespace TauSharp.Ai;

/// <summary>A model provider: its models, how it authenticates and per-request adjustments. The wire protocol comes from <see cref="Model.Api"/>.</summary>
public sealed class ProviderDefinition
{
    public required string Id { get; init; }
    public string Name { get => field ?? Id; init; }
    public string? BaseUrl { get; init; }
    /// <summary>Environment variables that may hold the API key, best first.</summary>
    public IReadOnlyList<string> KeyVariables { get; init; } = [];
    /// <summary>Extra values a login asks for and stores in the credential's <c>env</c>: variable name and prompt.</summary>
    public IReadOnlyList<(string Variable, string Prompt)> RequiredSettings { get; init; } = [];
    public string KeyLabel { get => field ?? Name + " API key"; init; }
    /// <summary>False for providers that only use ambient credentials.</summary>
    public bool CanLoginWithKey { get; init; } = true;
    public IOAuthFlow? OAuth { get; init; }
    /// <summary>Set for a server that the user runs. A login then asks for its address, and the key is optional.</summary>
    public LocalServerInfo? LocalServer { get; init; }

    /// <summary>
    /// Custom authentication. Gets the stored API-key credential, if any, and returns null when the provider is not configured.
    /// Must be fast and free of side effects, because it also decides whether the provider's models are listed.
    /// </summary>
    public Func<Credential?, RequestAuth?>? ResolveAuth { get; init; }
    /// <summary>Last change to model and options before a request, for example to fill in an endpoint.</summary>
    public Func<Model, StreamOptions, IReadOnlyList<Message>, (Model, StreamOptions)>? Prepare { get; init; }

    public IReadOnlyList<Model> Models { get => field ??= LoadModels?.Invoke() ?? []; init; }
    /// <summary>Supplies <see cref="Models"/> on first use.</summary>
    public Func<IReadOnlyList<Model>>? LoadModels { get; init; }
    /// <summary>Loads the live model list. Replaces <see cref="Models"/> until the next refresh.</summary>
    public Func<RequestAuth?, CancellationToken, Task<IReadOnlyList<Model>>>? RefreshModels { get; init; }
    /// <summary>Keep refreshed models on disk for the next start.</summary>
    public bool CacheRefreshedModels { get; init; }
    /// <summary>Model to prefer when the user has not chosen one.</summary>
    public string? DefaultModel { get; init; }
}
