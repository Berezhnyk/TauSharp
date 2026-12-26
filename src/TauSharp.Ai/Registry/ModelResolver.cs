using System.Text.RegularExpressions;

namespace TauSharp.Ai;

public sealed record ScopedModel(Model Model, ThinkingLevel? Thinking = null);
/// <param name="Candidates">Set when the text matches several providers equally well.</param>
public sealed record ModelMatch(Model? Model, ThinkingLevel? Thinking = null, string? Warning = null, IReadOnlyList<Model>? Candidates = null);

/// <summary>Finds models from user input such as <c>sonnet</c>, <c>openai/gpt-6.2-sol:high</c> or <c>anthropic/*</c>.</summary>
public static class ModelResolver
{
    /// <param name="usable">Whether a provider has credentials; only breaks ties between providers.</param>
    /// <param name="lenient">Drop an invalid <c>:suffix</c> with a warning instead of failing.</param>
    public static ModelMatch Match(string text, IReadOnlyList<Model> models, Func<string, bool> usable, string? provider = null, bool fuzzy = true, bool suffixes = true, bool lenient = false)
    {
        text = text.Trim();
        if (text.Length == 0) return new(null);
        var pool = provider is null ? models : models.Where(m => m.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)).ToList();
        return Resolve(text);

        ModelMatch Resolve(string t)
        {
            if (Reference(t) is { } r) return r;
            if (fuzzy && Fuzzy(Substring(t, pool)) is { } f) return f;
            if (!suffixes || t.LastIndexOf(':') is var colon && colon <= 0) return new(null);
            var suffix = t[(colon + 1)..];
            if (ThinkingLevels.TryParse(suffix, out var level))
            {
                var inner = Resolve(t[..colon]);
                return inner with { Thinking = inner.Warning is null ? level : null };
            }
            if (!lenient) return new(null);
            var loose = Resolve(t[..colon]);
            return loose.Model is null && loose.Candidates is null ? loose : loose with { Thinking = null, Warning = $"Invalid thinking level \"{suffix}\" in pattern \"{t}\". Using default instead." };
        }

        ModelMatch? Reference(string t)
        {
            var raw = pool.Where(m => m.Id.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
            Model? named = null;
            if (SplitProvider(t, pool) is { } s)
            {
                var own = pool.Where(m => m.Provider == s.Provider).ToList();
                named = own.FirstOrDefault(m => m.Id.Equals(s.Tail, StringComparison.OrdinalIgnoreCase)) ?? raw.FirstOrDefault(m => m.Provider == s.Provider)
                    ?? (fuzzy ? Best(Substring(s.Tail, own)) : null);
            }
            var others = raw.Where(m => m != named).ToList();
            var all = named is null ? others : [named, .. others];
            if (all.Count == 0) return null;
            if (all.Select(m => m.Provider).Distinct().Count() == 1 || named is not null && usable(named.Provider)) return new(all[0]);
            var ready = others.Where(m => usable(m.Provider)).ToList();
            if (ready.Count == 1) return new(ready[0]);
            if (ready.Count == 0 && named is not null) return new(named);
            return new(null, Candidates: all);
        }

        ModelMatch? Fuzzy(List<Model> matches)
        {
            if (matches.Count == 0) return null;
            var ready = matches.Where(m => usable(m.Provider)).ToList();
            var from = ready.Count > 0 ? ready : matches;
            var best = Best(from)!;
            var tied = from.Where(m => m.Id == best.Id).ToList();
            return tied.Select(m => m.Provider).Distinct().Count() == 1 ? new(best) : new(null, Candidates: tied);
        }
    }

    static List<Model> Substring(string t, IEnumerable<Model> models) =>
        models.Where(m => m.Id.Contains(t, StringComparison.OrdinalIgnoreCase) || m.Name.Contains(t, StringComparison.OrdinalIgnoreCase)).ToList();

    // Undated aliases beat dated versions; then the highest id wins.
    static Model? Best(IReadOnlyList<Model> matches)
    {
        if (matches.Count == 0) return null;
        var rank = matches.Min(m => m.Rank ?? 0);
        var top = matches.Where(m => (m.Rank ?? 0) == rank).ToList();
        var aliases = top.Where(m => m.Id.EndsWith("-latest") || !Regex.IsMatch(m.Id, @"-\d{8}$")).ToList();
        return (aliases.Count > 0 ? aliases : top).OrderByDescending(m => m.Id, StringComparer.OrdinalIgnoreCase).First();
    }

    static (string Provider, string Tail)? SplitProvider(string t, IEnumerable<Model> models)
    {
        var p = models.Select(m => m.Provider).Distinct().Where(p => t.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase) && t.Length > p.Length + 1).MaxBy(p => p.Length);
        return p is null ? null : (p, t[(p.Length + 1)..].Trim());
    }

    /// <summary>The model that <c>provider/id</c> names in full. Finds what <see cref="Match"/> would, but reads the list of one provider only.</summary>
    static Model? Exact(ModelRegistry registry, string text, string? provider)
    {
        foreach (var p in registry.ProviderIds.Where(p => text.Length > p.Length + 1 && text.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)).OrderByDescending(p => p.Length))
        {
            if (provider is not null && !p.Equals(provider, StringComparison.OrdinalIgnoreCase)) return null;
            var own = registry.GetModels(p).Where(m => m.Type == "chat").ToList();
            if (own.Count == 0) continue;
            var tail = text[(p.Length + 1)..].Trim();
            return own.FirstOrDefault(m => m.Provider == p && m.Id.Equals(tail, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    /// <summary>Resolves <c>--provider</c>, <c>--model</c> and <c>--thinking</c>. An unknown id of a known provider becomes a custom model.</summary>
    public static (Model? Model, ThinkingLevel? Thinking, string? Warning, string? Error) ForCommandLine(ModelRegistry registry, string model, string? provider, ThinkingLevel? thinking, bool inlineKey)
    {
        if (Exact(registry, model.Trim(), provider) is { } exact && (provider is not null || !inlineKey && registry.HasAuth(exact.Provider))) return (exact, null, null, null);
        var models = registry.All;
        if (provider is not null && !models.Any(m => m.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)))
            return (null, null, null, $"Unknown provider \"{provider}\". Use --list-models to see available providers and models.");
        var r = Match(model, models, p => !inlineKey && registry.HasAuth(p), provider);
        if (r.Model is not null) return (r.Model, r.Thinking, r.Warning, null);
        if (r.Candidates is { } c)
            return (null, null, null, $"Model \"{model}\" is ambiguous across providers: {string.Join(", ", c.Select(m => m.Key).Order())}. Use --provider or provider/model.");
        var split = provider is null ? SplitProvider(model, models) : (models.First(m => m.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)).Provider, SplitProvider(model, models) is { } s && s.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase) ? s.Tail : model);
        if (split is not { } target) return (null, null, null, $"Model \"{model}\" not found. Use --list-models to see available models.");
        var id = target.Tail;
        ThinkingLevel? level = null;
        if (thinking is null && id.LastIndexOf(':') is > 0 and var colon && ThinkingLevels.TryParse(id[(colon + 1)..], out var l)) { level = l; id = id[..colon]; }
        var own = models.Where(m => m.Provider == target.Provider).ToList();
        var template = own.FirstOrDefault(m => m.Id == registry.GetProvider(target.Provider)?.DefaultModel) ?? own[0];
        var custom = template with { Id = id, Name = id, Reasoning = template.Reasoning || (thinking ?? level) is > ThinkingLevel.Off };
        return (custom, level, $"Model \"{id}\" not found for provider \"{target.Provider}\". Using it as a custom model id.", null);
    }

    /// <summary>Resolves the patterns of <c>--models</c> or <c>enabledModels</c>.</summary>
    public static (List<ScopedModel> Models, List<string> Warnings) Scope(IEnumerable<string> patterns, IReadOnlyList<Model> models)
    {
        var result = new List<ScopedModel>();
        var warnings = new List<string>();
        void Add(IEnumerable<Model> found, ThinkingLevel? t) { foreach (var m in found) if (!result.Any(r => r.Model.Key == m.Key)) result.Add(new(m, t)); }
        void Ambiguous(string p, IEnumerable<Model> c) => warnings.Add($"Pattern \"{p}\" matches several providers: {string.Join(", ", c.Select(m => m.Provider).Distinct().Order())}. Use provider/id to choose one.");
        foreach (var pattern in patterns.Select(p => p.Trim()).Where(p => p.Length > 0))
        {
            if (pattern.IndexOfAny(['*', '?', '[']) >= 0)
            {
                var glob = pattern; ThinkingLevel? level = null;
                if (pattern.LastIndexOf(':') is > 0 and var c && ThinkingLevels.TryParse(pattern[(c + 1)..], out var l)) { level = l; glob = pattern[..c]; }
                var exact = Match(glob, models, _ => true, fuzzy: false, suffixes: false);
                if (exact.Model is not null) { Add([exact.Model], level); continue; }
                var rx = Glob(glob);
                var hits = models.Where(m => rx.IsMatch(m.Key) || rx.IsMatch(m.Id)).ToList();
                if (hits.Count == 0) warnings.Add($"No models match pattern \"{pattern}\"");
                Add(hits, level);
                continue;
            }
            var r = Match(pattern, models, _ => true, lenient: true);
            if (r.Warning is not null) warnings.Add(r.Warning);
            if (r.Model is not null) Add([r.Model], r.Thinking);
            else if (r.Candidates is { } many) { Ambiguous(pattern, many); Add(many, r.Thinking); }
            else warnings.Add($"No models match pattern \"{pattern}\"");
        }
        return (result, warnings);
    }

    // "*" stays within one path segment, "**" does not.
    static Regex Glob(string g)
    {
        var s = Regex.Escape(g).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace("\u0001", ".*").Replace(@"\?", "[^/]").Replace(@"\[", "[").Replace("[!", "[^");
        try { return new Regex("^" + s + "$", RegexOptions.IgnoreCase); } catch (ArgumentException) { return new Regex("^" + Regex.Escape(g) + "$", RegexOptions.IgnoreCase); }
    }

    /// <summary>The model to start with when neither the command line nor the session names one.</summary>
    public static Model? Default(ModelRegistry registry, string? provider, string? id)
    {
        if (provider is not null && id is not null && registry.HasAuth(provider) && registry.Find(provider, id) is { } saved) return saved;
        var ready = registry.ProviderIds.Where(registry.HasAuth).ToList();
        foreach (var p in ready) if (registry.GetProvider(p)?.DefaultModel is { } d && registry.Find(p, d) is { } m) return m;
        return ready.SelectMany(registry.GetModels).FirstOrDefault(m => m.Type == "chat");
    }
}
