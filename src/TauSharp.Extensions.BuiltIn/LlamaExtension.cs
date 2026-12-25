using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Extensions.BuiltIn.Llama;

namespace TauSharp.Extensions.BuiltIn;

/// <summary>Local models through llama.cpp's router server: the <c>llama.cpp</c> provider and <c>/llama</c> to load, unload and download models.</summary>
public sealed class LlamaExtension : IExtension
{
    IModelView? _models;

    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterClassifierApi(new LlamaClassifyApi());
        tau.RegisterProvider(new LlamaProvider(() => _models?.All ?? []).Definition);
        tau.On<SessionStartEvent>((_, context) => { _models = context.Models; return Task.CompletedTask; });
        tau.RegisterCommand("llama", new CommandDefinition { Description = "Manage llama.cpp router models", Handler = (_, context) => RunAsync(context) });
        return Task.CompletedTask;
    }

    async Task RunAsync(IExtensionCommandContext context)
    {
        if (context.Mode != RunMode.Interactive) { context.UI.Notify("/llama is available in interactive mode", NotifyLevel.Warning); return; }
        if (LlamaProvider.ResolveAuth(context.Credentials.Get(LlamaProvider.Id)) is not { } auth) { context.UI.Notify($"Configure llama.cpp with /login {LlamaProvider.Id}", NotifyLevel.Warning); return; }
        _models ??= context.Models;
        await context.UI.CustomAsync<bool>((theme, done) =>
        {
            var view = new LlamaView(theme, context.UI.RequestRender);
            _ = Task.Run(async () =>
            {
                try { await new Manager(context, view, LlamaProvider.CreateClient(auth)).RunAsync(); }
                catch (Exception e) { context.UI.Notify(e.Message, NotifyLevel.Error); }
                finally { done(true); }
            });
            return view;
        });
    }

    sealed class Manager(IExtensionCommandContext context, LlamaView view, LlamaClient client)
    {
        public async Task RunAsync()
        {
            while (await ReadCatalog() is { } catalog && await view.ShowModelsAsync(client.ServerUrl, catalog) is { } action)
                try
                {
                    if (action.Model is not { } model) await Download();
                    else if (model.IsLoaded) await Unload(model);
                    else if (model.Status == "unloaded") await Load(catalog, model);
                    else context.UI.Notify($"{model.Id} is {model.Status}", NotifyLevel.Warning);
                }
                // A lost connection shows when the catalog is read again.
                catch (Exception e) when (e is not LlamaConnectionException) { context.UI.Notify(e.Message, NotifyLevel.Error); }
                catch (LlamaConnectionException) { }
        }

        async Task<IReadOnlyList<LlamaModel>?> ReadCatalog()
        {
            while (true)
                try { return await Sync(); }
                catch (Exception e) { if (!await view.RetryAsync(client.ServerUrl, e is LlamaConnectionException ? "Could not connect to the server." : e.Message)) return null; }
        }

        /// <summary>Reads the router's state and updates the models that <c>/model</c> offers.</summary>
        async Task<IReadOnlyList<LlamaModel>> Sync()
        {
            var catalog = await client.ListAsync();
            var errors = await context.Models.RefreshAsync([LlamaProvider.Id]);
            return errors.TryGetValue(LlamaProvider.Id, out var error) ? throw new InvalidOperationException(error) : catalog;
        }

        async Task Load(IReadOnlyList<LlamaModel> catalog, LlamaModel target)
        {
            var loaded = catalog.Where(m => m.Id != target.Id && m.IsLoaded).ToList();
            var replace = false;
            if (loaded.Count > 0)
            {
                var choice = await view.SelectAsync($"{loaded.Count} model{(loaded.Count == 1 ? " is" : "s are")} loaded", "Unload all and load", "Keep loaded and load", "Cancel");
                if (choice is null or 2) return;
                replace = choice == 0;
            }
            async Task Restore()
            {
                context.UI.Notify("Restoring previously loaded models");
                foreach (var m in loaded) await client.LoadAndWaitAsync(m.Id, _ => { });
            }
            if (replace) foreach (var m in loaded) await client.UnloadAndWaitAsync(m.Id);
            try
            {
                var (completed, _) = await view.RunWithProgressAsync("Loading model", target.Id, "Stop loading?", (update, ct) => client.LoadAndWaitAsync(target.Id, update, ct), () => client.UnloadAsync(target.Id));
                if (completed) context.UI.Notify($"Loaded {target.Id}");
                else if (replace) await Restore();
            }
            catch (Exception) when (replace)
            {
                try { await Restore(); } catch (Exception) { /* the load error matters more */ }
                throw;
            }
        }

        async Task Unload(LlamaModel model)
        {
            if (!await view.ConfirmAsync("Unload model?", model.Id)) return;
            await client.UnloadAndWaitAsync(model.Id);
            context.UI.Notify($"Unloaded {model.Id}");
        }

        async Task Download()
        {
            var hub = new HuggingFaceClient(HuggingFaceClient.FindToken());
            if (await view.SearchModelsAsync(hub.SearchAsync) is not { } selected) return;
            var colon = selected.IndexOf(':', selected.IndexOf('/') + 1);
            var repository = colon < 0 ? selected : selected[..colon];
            var quantization = colon < 0 ? null : selected[(colon + 1)..];
            view.ShowStatus("Loading model details", repository);
            var details = await hub.DetailsAsync(repository);
            if (details.Gated is { } gated)
            {
                var approval = gated == "manual" ? "Manual approval is required" : "Accept the access terms";
                if (await view.SelectAsync($"Hugging Face access required\n{details.Id}\n\n{approval} at:\nhttps://huggingface.co/{details.Id}\n\nThe llama.cpp server needs HF_TOKEN with access.", "Continue", "Back") != 0) return;
            }
            if (quantization is null && details.Quantizations.Count > 0)
            {
                var options = details.Quantizations.Select(q => string.Join(" · ", new[] { q.Name, q.Size is { } s ? LlamaClient.FormatBytes(s) : null, q.Name == "Q4_K_M" ? "recommended" : null }.OfType<string>())).ToList();
                if (await view.SelectAsync($"Select quantization\n{details.Id}", options) is not { } choice) return;
                quantization = details.Quantizations[choice].Name;
            }
            var model = quantization is null ? details.Id : $"{details.Id}:{quantization}";
            var (completed, _) = await view.RunWithProgressAsync("Downloading model", model, "Stop download?", (update, ct) => client.DownloadAndWaitAsync(model, update, ct), () => client.UnloadAsync(model));
            if (completed) context.UI.Notify($"Downloaded {model}");
        }
    }
}
