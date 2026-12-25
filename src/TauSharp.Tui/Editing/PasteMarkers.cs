using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <summary>
/// Long pasted texts. The editor shows a marker such as <c>[paste #1 +123 lines]</c> for each, which the cursor treats as one character.
/// Immutable, so that undo can keep it.
/// </summary>
internal sealed partial record PasteMarkers(ImmutableDictionary<int, string> Texts, int LastId)
{
    private const int MaxLines = 10, MaxCharacters = 1000;

    public static PasteMarkers Empty { get; } = new(ImmutableDictionary<int, string>.Empty, 0);

    [GeneratedRegex(@"\[paste #(\d+)( (?:\+\d+ lines|\d+ chars))?\]")]
    private static partial Regex Marker { get; }

    private IEnumerable<Match> Find(string text) =>
        Texts.IsEmpty || !text.Contains("[paste #", StringComparison.Ordinal) ? [] : Marker.Matches(text).Where(match => Id(match) is { } id && Texts.ContainsKey(id));

    private static int? Id(Match match) => int.TryParse(match.Groups[1].ValueSpan, out var id) ? id : null;

    /// <summary>Whether the text is a marker and nothing else.</summary>
    public bool IsMarker(string text) => text.StartsWith("[paste #", StringComparison.Ordinal) && Find(text).FirstOrDefault() is { Index: 0 } match && match.Length == text.Length;

    /// <summary>Stores a long text. Returns its marker, or null for a text that is short enough to show.</summary>
    public (PasteMarkers Pastes, string Marker)? Add(string text)
    {
        var lines = text.Count(c => c == '\n') + 1;
        if (lines <= MaxLines && text.Length <= MaxCharacters) return null;
        var id = LastId + 1;
        return (new(Texts.Add(id, text), id), lines > MaxLines ? $"[paste #{id} +{lines} lines]" : $"[paste #{id} {text.Length} chars]");
    }

    /// <summary>Forgets a paste. The ones after it move up one number, also in the text.</summary>
    public (PasteMarkers Pastes, Func<string, string> Renumber) Remove(string marker)
    {
        var removed = Id(Marker.Match(marker))!.Value;
        var texts = Texts.Remove(removed).ToImmutableDictionary(item => item.Key > removed ? item.Key - 1 : item.Key, item => item.Value);
        return (new(texts, LastId - 1), text => Marker.Replace(text, match => Id(match) is { } id && id > removed && Texts.ContainsKey(id) ? $"[paste #{id - 1}{match.Groups[2].Value}]" : match.Value));
    }

    public string Expand(string text) => Texts.IsEmpty ? text : Marker.Replace(text, match => Id(match) is { } id && Texts.TryGetValue(id, out var pasted) ? pasted : match.Value);

    /// <summary>Splits a text with a function, but keeps markers whole.</summary>
    public IEnumerable<T> Split<T>(string text, Func<string, IEnumerable<T>> split, Func<string, T> createMarker)
    {
        var start = 0;
        foreach (var match in Find(text))
        {
            foreach (var part in split(text[start..match.Index])) yield return part;
            yield return createMarker(match.Value);
            start = match.Index + match.Length;
        }
        foreach (var part in split(start == 0 ? text : text[start..])) yield return part;
    }

    public IEnumerable<string> Graphemes(string text) => Split(text, Tui.Graphemes.Enumerate, marker => marker);
}
