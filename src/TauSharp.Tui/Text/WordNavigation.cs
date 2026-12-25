using System.Buffers;
using System.Globalization;
using System.Text;

namespace TauSharp.Tui;

/// <summary>A piece of text between two word boundaries.</summary>
public readonly record struct WordSegment(string Text, bool IsWordLike);

/// <summary>Finds where the cursor lands when it moves by a word.</summary>
public static class WordNavigation
{
    private static readonly SearchValues<char> Punctuation = SearchValues.Create("(){}[]<>.,;:'\"!?+-=*/\\|&%^$#@~`");

    internal static bool IsPunctuation(char c) => Punctuation.Contains(c);

    private enum Kind { Word, Hangul, Han, Katakana, Space, Other }

    /// <summary>
    /// Splits text into words, runs of spaces and single other characters, close to the word boundaries of Unicode.
    /// Chinese has no spaces and this library ships no dictionary, so runs of ideographs are cut into pairs, the most common word length.
    /// </summary>
    public static List<WordSegment> Segment(string text)
    {
        var result = new List<WordSegment>();
        for (var i = 0; i < text.Length;)
        {
            var length = Graphemes.NextLength(text.AsSpan(i));
            var kind = Classify(text.AsSpan(i, length));
            var end = i + length;
            var count = 1;
            while (end < text.Length && kind != Kind.Other)
            {
                var next = Graphemes.NextLength(text.AsSpan(end));
                var nextKind = Classify(text.AsSpan(end, next));
                if (nextKind == kind && !(kind == Kind.Han && count == 2)) { end += next; count++; continue; }
                // Letters around an apostrophe or full stop, and digits around a separator, stay together: don't, foo.bar, 3.14.
                if (kind == Kind.Word && next == 1 && end + 1 < text.Length && JoinsWord(text[end - 1], text[end], text[end + 1])) { end++; continue; }
                break;
            }
            result.Add(new(text[i..end], kind is Kind.Word or Kind.Hangul or Kind.Han or Kind.Katakana));
            i = end;
        }
        return result;
    }

    private static bool JoinsWord(char before, char c, char after) =>
        c is '.' or '\'' or '\u2019' && (char.IsLetter(before) && char.IsLetter(after) || char.IsDigit(before) && char.IsDigit(after))
        || c is ':' or '\u00b7' && char.IsLetter(before) && char.IsLetter(after)
        || c is ',' or ';' && char.IsDigit(before) && char.IsDigit(after);

    private static Kind Classify(ReadOnlySpan<char> grapheme)
    {
        if (AnsiText.IsWhitespace(grapheme[0])) return Kind.Space;
        if (Rune.DecodeFromUtf16(grapheme, out var rune, out _) != OperationStatus.Done) return Kind.Other;
        if (rune.Value == '_') return Kind.Word;
        if (UnicodeRanges.IsIdeographic(rune.Value) || rune.Value is >= 0x3041 and <= 0x309f) return Kind.Han;
        if (rune.Value is >= 0x30a1 and <= 0x30ff) return Kind.Katakana;
        if (rune.Value is >= 0xac00 and <= 0xd7ff or >= 0x1100 and <= 0x11ff or >= 0x3130 and <= 0x318f) return Kind.Hangul;
        return Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.LetterNumber or UnicodeCategory.ConnectorPunctuation
            ? Kind.Word : Kind.Other;
    }

    private static bool IsSpace(WordSegment segment) => segment.Text.Length > 0 && AnsiText.IsWhitespace(segment.Text[0]);

    /// <summary>The position one word before <paramref name="cursor"/>.</summary>
    /// <param name="segment">Replaces <see cref="Segment"/>.</param>
    /// <param name="isAtomic">Marks segments that the cursor never enters, such as paste markers.</param>
    public static int FindBackward(string text, int cursor, Func<string, IEnumerable<WordSegment>>? segment = null, Func<string, bool>? isAtomic = null)
    {
        if (cursor <= 0) return 0;
        var segments = (segment ?? Segment)(text[..cursor]).ToList();
        var i = segments.Count - 1;
        bool Atomic(int index) => isAtomic?.Invoke(segments[index].Text) == true;
        for (; i >= 0 && !Atomic(i) && IsSpace(segments[i]); i--) cursor -= segments[i].Text.Length;
        if (i < 0) return cursor;

        var last = segments[i].Text;
        if (Atomic(i)) return cursor - last.Length;
        if (segments[i].IsWordLike) return cursor - (last.Length - 1 - last.AsSpan().LastIndexOfAny(Punctuation));
        for (; i >= 0 && !Atomic(i) && !segments[i].IsWordLike && !IsSpace(segments[i]); i--) cursor -= segments[i].Text.Length;
        return cursor;
    }

    /// <summary>The position one word after <paramref name="cursor"/>. The parameters are those of <see cref="FindBackward"/>.</summary>
    public static int FindForward(string text, int cursor, Func<string, IEnumerable<WordSegment>>? segment = null, Func<string, bool>? isAtomic = null)
    {
        if (cursor >= text.Length) return text.Length;
        var segments = (segment ?? Segment)(text[cursor..]).ToList();
        var i = 0;
        bool Atomic(int index) => isAtomic?.Invoke(segments[index].Text) == true;
        for (; i < segments.Count && !Atomic(i) && IsSpace(segments[i]); i++) cursor += segments[i].Text.Length;
        if (i == segments.Count) return cursor;

        var next = segments[i].Text;
        if (Atomic(i)) return cursor + next.Length;
        if (segments[i].IsWordLike)
        {
            var punctuation = next.AsSpan().IndexOfAny(Punctuation);
            return cursor + (punctuation < 0 ? next.Length : punctuation);
        }
        for (; i < segments.Count && !Atomic(i) && !segments[i].IsWordLike && !IsSpace(segments[i]); i++) cursor += segments[i].Text.Length;
        return cursor;
    }
}
