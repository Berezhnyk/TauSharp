using System.Collections.Frozen;

namespace TauSharp.Desktop.Controls;

public enum TokenKind { Plain, Keyword, String, Comment, Number, Type }

public readonly record struct Token(int Start, int Length, TokenKind Kind);

/// <summary>
/// A small line-independent tokenizer that colors comments, strings, numbers and keywords for the common language families.
/// It aims at readable chat code, not at compiler accuracy.
/// </summary>
public static class CodeHighlighter
{
    private sealed record Language(string[] LineComments, (string Open, string Close)? Block, string Quotes, FrozenSet<string> Keywords, bool TypesByCase = false, bool IgnoreCase = false);

    private static FrozenSet<string> Set(string words, bool ignoreCase = false) =>
        words.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly Language CSharp = new(["//"], ("/*", "*/"), "\"'", Set("abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false file finally fixed float for foreach get global goto if implicit in init int interface internal is lock long nameof namespace new not null object operator or and out override params partial private protected public readonly record ref required return sbyte scoped sealed set short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile when where while with yield"), true);
    private static readonly Language Script = new(["//"], ("/*", "*/"), "\"'`", Set("abstract any as async await boolean break case catch class const continue debugger declare default delete do else enum export extends false finally for from function get if implements import in instanceof interface keyof let namespace never new null number of private protected public readonly return satisfies set static string super switch this throw true try type typeof undefined unknown var void while with yield"), true);
    private static readonly Language Python = new(["#"], null, "\"'", Set("False None True and as assert async await break case class continue def del elif else except finally for from global if import in is lambda match nonlocal not or pass raise return self try while with yield"), true);
    private static readonly Language Systems = new(["//"], ("/*", "*/"), "\"", Set("as async auto await bool box break case catch char class const constexpr continue crate default defer delete do double dyn else enum explicit extern false final float fn for func go goto if impl import in inline int interface let long loop map match mod move mut namespace new nil null nullptr operator package private protected pub public range ref return select self short signed sizeof static str string struct super switch template this throw trait true try type typedef typename union unsafe unsigned use using var virtual void volatile where while"), true);
    private static readonly Language Shell = new(["#"], null, "\"'", Set("case cd do done echo elif else esac exit export fi for function if in local return set shift source then unset until while begin catch end finally foreach param process throw try"));
    private static readonly Language Data = new(["#"], null, "\"'", Set("true false null yes no on off"));
    private static readonly Language Json = new(["//"], ("/*", "*/"), "\"", Set("true false null"));
    private static readonly Language Sql = new(["--"], ("/*", "*/"), "'", Set("add all alter and as asc begin between by case check column constraint create cross default delete desc distinct drop else end exists foreign from full group having if in index inner insert into is join key left like limit not null offset on or order outer primary references returning right select set table then union unique update using values view when where with", true), false, true);
    private static readonly Language Markup = new([], ("<!--", "-->"), "\"", Set(""));

    private static Language? Find(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "cs" or "c#" or "csharp" or "csx" => CSharp,
        "js" or "jsx" or "ts" or "tsx" or "mjs" or "javascript" or "typescript" or "java" or "kt" or "kotlin" or "swift" or "scala" or "css" or "scss" => Script,
        "py" or "python" or "rb" or "ruby" => Python,
        "c" or "h" or "cpp" or "hpp" or "c++" or "cc" or "rs" or "rust" or "go" or "zig" or "php" => Systems,
        "sh" or "bash" or "zsh" or "shell" or "console" or "ps1" or "powershell" or "pwsh" or "dockerfile" => Shell,
        "yml" or "yaml" or "toml" or "ini" or "env" or "properties" => Data,
        "json" or "jsonc" or "json5" => Json,
        "sql" => Sql,
        "xml" or "html" or "xaml" or "axaml" or "svg" or "csproj" or "props" or "targets" or "slnx" or "vue" => Markup,
        _ => null,
    };

    /// <summary>Tokens in order, covering the whole text.</summary>
    public static IReadOnlyList<Token> Tokenize(string code, string? language)
    {
        var tokens = new List<Token>();
        if (Find(language) is not { } l) { if (code.Length > 0) tokens.Add(new(0, code.Length, TokenKind.Plain)); return tokens; }
        int i = 0, plain = 0;
        void Emit(int start, int end, TokenKind kind)
        {
            if (start > plain) tokens.Add(new(plain, start - plain, TokenKind.Plain));
            if (end > start) tokens.Add(new(start, end - start, kind));
            plain = i = end;
        }
        while (i < code.Length)
        {
            var c = code[i];
            if (l.Block is { } b && Starts(code, i, b.Open))
            {
                var end = code.IndexOf(b.Close, i + b.Open.Length, StringComparison.Ordinal);
                Emit(i, end < 0 ? code.Length : end + b.Close.Length, TokenKind.Comment);
            }
            // A # or // directly after text is part of a word or a URL.
            else if ((i == 0 || char.IsWhiteSpace(code[i - 1]) || code[i - 1] is ';' or ')' or '}' or ',') && l.LineComments.Any(p => Starts(code, i, p)))
            {
                var end = code.IndexOf('\n', i);
                Emit(i, end < 0 ? code.Length : end, TokenKind.Comment);
            }
            else if (l.Quotes.Contains(c)) Emit(i, StringEnd(code, i), TokenKind.String);
            else if (char.IsAsciiDigit(c))
            {
                var end = i;
                while (end < code.Length && (char.IsAsciiLetterOrDigit(code[end]) || code[end] is '_' || code[end] == '.' && end + 1 < code.Length && char.IsAsciiDigit(code[end + 1]))) end++;
                Emit(i, end, TokenKind.Number);
            }
            else if (char.IsLetter(c) || c == '_')
            {
                var end = i;
                while (end < code.Length && (char.IsLetterOrDigit(code[end]) || code[end] == '_')) end++;
                var word = code[i..end];
                if (l == Markup) { if (i > 0 && code[i - 1] is '<' or '/') Emit(i, end, TokenKind.Keyword); else i = end; }
                else if (l.Keywords.Contains(word)) Emit(i, end, TokenKind.Keyword);
                else if (l.TypesByCase && char.IsUpper(c) && word.Length > 1 && word.Any(char.IsLower)) Emit(i, end, TokenKind.Type);
                else i = end;
            }
            else i++;
        }
        if (plain < code.Length) tokens.Add(new(plain, code.Length - plain, TokenKind.Plain));
        return tokens;
    }

    private static bool Starts(string s, int at, string part) => string.CompareOrdinal(s, at, part, 0, part.Length) == 0;

    private static int StringEnd(string s, int start)
    {
        var q = s[start];
        if (start + 2 < s.Length && s[start + 1] == q && s[start + 2] == q)
        {
            var triple = s.IndexOf(new string(q, 3), start + 3, StringComparison.Ordinal);
            return triple < 0 ? s.Length : triple + 3;
        }
        for (var i = start + 1; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == q) return i + 1;
            if (s[i] == '\n' && q != '`') return i;
        }
        return s.Length;
    }
}
