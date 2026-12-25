using System.Text;

namespace TauSharp.Tui;

public enum CodeTokenKind { Text, Comment, Keyword, Function, Variable, String, Number, Type, Operator, Punctuation, Added, Removed }

/// <summary>A styled part of some code. Code between two tokens has no style of its own.</summary>
public readonly record struct CodeToken(CodeTokenKind Kind, int Start, int Length);

/// <summary>Styles for the parts of code. Parts without a style get the one for text.</summary>
public sealed record CodeTheme
{
    public Func<string, string> Text { get; init; } = text => text;
    public Func<string, string>? Comment { get; init; }
    public Func<string, string>? Keyword { get; init; }
    public Func<string, string>? Function { get; init; }
    public Func<string, string>? Variable { get; init; }
    public Func<string, string>? String { get; init; }
    public Func<string, string>? Number { get; init; }
    public Func<string, string>? Type { get; init; }
    public Func<string, string>? Operator { get; init; }
    public Func<string, string>? Punctuation { get; init; }
    public Func<string, string>? Added { get; init; }
    public Func<string, string>? Removed { get; init; }

    internal Func<string, string> Of(CodeTokenKind kind) => (kind switch
    {
        CodeTokenKind.Comment => Comment,
        CodeTokenKind.Keyword => Keyword,
        CodeTokenKind.Function => Function,
        CodeTokenKind.Variable => Variable,
        CodeTokenKind.String => String,
        CodeTokenKind.Number => Number,
        CodeTokenKind.Type => Type,
        CodeTokenKind.Operator => Operator,
        CodeTokenKind.Punctuation => Punctuation,
        CodeTokenKind.Added => Added ?? String,
        CodeTokenKind.Removed => Removed ?? Keyword,
        _ => null,
    }) ?? Text;
}

/// <summary>Styles code by its language. Languages come from <see cref="CodeLanguages"/>, where an extension can add its own.</summary>
public static class CodeHighlighter
{
    /// <summary>The lines of the code. They have the text style if the language is not known.</summary>
    public static IReadOnlyList<string> Highlight(string code, string? language, CodeTheme theme)
    {
        code = code.ReplaceLineEndingsSimple();
        var lines = new List<string>();
        var line = new StringBuilder();
        if (CodeLanguages.Find(language) is { } definition)
        {
            var position = 0;
            foreach (var token in definition.Tokenize(code))
            {
                if (token.Start < position || token.Start + token.Length > code.Length) continue;
                Add(CodeTokenKind.Text, position, token.Start);
                Add(token.Kind, token.Start, position = token.Start + token.Length);
            }
            Add(CodeTokenKind.Text, position, code.Length);
        }
        else
        {
            Add(CodeTokenKind.Text, 0, code.Length);
        }
        lines.Add(line.ToString());
        return lines;

        // Every line gets its own styles, because lines are drawn one by one.
        void Add(CodeTokenKind kind, int start, int end)
        {
            while (start < end)
            {
                var lineEnd = code.IndexOf('\n', start, end - start);
                var stop = lineEnd < 0 ? end : lineEnd;
                if (stop > start) line.Append(theme.Of(kind)(code[start..stop]));
                if (lineEnd < 0) return;
                lines.Add(line.ToString());
                line.Clear();
                start = lineEnd + 1;
            }
        }
    }
}
