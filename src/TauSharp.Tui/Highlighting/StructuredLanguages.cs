using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <summary>A language whose parts are the named groups of a pattern. The names are those of <see cref="CodeTokenKind"/>.</summary>
public sealed class PatternLanguage : CodeLanguage
{
    private readonly Regex _pattern;
    private readonly (string Name, CodeTokenKind Kind)[] _groups;

    public PatternLanguage(Regex pattern, params string[] names) : base(names)
    {
        _pattern = pattern;
        _groups = [.. pattern.GetGroupNames().Where(name => Enum.TryParse<CodeTokenKind>(name, out _) && !char.IsAsciiDigit(name[0]))
            .Select(name => (name, Enum.Parse<CodeTokenKind>(name)))];
    }

    public override IEnumerable<CodeToken> Tokenize(string code)
    {
        var tokens = new List<CodeToken>();
        for (var match = _pattern.Match(code); match.Success; match = match.NextMatch())
        {
            var first = tokens.Count;
            foreach (var (name, kind) in _groups)
                foreach (Capture capture in match.Groups[name].Captures)
                    if (capture.Length > 0) tokens.Add(new CodeToken(kind, capture.Index, capture.Length));
            if (tokens.Count - first > 1) tokens.Sort(first, tokens.Count - first, Comparer<CodeToken>.Create((a, b) => a.Start.CompareTo(b.Start)));
        }
        return tokens;
    }
}

internal static partial class LanguagePatterns
{
    [GeneratedRegex("""
        (?<Variable>"(?:[^"\\\n]|\\.)*")(?=\s*:)|(?<String>"(?:[^"\\\n]|\\.)*"?)|(?<Comment>//[^\n]*|/\*[\s\S]*?(?:\*/|\z))
        |(?<Number>-?\b[0-9][0-9.eE+-]*)|(?<Keyword>\b(?:true|false|null)\b)|(?<Punctuation>[{}\[\],:])
        """, RegexOptions.IgnorePatternWhitespace)]
    public static partial Regex Json { get; }

    [GeneratedRegex("""
        ^[ \t]*(?:-[ ]+)*(?<Variable>(?:"[^"\n]*"|'[^'\n]*'|[^\s"'\#:\[\]{},&*!|>%@`-][^\n:\#]*?))(?<Punctuation>[ ]*:)(?=\s|\z)
        |(?<Comment>(?:(?<=\s)|^)\#[^\n]*)|(?<String>"(?:[^"\\]|\\.)*"|'[^'\n]*')|(?<Type>[&*!][\w!]+)|(?<Punctuation>^---|^\.\.\.|[\[\]{},]|^[ \t]*-(?=\s))
        |(?<=[:\s,\[-])(?:(?<Keyword>true|false|null|yes|no|on|off|~)|(?<Number>-?[0-9][0-9_.eE+-]*))(?=[ \t]*(?:[,\]}\n]|\z|[ ]\#))
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.Multiline)]
    public static partial Regex Yaml { get; }

    [GeneratedRegex("""
        ^[ \t]*(?<Type>\[\[?[^\]\n]*\]\]?)|^[ \t]*(?<Variable>[\w."'-][^=\n\#\[]*?)(?=[ \t]*=)|(?<Comment>(?:(?<=\s)|^)[\#;][^\n]*)
        |(?<String>\"{3}[\s\S]*?(?:\"{3}|\z)|'{3}[\s\S]*?(?:'{3}|\z)|"(?:[^"\\\n]|\\.)*"|'[^'\n]*')|(?<Operator>=)
        |(?<=[=\s,\[])(?:(?<Keyword>true|false)|(?<Number>[+-]?[0-9][\w.:+-]*))(?=[\s,\]]|\z)
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.Multiline)]
    public static partial Regex Toml { get; }

    [GeneratedRegex("""
        (?<Comment><!--[\s\S]*?(?:-->|\z)|<![^>]*>|<\?[\s\S]*?(?:\?>|\z)|<!\[CDATA\[[\s\S]*?(?:\]\]>|\z))
        |(?<Punctuation></?)(?<Keyword>[A-Za-z_][\w:.-]*)(?:[^<>"'=\w]*(?:(?<Variable>[\w:@.\#*()\[\]-]+)(?:\s*(?<Operator>=)\s*(?<String>"[^"]*"|'[^']*'|[^\s"'<>]+)?)?|(?<String>"[^"]*"|'[^']*')))*[^<>"']*?(?<Punctuation>/?>)?
        |(?<Number>&\#?\w+;)
        """, RegexOptions.IgnorePatternWhitespace)]
    public static partial Regex Markup { get; }

    [GeneratedRegex("""
        (?<Comment>/\*[\s\S]*?(?:\*/|\z)|(?<=^|\s)//[^\n]*)|(?<String>"(?:[^"\\\n]|\\.)*"|'(?:[^'\\\n]|\\.)*')|(?<Keyword>@[\w-]+|![a-z]+)
        |(?<Variable>--[\w-]+|\$[\w-]+)|(?<Number>\#[0-9a-fA-F]{3,8}\b(?![^{};]*\{)|-?\b[0-9][0-9.]*(?:%|[a-zA-Z]+)?)
        |(?<Type>[.\#][A-Za-z_][\w-]*)(?=[^;{}]*\{)|(?<Variable>[a-z-]+)(?=\s*:[^{}]*[;}])|(?<Function>[\w-]+)(?=\()|(?<Punctuation>[{}();,:])
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.Multiline)]
    public static partial Regex Css { get; }

    [GeneratedRegex("""
        ^(?:(?<Type>@@[^\n]*)|(?<Comment>(?:diff|index|new\ file|deleted\ file|similarity|rename|---|\+\+\+)(?=\s)[^\n]*)|(?<Added>\+[^\n]*)|(?<Removed>-[^\n]*))
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.Multiline)]
    public static partial Regex Diff { get; }

    [GeneratedRegex("""
        ^(?<Keyword>\#{1,6}[ ][^\n]*)|^(?<String>(?:```|~~~)[\s\S]*?(?:^(?:```|~~~)[ \t]*$|\z))|^[ \t]*(?<Operator>[-*+]|[0-9]+\.)(?=[ ])|^(?<Comment>>[^\n]*)
        |(?<String>`[^`\n]+`)|(?<Type>\*\*[^*\n]+\*\*|__[^_\n]+__)|(?<Function>\[[^\]\n]*\])(?<Variable>\([^)\n]*\))|(?<Comment><!--[\s\S]*?(?:-->|\z))
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.Multiline)]
    public static partial Regex Markdown { get; }
}
