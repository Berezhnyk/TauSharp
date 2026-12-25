using System.Diagnostics;
using System.Text;

namespace TauSharp.Tui.Tests;

public sealed class HighlighterTests
{
    private static readonly string[] Pieces =
    [
        "\"", "'", "`", "//", "/*", "*/", "#", "--", "<!--", "-->", "<", ">", "</", "{", "}", "(", ")", "[", "]", "\n", "\n", " ", "  ", "\\", "$", "${", "@", "=", ":", "- ", "|",
        "if", "class", "return", "def", "function", "name", "true", "null", "42", "0x1F", "3.14e-5", "\"\"\"", "'''", "r#\"", "@\"", "$\"", "日本", "👍", "+", "-", ";", ",", ".", "%", "&&",
    ];

    private static CodeTheme Marks()
    {
        static Func<string, string> Mark(string color) => text => $"\x1b[{color}m{text}\x1b[39m";
        return new() { Keyword = Mark("31"), String = Mark("32"), Comment = Mark("33"), Number = Mark("34"), Function = Mark("35"), Type = Mark("36") };
    }

    [Fact]
    public void No_language_loses_or_changes_text()
    {
        var random = new Random(1);
        var theme = Marks();
        foreach (var language in CodeLanguages.Names)
        {
            for (var i = 0; i < 200; i++)
            {
                var code = string.Concat(Enumerable.Range(0, random.Next(40)).Select(_ => Pieces[random.Next(Pieces.Length)]));
                var lines = CodeHighlighter.Highlight(code, language, theme);
                Assert.Equal(code.Split('\n'), lines.Select(AnsiText.Strip));
            }
        }
    }

    [Theory]
    [InlineData("csharp", "var x = \"a // b\"; // c", "\x1b[31mvar\x1b[39m x = \x1b[32m\"a // b\"\x1b[39m; \x1b[33m// c\x1b[39m")]
    [InlineData("python", "def f(): return 'x'", "\x1b[31mdef\x1b[39m \x1b[35mf\x1b[39m(): \x1b[31mreturn\x1b[39m \x1b[32m'x'\x1b[39m")]
    [InlineData("ts", "const n = 42", "\x1b[31mconst\x1b[39m n = \x1b[34m42\x1b[39m")]
    public void Marks_the_parts_of_code(string language, string code, string expected) =>
        Assert.Equal([expected], CodeHighlighter.Highlight(code, language, Marks()));

    [Fact]
    public void Long_unfinished_input_takes_linear_time()
    {
        var watch = Stopwatch.StartNew();
        foreach (var language in CodeLanguages.Names)
            foreach (var piece in (string[])["\"", "/*", "<", "{", "'''", "$\"{", "\\", "a", "("])
                CodeHighlighter.Highlight(new StringBuilder().Insert(0, piece, 3_000).ToString(), language, Marks());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }
}
