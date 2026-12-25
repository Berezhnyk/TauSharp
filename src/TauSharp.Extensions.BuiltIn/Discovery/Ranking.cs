using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;

namespace TauSharp.Extensions.BuiltIn.Discovery;

/// <param name="Text">Description and parameter names and descriptions, without the name.</param>
/// <param name="NamespaceText">Name, description and instructions of the tool's namespace. Leave it out when all documents share one.</param>
sealed record SearchDocument(string Name, string Text, string? NamespaceText = null);

/// <summary>
/// Okapi BM25 over a tool's text, with name and namespace as separate fields. A tool that matches more query terms ranks above
/// one that matches fewer; a term in the name beats any number of mentions in the text; a query that is a tool's name puts it first.
/// </summary>
static partial class Ranking
{
    const double K1 = 1.2, B = 0.75, NameWeight = 3, NamespaceWeight = 0.5;
    static readonly HashSet<string> StopWords = ["a", "an", "and", "are", "as", "at", "be", "by", "for", "from", "in", "is", "it", "of", "on", "or", "that", "the", "this", "to", "with"];

    sealed record Indexed(string Name, HashSet<string> NameTerms, HashSet<string> LocalName, Dictionary<string, int> Counts, int Length, HashSet<string> NamespaceTerms);

    /// <summary>Indexes of the best matches, best first; ties keep document order.</summary>
    public static List<int> Rank(string query, IReadOnlyList<SearchDocument> documents, int limit)
    {
        var terms = Tokenize(query).Distinct().ToList();
        if (terms.Count == 0 || documents.Count == 0 || limit <= 0) return [];
        var indexed = documents.Select(Index).ToList();
        var average = indexed.Average(d => d.Length) is > 0 and var a ? a : 1;
        var idf = terms.ToDictionary(t => t, t =>
        {
            var frequency = indexed.Count(d => d.NameTerms.Contains(t) || d.Counts.ContainsKey(t) || d.NamespaceTerms.Contains(t));
            return Math.Log(1 + (indexed.Count - frequency + 0.5) / (frequency + 0.5));
        });
        var fullNameBonus = terms.Sum(t => idf[t]);
        var exactQuery = Normalize(query);
        var matches = new List<(int Index, double Score, int Covered, bool Exact)>();
        for (var i = 0; i < indexed.Count; i++)
        {
            var d = indexed[i];
            var norm = K1 * (1 - B + B * d.Length / average);
            double score = 0;
            var covered = 0;
            foreach (var t in terms)
            {
                var count = d.Counts.GetValueOrDefault(t);
                var weight = (d.NameTerms.Contains(t) ? NameWeight : 0) + (d.NamespaceTerms.Contains(t) ? NamespaceWeight : 0) + count * (K1 + 1) / (count + norm);
                if (weight > 0) covered++;
                score += idf[t] * weight;
            }
            if (score == 0) continue;
            if (d.LocalName.Count > 0 && d.LocalName.IsSubsetOf(terms)) score += fullNameBonus;
            var name = Normalize(d.Name);
            matches.Add((i, score, covered, name == exactQuery || name.EndsWith("__" + exactQuery, StringComparison.Ordinal)));
        }
        return matches.OrderByDescending(m => m.Exact).ThenByDescending(m => m.Covered).ThenByDescending(m => m.Score).Take(limit).Select(m => m.Index).ToList();
    }

    static Indexed Index(SearchDocument d)
    {
        var counts = new Dictionary<string, int>();
        foreach (var t in Tokenize(d.Text)) counts[t] = counts.GetValueOrDefault(t) + 1;
        return new(d.Name, [.. Tokenize(d.Name)], [.. Tokenize(d.Name.Split("__")[^1])], counts, counts.Values.Sum(), [.. Tokenize(d.NamespaceText ?? "")]);
    }

    [GeneratedRegex("([a-z0-9])([A-Z])")] private static partial Regex LowerUpper();
    [GeneratedRegex("([A-Z]+)([A-Z][a-z])")] private static partial Regex AcronymWord();
    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}]+")] private static partial Regex Separators();
    [GeneratedRegex("(ches|shes|sses|xes|zes)$")] private static partial Regex EsPlural();

    /// <summary>Words with identifier boundaries, without English stop words and plural endings.</summary>
    public static List<string> Tokenize(string text)
    {
        var normalized = AcronymWord().Replace(LowerUpper().Replace(text.Normalize(NormalizationForm.FormC), "$1 $2"), "$1 $2").ToLowerInvariant();
        return Separators().Replace(normalized, " ").Split(' ', StringSplitOptions.RemoveEmptyEntries).SelectMany(Segment)
            .Where(w => !StopWords.Contains(w)).Select(w => w.All(char.IsAsciiLetterOrDigit) ? Stem(w) : w).ToList();
    }

    // .NET has no word segmenter, so scripts written without spaces are matched by pairs of neighboring characters.
    static IEnumerable<string> Segment(string word)
    {
        if (!word.Any(Unspaced)) { yield return word; yield break; }
        for (var i = 0; i < word.Length;)
        {
            var start = i;
            var unspaced = Unspaced(word[i]);
            while (i < word.Length && Unspaced(word[i]) == unspaced) i++;
            if (!unspaced || i - start <= 2) { yield return word[start..i]; continue; }
            for (var j = start; j < i - 1; j++) yield return word[j..(j + 2)];
        }
    }

    static bool Unspaced(char c) => c is >= '\u0E00' and <= '\u0EFF' or >= '\u1000' and <= '\u109F' or >= '\u1780' and <= '\u17FF'
        or >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF' or >= '\uD840' and <= '\uD8BF' or >= '\uDC00' and <= '\uDFFF' or >= '\uF900' and <= '\uFAFF';

    static string Stem(string t) =>
        t.Length > 4 && t.EndsWith("ies", StringComparison.Ordinal) ? t[..^3] + "y"
        : t.Length > 4 && EsPlural().IsMatch(t) ? t[..^2]
        : t.Length > 3 && t[^1] == 's' && t[^2] != 's' ? t[..^1] : t;

    static string Normalize(string name) => string.Concat(name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' ? c : '_'));

    /// <summary>The description of a tool and the names and descriptions of its parameters, following local references once each.</summary>
    public static string SearchText(ToolDeclaration tool)
    {
        var parts = new List<string> { tool.Description ?? "" };
        var seen = new HashSet<JsonNode>(ReferenceEqualityComparer.Instance);
        if (tool.Input is { } input) { seen.Add(input); Collect(input, input, parts, seen); }
        return string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    static void Collect(JsonNode? node, JsonNode root, List<string> parts, HashSet<JsonNode> seen)
    {
        if (node is not JsonObject s) return;
        if (s["$ref"].Str() is { } r && Declarations.ResolveRef(r, root) is JsonObject target && seen.Add(target)) Collect(target, root, parts, seen);
        if (s["description"].Str() is { } d) parts.Add(d);
        foreach (var (name, property) in s["properties"] as JsonObject ?? []) { parts.Add(name); Collect(property, root, parts, seen); }
        Collect(s["items"], root, parts, seen);
        foreach (var key in (string[])["anyOf", "oneOf", "allOf"])
            foreach (var variant in s[key] as JsonArray ?? []) Collect(variant, root, parts, seen);
    }
}
