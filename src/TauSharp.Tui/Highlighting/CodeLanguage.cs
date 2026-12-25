using System.Buffers;
using System.Collections.Frozen;

namespace TauSharp.Tui;

/// <summary>Text between two delimiters.</summary>
/// <param name="Escape">The character that takes the meaning from the one after it, or '\0' for none.</param>
public sealed record CodeString(string Open, string Close, char Escape = '\\', bool Multiline = false);

/// <summary>
/// Finds the parts of code in one language. The properties describe languages with the usual comments, strings and words. A language with
/// another structure overrides <see cref="Tokenize"/>.
/// </summary>
public class CodeLanguage(params string[] names)
{
    /// <summary>The names in code fences and the file extensions, in lower case.</summary>
    public IReadOnlyList<string> Names { get; } = names;

    /// <summary>Words of the language, separated by spaces.</summary>
    public string Keywords { init => _keywords = Split(value); }
    /// <summary>Built-in types, separated by spaces.</summary>
    public string Types { init => _types = Split(value); }
    /// <summary>Words that start with a capital letter are types.</summary>
    public bool CapitalizedTypes { get; init; } = true;
    public bool IgnoreCase { get; init; }
    public IReadOnlyList<string> LineComments { get; init; } = [];
    public IReadOnlyList<(string Open, string Close)> BlockComments { get; init; } = [];
    /// <summary>Kinds of strings. Of two that start alike, the longer comes first.</summary>
    public IReadOnlyList<CodeString> Strings { get; init; } = [new("\"", "\""), new("'", "'")];
    /// <summary>Characters other than letters, digits and _ that words can contain.</summary>
    public string WordCharacters { get; init; } = "";
    /// <summary>Characters that start the name of a variable, such as $.</summary>
    public string VariablePrefixes { get; init; } = "";
    /// <summary>Characters that start a keyword, such as @ for attributes and # for directives.</summary>
    public string KeywordPrefixes { get; init; } = "";

    private static readonly SearchValues<char> OperatorCharacters = SearchValues.Create("+-*/%=<>!&|^~?:");
    private static readonly SearchValues<char> PunctuationCharacters = SearchValues.Create("(){}[],;.");

    private string[] _keywords = [];
    private string[] _types = [];
    private FrozenDictionary<string, CodeTokenKind>? _words;

    private static string[] Split(string words) => words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private FrozenDictionary<string, CodeTokenKind> Words => _words ??= _types.Select(word => KeyValuePair.Create(word, CodeTokenKind.Type))
        .Concat(_keywords.Select(word => KeyValuePair.Create(word, CodeTokenKind.Keyword)))
        .GroupBy(pair => pair.Key).Select(group => group.Last())
        .ToFrozenDictionary(IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>The parts of the code that have a style, in order.</summary>
    public virtual IEnumerable<CodeToken> Tokenize(string code)
    {
        for (var i = 0; i < code.Length;)
        {
            var (kind, length) = Next(code, i);
            if (kind != CodeTokenKind.Text) yield return new CodeToken(kind, i, length);
            i += length;
        }
    }

    protected (CodeTokenKind Kind, int Length) Next(string code, int i)
    {
        var c = code[i];
        if (char.IsWhiteSpace(c)) return (CodeTokenKind.Text, 1);

        foreach (var marker in LineComments)
        {
            // A # inside a word does not start a comment.
            if (StartsWith(code, i, marker) && !(marker == "#" && i > 0 && !char.IsWhiteSpace(code[i - 1]) && !PunctuationCharacters.Contains(code[i - 1])))
                return (CodeTokenKind.Comment, EndOfLine(code, i) - i);
        }
        foreach (var (open, close) in BlockComments)
            if (StartsWith(code, i, open)) return (CodeTokenKind.Comment, EndOf(code, i + open.Length, close) - i);
        foreach (var rule in Strings)
            if (StartsWith(code, i, rule.Open) && StringEnd(code, i, rule) is var end and > 0) return (CodeTokenKind.String, end - i);

        if (char.IsAsciiDigit(c) || c == '.' && i + 1 < code.Length && char.IsAsciiDigit(code[i + 1])) return (CodeTokenKind.Number, NumberLength(code, i));
        if (VariablePrefixes.Contains(c) && VariableLength(code, i) is var variable and > 1) return (CodeTokenKind.Variable, variable);
        if (KeywordPrefixes.Contains(c) && i + 1 < code.Length && IsWordStart(code[i + 1])) return (CodeTokenKind.Keyword, 1 + WordLength(code, i + 1));
        if (IsWordStart(c))
        {
            var length = WordLength(code, i);
            return (KindOfWord(code, i, length), length);
        }
        if (OperatorCharacters.Contains(c))
        {
            // A comment can follow an operator directly.
            var length = 1;
            while (i + length < code.Length && OperatorCharacters.Contains(code[i + length]) && !StartsComment(code, i + length)) length++;
            return (CodeTokenKind.Operator, length);
        }
        return (PunctuationCharacters.Contains(c) ? CodeTokenKind.Punctuation : CodeTokenKind.Text, 1);
    }

    /// <summary>The kind of a word that starts at the index.</summary>
    protected virtual CodeTokenKind KindOfWord(string code, int start, int length)
    {
        var word = code.Substring(start, length);
        var isMember = start > 0 && code[start - 1] == '.' && !(start > 1 && code[start - 2] == '.');
        if (!isMember && Words.TryGetValue(word, out var kind)) return kind;
        var next = start + length;
        if (next < code.Length && code[next] == '(') return CodeTokenKind.Function;
        return CapitalizedTypes && char.IsUpper(word[0]) && word.AsSpan().ContainsAnyInRange('a', 'z') ? CodeTokenKind.Type : CodeTokenKind.Text;
    }

    private bool IsWordStart(char c) => char.IsLetter(c) || c == '_';

    protected int WordLength(string code, int start)
    {
        var end = start;
        while (end < code.Length && (char.IsLetterOrDigit(code[end]) || code[end] == '_' || WordCharacters.Contains(code[end]))) end++;
        return end - start;
    }

    private static int NumberLength(string code, int start)
    {
        var end = start;
        while (end < code.Length)
        {
            var c = code[end];
            var isSign = c is '+' or '-' && code[end - 1] is 'e' or 'E' && !code.AsSpan(start).StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            var isPoint = c == '.' && end + 1 < code.Length && char.IsAsciiDigit(code[end + 1]);
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && !isPoint && !(isSign && end > start)) break;
            end++;
        }
        return end - start;
    }

    private int VariableLength(string code, int start)
    {
        if (start + 1 >= code.Length) return 1;
        if (code[start + 1] == '{')
        {
            var close = code.IndexOf('}', start);
            return close < 0 ? 2 : close + 1 - start;
        }
        var length = WordLength(code, start + 1);
        return length > 0 ? length + 1 : "@*#?$!-".Contains(code[start + 1]) ? 2 : 1;
    }

    private bool StartsComment(string code, int i) =>
        LineComments.Any(marker => StartsWith(code, i, marker)) || BlockComments.Any(comment => StartsWith(code, i, comment.Open));

    /// <summary>The end of a string, or 0 if a string that must end on its line does not, as with an apostrophe.</summary>
    protected static int StringEnd(string code, int start, CodeString rule)
    {
        for (var i = start + rule.Open.Length; i < code.Length; i++)
        {
            if (rule.Escape != '\0' && code[i] == rule.Escape && rule.Escape != rule.Close[0]) i++;
            else if (code[i] == '\n' && !rule.Multiline) return 0;
            else if (StartsWith(code, i, rule.Close))
            {
                // A doubled quote stands for the quote itself.
                if (rule.Escape == rule.Close[0] && StartsWith(code, i + 1, rule.Close)) i++;
                else return i + rule.Close.Length;
            }
        }
        return rule.Multiline ? code.Length : 0;
    }

    protected static bool StartsWith(string code, int i, string value) => string.CompareOrdinal(code, i, value, 0, value.Length) == 0;

    protected static int EndOfLine(string code, int i) => code.IndexOf('\n', i) is >= 0 and var end ? end : code.Length;

    protected static int EndOf(string code, int i, string value) =>
        i < code.Length && code.IndexOf(value, i, StringComparison.Ordinal) is >= 0 and var end ? end + value.Length : code.Length;
}
