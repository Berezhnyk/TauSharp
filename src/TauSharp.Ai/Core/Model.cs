using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TauSharp.Ai;

public enum ThinkingLevel { Off, Minimal, Low, Medium, High, Xhigh, Max }

public class ModelCostRates
{
    public double Input { get; set; }
    public double Output { get; set; }
    public double CacheRead { get; set; }
    public double CacheWrite { get; set; }
}
public sealed class ModelCostTier : ModelCostRates { public long InputTokensAbove { get; set; } }
public sealed class ModelCost : ModelCostRates { public double? ImageOutput { get; set; } public List<ModelCostTier>? Tiers { get; set; } }
public sealed class ModelPromptCache { public double? Short { get; set; } public double? Long { get; set; } }

public sealed record Model
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>Id of the <see cref="IChatApi"/> that speaks this model's protocol.</summary>
    public string Api { get; init; } = "";
    public string Provider { get; init; } = "";
    public string BaseUrl { get; init; } = "";
    /// <summary><c>chat</c>, <c>image</c> or <c>classifier</c>.</summary>
    public string Type { get; init; } = "chat";
    public bool Reasoning { get; init; }
    /// <summary>Provider value per thinking level; null hides a level. <c>xhigh</c> and <c>max</c> are opt-in.</summary>
    public Dictionary<string, string?>? ThinkingLevelMap { get; init; }
    public List<string> Input { get; init; } = ["text"];
    public ModelCost Cost { get; init; } = new();
    public int ContextWindow { get; init; } = 128000;
    public int MaxTokens { get; init; } = 16384;
    public Dictionary<string, string?>? Headers { get; init; }
    /// <summary>Protocol quirks, read by the API adapter through <see cref="Compat"/>.</summary>
    [JsonPropertyName("compat")] public JsonObject? CompatSettings { get; init; }
    public JsonObject? SamplingParams { get; init; }
    public ModelPromptCache? PromptCache { get; init; }
    public JsonObject? InputLimits { get; init; }
    /// <summary>Extra body fields per thinking level, merged over <see cref="SamplingParams"/>.</summary>
    public JsonObject? SamplingParamsByThinkingLevel { get; init; }
    /// <summary>Output modalities of image models.</summary>
    public List<string>? Output { get; init; }
    /// <summary>Second-choice entries, such as duplicates, have a rank above 0 and sort below similar matches.</summary>
    public double? Rank { get; init; }
    /// <summary>Short note shown next to the id in model lists.</summary>
    public string? Label { get; init; }

    [JsonIgnore] public string Key => $"{Provider}/{Id}";
    [JsonIgnore] public bool SupportsImages => Input.Contains("image");

    public bool Compat(string name, bool fallback = false) => CompatSettings.Get(name).Bool() ?? fallback;
    public string? Compat(string name, string? fallback) => CompatSettings.Get(name).Str() ?? fallback;

    [JsonIgnore]
    public IReadOnlyList<ThinkingLevel> SupportedThinkingLevels
    {
        get
        {
            if (!Reasoning) return [ThinkingLevel.Off];
            return Enum.GetValues<ThinkingLevel>().Where(l =>
            {
                string? mapped = null;
                var has = ThinkingLevelMap?.TryGetValue(l.Wire(), out mapped) ?? false;
                if (has && mapped is null) return false;
                return l < ThinkingLevel.Xhigh || has;
            }).ToList();
        }
    }

    public ThinkingLevel Clamp(ThinkingLevel level)
    {
        var ok = SupportedThinkingLevels;
        if (ok.Contains(level)) return level;
        return ok.Where(l => l > level).Cast<ThinkingLevel?>().FirstOrDefault() ?? ok.LastOrDefault();
    }

    /// <summary>The provider's effort value for a level: the mapped value, else the level name.</summary>
    public string Effort(ThinkingLevel level) =>
        ThinkingLevelMap?.GetValueOrDefault(level.Wire()) ?? level.Wire();

    /// <summary>False when the catalog says that thinking cannot be turned off.</summary>
    [JsonIgnore] public bool CanDisableThinking => !(ThinkingLevelMap?.TryGetValue("off", out var v) ?? false) || v is not null;

    public void ApplyCost(Usage u)
    {
        var inputTokens = u.Input + u.CacheRead + u.CacheWrite;
        ModelCostRates r = Cost;
        long matched = -1;
        foreach (var t in Cost.Tiers ?? [])
            if (inputTokens > t.InputTokensAbove && t.InputTokensAbove > matched) { r = t; matched = t.InputTokensAbove; }
        var longWrite = u.CacheWrite1h ?? 0;
        u.Cost.Input = r.Input * u.Input / 1e6;
        u.Cost.Output = r.Output * u.Output / 1e6;
        u.Cost.CacheRead = r.CacheRead * u.CacheRead / 1e6;
        // One-hour cache writes are billed at twice the input rate.
        u.Cost.CacheWrite = (r.CacheWrite * (u.CacheWrite - longWrite) + r.Input * 2 * longWrite) / 1e6;
        if (u.Cost.TotalFromProvider != true) u.Cost.Total = u.Cost.Input + u.Cost.Output + u.Cost.CacheRead + u.Cost.CacheWrite;
    }
}

public static class ThinkingLevels
{
    public static string Wire(this ThinkingLevel l) => l.ToString().ToLowerInvariant();
    public static bool TryParse(string? s, out ThinkingLevel level) =>
        Enum.TryParse(s, true, out level) && !char.IsDigit(s![0]) && Enum.IsDefined(level);

    public static readonly IReadOnlyDictionary<ThinkingLevel, int> DefaultBudgets = new Dictionary<ThinkingLevel, int>
    { [ThinkingLevel.Minimal] = 1024, [ThinkingLevel.Low] = 2048, [ThinkingLevel.Medium] = 8192, [ThinkingLevel.High] = 16384 };

    public static int Budget(ThinkingLevel level, IReadOnlyDictionary<ThinkingLevel, int>? custom)
    {
        var l = level > ThinkingLevel.High ? ThinkingLevel.High : level;
        return custom is not null && custom.TryGetValue(l, out var v) ? v : DefaultBudgets.GetValueOrDefault(l);
    }
}
