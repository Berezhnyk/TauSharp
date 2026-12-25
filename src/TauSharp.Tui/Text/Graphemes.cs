using System.Globalization;
using System.Text;

namespace TauSharp.Tui;

/// <summary>Splits text into grapheme clusters and measures them in terminal cells.</summary>
public static class Graphemes
{
    /// <summary>Cells that a tab takes. Terminals never see tabs: output is expanded to this fixed width.</summary>
    public const int TabWidth = 3;

    // Widths of single UTF-16 units, stored as width + 1; 0 means not measured yet. Racing writers store the same value.
    private static readonly byte[] SingleUnitWidths = new byte[0x10000];

    /// <summary>Length in UTF-16 units of the grapheme cluster at the start of <paramref name="text"/>.</summary>
    public static int NextLength(ReadOnlySpan<char> text)
    {
        if (text.Length <= 1) return text.Length;
        // Two standalone units never join, so most text skips the full Unicode algorithm.
        if (IsStandalone(text[0]) && IsStandalone(text[1])) return 1;
        var length = StringInfo.GetNextTextElementLength(text);
        // .NET does not know the rule for Indic conjuncts yet.
        for (var start = 0; text[start] >= '\u0900' && length < text.Length && EndsInLinker(text[start..length]);)
        {
            Rune.DecodeFromUtf16(text[length..], out var next, out _);
            if (!UnicodeRanges.IsConjunctConsonant(next.Value)) break;
            start = length;
            length += StringInfo.GetNextTextElementLength(text[length..]);
        }
        return length;
    }

    /// <summary>Whether a cluster is a consonant whose signs include one that joins it to the next consonant.</summary>
    private static bool EndsInLinker(ReadOnlySpan<char> cluster)
    {
        var isFirst = true;
        var hasLinker = false;
        foreach (var rune in cluster.EnumerateRunes())
        {
            if (isFirst && !UnicodeRanges.IsConjunctConsonant(rune.Value)) return false;
            if (!isFirst && Rune.GetUnicodeCategory(rune) is UnicodeCategory.SpacingCombiningMark) return false;
            hasLinker |= UnicodeRanges.IsConjunctLinker(rune.Value);
            isFirst = false;
        }
        return hasLinker;
    }

    public static IEnumerable<string> Enumerate(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            var length = NextLength(text.AsSpan(i));
            yield return text.Substring(i, length);
            i += length;
        }
    }

    /// <summary>Length of the last grapheme cluster of <paramref name="text"/>.</summary>
    public static int LastLength(ReadOnlySpan<char> text)
    {
        if (text.Length <= 1) return text.Length;
        if (IsStandalone(text[^1]) && IsStandalone(text[^2])) return 1;
        // Segmentation needs a known boundary to start from: walk back to one between two standalone units.
        var start = text.Length - 1;
        while (start > 0 && !(IsStandalone(text[start]) && IsStandalone(text[start - 1]))) start--;
        var last = 0;
        for (var i = start; i < text.Length; i += last) last = NextLength(text[i..]);
        return last;
    }

    /// <summary>Units that always form a cluster on their own: these ranges hold no marks, joiners, selectors, jamo or surrogates.</summary>
    private static bool IsStandalone(char c) => c switch
    {
        >= ' ' and <= '~' => true,
        >= '\u00a0' and <= '\u02ff' => c != '\u00ad',
        >= '\u0370' and <= '\u052f' => c is < '\u0483' or > '\u0489',
        >= '\u2010' and <= '\u2bff' => c is not (>= '\u2028' and <= '\u202e' or >= '\u2060' and <= '\u206f' or >= '\u20d0' and <= '\u20ff'),
        >= '\u3040' and <= '\u3096' or >= '\u30a0' and <= '\u30ff' or >= '\u4e00' and <= '\u9fff' or >= '\uff01' and <= '\uff60' => true,
        _ => false,
    };

    /// <summary>Terminal cells of one grapheme cluster.</summary>
    public static int Width(ReadOnlySpan<char> cluster)
    {
        if (cluster.Length != 1) return cluster.IsEmpty ? 0 : ClusterWidth(cluster);
        var unit = cluster[0];
        if (unit is >= ' ' and <= '~') return 1;
        if (unit == '\t') return TabWidth;
        var cached = SingleUnitWidths[unit];
        if (cached != 0) return cached - 1;
        var width = ClusterWidth(cluster);
        SingleUnitWidths[unit] = (byte)(width + 1);
        return width;
    }

    private static int ClusterWidth(ReadOnlySpan<char> cluster)
    {
        var count = 0;
        bool allSpacing = true, allInvisible = true;
        foreach (var rune in cluster.EnumerateRunes())
        {
            count++;
            allSpacing &= UnicodeRanges.IsSpacingMark(rune.Value);
            allInvisible &= IsInvisible(rune.Value);
        }
        // Some marks occupy cells even without a base character.
        if (allSpacing) return count;
        if (allInvisible) return 0;
        if (IsEmoji(cluster)) return 2;

        int width = 0;
        bool started = false, followsMark = false;
        foreach (var rune in cluster.EnumerateRunes())
        {
            var cp = rune.Value;
            if (!started)
            {
                if (IsNonPrinting(cp)) continue;
                // Regional indicators are often drawn as wide flags, even when isolated during streaming.
                if (cp is >= 0x1f1e6 and <= 0x1f1ff) return 2;
                started = true;
                width = EastAsianWidth(cp);
                continue;
            }
            // One cluster can hold several code points that terminals give cells to: Indic consonants after marks,
            // halfwidth and fullwidth forms, and Thai and Lao AM vowels.
            if (UnicodeRanges.IsSpacingMark(cp)) { width++; followsMark = false; }
            else if (UnicodeRanges.IsMark(cp)) followsMark = true;
            else if (!IsNonPrinting(cp))
            {
                if (followsMark || cp is >= 0xff00 and <= 0xffef) width += EastAsianWidth(cp);
                else if (cp is 0x0e33 or 0x0eb3) width++;
                followsMark = false;
            }
        }
        return width;
    }

    private static int EastAsianWidth(int cp) => UnicodeRanges.IsWide(cp) ? 2 : 1;

    private static bool IsInvisible(int cp) =>
        cp < 0x20 || cp is >= 0x7f and <= 0x9f || UnicodeRanges.IsMark(cp) || UnicodeRanges.IsDefaultIgnorable(cp);

    private static bool IsNonPrinting(int cp) => IsInvisible(cp) || Rune.IsValid(cp) && Rune.GetUnicodeCategory(new Rune(cp)) == UnicodeCategory.Format;

    /// <summary>Whether a cluster is drawn as an emoji: by default, through a variation selector, or as a keycap, skin tone or joined sequence.</summary>
    private static bool IsEmoji(ReadOnlySpan<char> cluster)
    {
        if (Rune.DecodeFromUtf16(cluster, out var first, out var used) != System.Buffers.OperationStatus.Done) return false;
        if (!UnicodeRanges.IsEmoji(first.Value) || cluster[^1] is '\u0e33' or '\u0eb3') return false;
        var rest = cluster[used..];
        if (rest.IsEmpty) return UnicodeRanges.IsEmojiPresentation(first.Value) && first.Value is not (>= 0x1f1e6 and <= 0x1f1ff);
        if (first.Value < 0x80) return rest is "\ufe0f\u20e3";
        if (rest[0] == '\ufe0f') return rest.Length == 1 || rest[1] == '\u200d';
        if (rest[0] == '\u200d') return UnicodeRanges.IsEmojiPresentation(first.Value);
        return UnicodeRanges.IsEmojiModifierBase(first.Value)
            && Rune.DecodeFromUtf16(rest, out var modifier, out _) == System.Buffers.OperationStatus.Done
            && modifier.Value is >= 0x1f3fb and <= 0x1f3ff;
    }
}
