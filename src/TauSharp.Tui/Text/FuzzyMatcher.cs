using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <param name="Score">Lower is better.</param>
public readonly record struct FuzzyMatch(bool Matches, double Score);

/// <summary>Matches when all characters of the query appear in order, not necessarily next to each other.</summary>
public static partial class FuzzyMatcher
{
    [GeneratedRegex("^(?:([a-z]+)([0-9]+)|([0-9]+)([a-z]+))$")]
    private static partial Regex LettersAndDigits { get; }

    [GeneratedRegex("^(?:[a-z]{2,}|[0-9]{2,})")]
    private static partial Regex Anchor { get; }

    public static FuzzyMatch Match(string query, string text)
    {
        query = query.ToLowerInvariant();
        text = text.ToLowerInvariant();
        var primary = MatchQuery(query, text);

        // "55opus" should also find "opus-5-5", at a small cost.
        var parts = LettersAndDigits.Match(query);
        if (!parts.Success) return primary;
        var swapped = MatchQuery(parts.Groups[2].Value + parts.Groups[1].Value + parts.Groups[4].Value + parts.Groups[3].Value, text);
        if (!swapped.Matches) return primary;
        var swappedScore = swapped.Score + 5;
        return primary.Matches && primary.Score <= swappedScore ? primary : new(true, swappedScore);
    }

    private static FuzzyMatch MatchQuery(string query, string text)
    {
        if (query.Length == 0) return new(true, 0);
        if (query.Length > text.Length) return default;
        Span<int> positions = query.Length <= 128 ? stackalloc int[query.Length] : new int[query.Length];
        if (!Align(query, text, 0, positions)) return default;
        var score = ScorePositions(text, positions);

        // The greedy alignment can scatter the query over an earlier, unrelated part of the text, as "opus" does in
        // "openrouter/claude-opus". So also align from every occurrence of the query's leading run of letters or digits.
        var anchorMatch = Anchor.Match(query);
        var anchor = anchorMatch.Success ? anchorMatch.Value : query;
        for (var start = IndexOf(text, anchor, positions[0] + 1); start >= 0; start = IndexOf(text, anchor, start + 1))
        {
            if (!Align(query, text, start, positions)) break;
            score = Math.Min(score, ScorePositions(text, positions));
        }
        return new(true, query == text ? score - 100 : score);
    }

    private static int IndexOf(string text, string value, int start) => start > text.Length ? -1 : text.IndexOf(value, start, StringComparison.Ordinal);

    private static bool Align(string query, string text, int start, Span<int> positions)
    {
        for (var i = 0; i < query.Length; i++)
        {
            var found = start >= text.Length ? -1 : text.IndexOf(query[i], start);
            if (found < 0) return false;
            positions[i] = found;
            start = found + 1;
        }
        return true;
    }

    private static double ScorePositions(string text, ReadOnlySpan<int> positions)
    {
        double score = 0;
        int last = -1, consecutive = 0;
        foreach (var i in positions)
        {
            if (last == i - 1) score -= ++consecutive * 5;
            else
            {
                consecutive = 0;
                if (last >= 0) score += (i - last - 1) * 2;
            }
            if (i == 0 || text[i - 1] is '-' or '_' or '.' or '/' or ':' || AnsiText.IsWhitespace(text[i - 1])) score -= 10;
            score += i * 0.1;
            last = i;
        }
        return score;
    }

    /// <summary>
    /// Keeps the items that match every part of the query (separated by spaces or slashes), best first.
    /// </summary>
    /// <param name="penalty">Adds to an item's score, which moves it down among similar matches without hiding it.</param>
    public static IReadOnlyList<T> Filter<T>(IReadOnlyList<T> items, string query, Func<T, string> getText, Func<T, double>? penalty = null)
    {
        var tokens = query.Split([' ', '\t', '\n', '\r', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return items;
        var results = new List<(T Item, double Score)>();
        foreach (var item in items)
        {
            var text = getText(item);
            double total = 0;
            var matches = true;
            foreach (var token in tokens)
            {
                var match = Match(token, text);
                if (!match.Matches) { matches = false; break; }
                total += match.Score;
            }
            if (matches) results.Add((item, total + (penalty?.Invoke(item) ?? 0)));
        }
        return results.OrderBy(result => result.Score).Select(result => result.Item).ToList();
    }
}
