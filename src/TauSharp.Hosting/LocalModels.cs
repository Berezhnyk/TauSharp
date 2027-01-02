using TauSharp.CodingAgent;

namespace TauSharp.Hosting;

/// <summary>What "no cloud models" allows.</summary>
internal static class LocalModels
{
    public const string Setting = "factory.localProviders";

    /// <summary>
    /// A local address proves nothing, since Ollama passes some models on to its cloud. So only providers count that the user
    /// has marked, and models that are known to run in a cloud stay refused.
    /// </summary>
    public static string? Refuse(Settings user, string provider, string? model) =>
        !user.List(Setting).Contains(provider, StringComparer.OrdinalIgnoreCase) ? $"This job may not use cloud models, and {provider} is not marked as local. If it runs on your own computers, add it to {Setting} in the settings."
        : model is not null && IsCloud(model) ? $"This job may not use cloud models, and {provider}/{model} runs in the cloud." : null;

    private static bool IsCloud(string model) => model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) || model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase);
}
