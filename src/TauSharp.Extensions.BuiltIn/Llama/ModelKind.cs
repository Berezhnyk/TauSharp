namespace TauSharp.Extensions.BuiltIn.Llama;

/// <summary>
/// A router model with where it comes from. A cache entry from a repository that a preset loads is a second entry for the preset's files:
/// the same model without the preset's settings, or its draft model.
/// </summary>
/// <param name="Rank">0 for presets and own model files, 1 for downloads, 2 and 3 for a preset's second entries.</param>
sealed record CatalogEntry(LlamaModel Model, int Rank, string? Label)
{
    /// <summary>Classifies a whole catalog, keeping its order.</summary>
    public static List<CatalogEntry> Classify(IReadOnlyList<LlamaModel> catalog)
    {
        // The router renders each preset option under its long flag name.
        List<(string Preset, string Repo)> Repos(string flag) => catalog.Where(m => m.Source == "preset")
            .SelectMany(m => m.Args.Zip(m.Args.Skip(1)).Where(a => a.First == flag).Select(a => (m.Id, a.Second.ToLowerInvariant()))).ToList();
        var repos = Repos("--hf-repo");
        var drafts = Repos("--hf-repo-draft");
        return catalog.Select(m =>
        {
            switch (m.Source)
            {
                case "preset": return new CatalogEntry(m, 0, "preset");
                case "models_dir": return new(m, 0, "models-dir");
                case "cache":
                    if (repos.FirstOrDefault(r => IsFrom(m.Id, r.Repo)).Preset is { } preset) return new(m, 2, $"hf cache · same repo as {preset}");
                    if (drafts.FirstOrDefault(r => IsFrom(m.Id, r.Repo)).Preset is { } main) return new(m, 3, $"hf cache · draft for {main}");
                    return new(m, 1, "hf cache");
                default: return new(m, 0, null);
            }
        }).ToList();
    }

    // Cache ids are owner/name:tag. A preset without a tag lets llama.cpp pick one, so every cached tag of the repository counts.
    static bool IsFrom(string id, string repo) => repo.Contains(':') ? id.Equals(repo, StringComparison.OrdinalIgnoreCase) : id.StartsWith(repo + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>Loaded models first, then by rank, then by id.</summary>
    public static List<CatalogEntry> Sorted(IEnumerable<CatalogEntry> entries) => entries.OrderByDescending(e => e.Model.IsLoaded).ThenBy(e => e.Rank)
        .ThenBy(e => e.Model.Id, StringComparer.InvariantCultureIgnoreCase).ThenBy(e => e.Model.Id, StringComparer.Ordinal).ToList();
}
