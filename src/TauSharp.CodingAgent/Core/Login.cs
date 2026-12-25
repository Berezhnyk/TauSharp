using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>Signs in to a provider and stores the credentials.</summary>
public static class Login
{
    /// <param name="apiKey">Ask for a key even when the provider has an account sign-in.</param>
    public static async Task RunAsync(ModelRegistry models, string provider, bool apiKey, ILoginInteraction ui, CancellationToken ct)
    {
        Credential c;
        if (!apiKey && models.GetOAuth(provider) is { } flow) c = await flow.LoginAsync(ui, ct);
        else
        {
            var p = models.GetProvider(provider);
            var env = new Dictionary<string, string>();
            if (p?.LocalServer is { } server)
            {
                var current = server.ResolveUrl(models.Credentials.Get(provider));
                var url = (await ui.PromptAsync(new(LoginPromptKind.Text, $"Address of {models.ProviderName(provider)}", current), ct)).Trim();
                if (url.Length == 0) url = current ?? throw new InvalidOperationException("No address entered");
                env[server.UrlVariable] = LocalServerInfo.NormalizeUrl(url);
            }
            foreach (var s in p?.RequiredSettings ?? [])
                if (Environment.GetEnvironmentVariable(s.Variable) is null) env[s.Variable] = (await ui.PromptAsync(new(LoginPromptKind.Text, s.Prompt), ct)).Trim() is { Length: > 0 } v ? v : throw new InvalidOperationException($"{s.Prompt} is required");
            var key = (await ui.PromptAsync(new(LoginPromptKind.Secret, $"API key for {models.ProviderName(provider)}" + (p?.LocalServer is null ? "" : " (leave empty if it needs none)")), ct)).Trim();
            // Some providers work without a key, such as a local server.
            if (key.Length == 0 && p?.ResolveAuth is null) throw new InvalidOperationException("No key entered");
            c = Credential.ApiKey(key, env.Count > 0 ? env : null);
        }
        await models.Credentials.ModifyAsync(provider, _ => Task.FromResult<Credential?>(c), ct);
    }
}

/// <summary>Turns single resources on and off in settings.</summary>
public static class ResourceSwitch
{
    public static void Set(Settings settings, SettingsScope scope, string builtIn, bool enabled) => Change(settings, scope, "extensions", builtIn, enabled);

    public static void Set(Settings settings, SettingsScope scope, ResourceItem item, bool enabled)
    {
        var rel = Path.GetRelativePath(item.BaseDir, item.Path).Replace('\\', '/');
        if (item.Source.Package is not { } package) { Change(settings, scope, item.Kind, Path.IsPathRooted(rel) || rel.StartsWith("..") ? item.Path : rel, enabled); return; }
        // A package entry becomes an object with filters.
        var list = settings.Snapshot(scope)["packages"] as System.Text.Json.Nodes.JsonArray ?? [];
        var i = list.ToList().FindIndex(n => (n.Str() ?? n.Get("source").Str()) == package);
        var entry = i >= 0 ? list[i] is System.Text.Json.Nodes.JsonObject o ? (System.Text.Json.Nodes.JsonObject)o.DeepClone() : new() { ["source"] = package } : new() { ["source"] = package, ["autoload"] = false };
        var filters = (entry[item.Kind] as System.Text.Json.Nodes.JsonArray)?.Select(x => x.Str()!).Where(x => x[1..] != rel).ToList() ?? [];
        filters.Add((enabled ? "+" : "-") + rel);
        entry[item.Kind] = Json.ToNode(filters);
        if (i >= 0) list[i] = entry; else list.Add(entry);
        settings.Set("packages", list.DeepClone(), scope);
    }

    static void Change(Settings settings, SettingsScope scope, string kind, string name, bool enabled)
    {
        var list = (settings.Snapshot(scope)[kind] as System.Text.Json.Nodes.JsonArray)?.Select(x => x.Str()!).Where(x => x != "+" + name && x != "-" + name).ToList() ?? [];
        if (!enabled) list.Add("-" + name); else if (!name.StartsWith("builtin:")) list.Add("+" + name);
        settings.Set(kind, list.Count > 0 ? Json.ToNode(list) : null, scope);
    }
}
