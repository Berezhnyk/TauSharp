namespace TauSharp.Tui;

/// <summary>Finds the word that completion works on. It ends at white space and at CJK punctuation, which stands without spaces.</summary>
internal static class TokenText
{
    private const string FullwidthPunctuation = "，．：；！？（）［］｛｝“”‘’…—";
    /// <summary>Brackets that can stand before a path in a sentence, each with its closing counterpart.</summary>
    private const string Openers = "([{<`", Closers = ")]}>`";

    public static bool IsSeparator(char c) => c < 128 ? AnsiText.IsWhitespace(c)
        : AnsiText.IsWhitespace(c) || FullwidthPunctuation.Contains(c) || char.IsPunctuation(c) && AnsiText.IsCjkBreak([c]);

    public static bool HasSeparator(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
            if (IsSeparator(c)) return true;
        return false;
    }

    /// <summary>Whether a word starts here, apart from brackets before it.</summary>
    public static bool IsStart(string text, int index, string otherDelimiters = "")
    {
        while (index > 0 && Openers.Contains(text[index - 1])) index--;
        return index == 0 || IsSeparator(text[index - 1]) || otherDelimiters.Contains(text[index - 1]);
    }

    /// <summary>Removes opening brackets, unless the word also has the closing one, as in <c>app/[slug]/page</c>.</summary>
    public static string StripOpeners(string token)
    {
        while (token.Length > 0 && Openers.IndexOf(token[0]) is >= 0 and var index && token.IndexOf(Closers[index], 1) < 0) token = token[1..];
        return token;
    }

    /// <summary>Whether the text ends in a word that starts with one of the trigger characters, or in an open <c>@"</c>.</summary>
    public static bool EndsInTrigger(string text, string triggers)
    {
        var quote = text.LastIndexOf('"');
        if (quote > 0 && text[quote - 1] == '@' && IsStart(text, quote - 1)) return true;
        for (var i = text.Length - 1; i >= 0 && !IsSeparator(text[i]); i--)
            if (triggers.Contains(text[i]) && IsStart(text, i)) return true;
        return false;
    }
}
