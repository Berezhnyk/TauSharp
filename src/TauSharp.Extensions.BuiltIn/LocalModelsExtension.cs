using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Extensions.BuiltIn.LocalModels;

namespace TauSharp.Extensions.BuiltIn;

/// <summary>Models of servers that the user runs: LM Studio, Ollama and any other with the OpenAI protocol.</summary>
public sealed class LocalModelsExtension : IExtension
{
    /// <summary>The system prompt and tools alone take several thousand tokens.</summary>
    const int SmallContext = 16384;
    readonly IReadOnlyList<LocalProvider> _providers = [new LmStudioProvider(), new OllamaProvider(), new OpenAICompatibleProvider()];
    string? _checked;

    public Task InitializeAsync(IExtensionApi tau)
    {
        foreach (var p in _providers) tau.RegisterProvider(p.Definition);
        tau.On<ModelSelectEvent>((_, _) => { _checked = null; return Task.CompletedTask; });
        tau.On<TurnEndEvent>((_, context) => CheckContextAsync(tau, context));
        return Task.CompletedTask;
    }

    /// <summary>Servers load a model on the first request and only then tell its real context size, which decides when to compact.</summary>
    async Task CheckContextAsync(IExtensionApi tau, IExtensionContext context)
    {
        if (context.Model is not { } model || model.Key == _checked || _providers.FirstOrDefault(p => p.Id == model.Provider) is not { } provider) return;
        _checked = model.Key;
        if ((await context.Models.RefreshAsync([model.Provider])).Count > 0) { _checked = null; return; }
        if (context.Models.Find(model.Provider, model.Id) is not { } now || context.Model?.Key != model.Key) return;
        if (now.ContextWindow != model.ContextWindow) await tau.SetModelAsync(now);
        if (now.ContextWindow < SmallContext) context.UI.Notify($"{now.Name} runs with a context of only {now.ContextWindow} tokens, which is too little for most work. {provider.ContextHint}", NotifyLevel.Warning);
    }
}
