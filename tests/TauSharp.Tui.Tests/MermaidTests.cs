using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace TauSharp.Tui.Tests;

/// <summary>
/// Compares diagrams with the output of lovely-mermaid, and the Markdown around them with the output of pi's own code.
/// Golden/generate-mermaid.mjs creates the cases. TAUSHARP_MERMAID can name another file with cases.
/// </summary>
[Collection("Static state")]
public sealed class MermaidTests
{
    private static readonly Lazy<ILookup<string, JsonArray>> Cases = new(() =>
    {
        using var stream = Environment.GetEnvironmentVariable("TAUSHARP_MERMAID") is { Length: > 0 } path
            ? File.OpenRead(path)
            : typeof(MermaidTests).Assembly.GetManifestResourceStream("mermaid.json")!;
        return JsonNode.Parse(stream)!.AsArray().Select(node => node!.AsArray()).ToLookup(item => (string)item[0]!);
    });

    private static void Compare(string kind, Func<JsonNode, (string Expected, string Actual)> run)
    {
        var show = int.Parse(Environment.GetEnvironmentVariable("TAUSHARP_GOLDEN_SHOW") ?? "3");
        var failures = new List<string>();
        var count = 0;
        foreach (var item in Cases.Value[kind])
        {
            count++;
            string expected, actual;
            try { (expected, actual) = run(item); }
            catch (Exception exception) { (expected, actual) = ("no exception", exception.ToString()); }
            if (expected != actual) failures.Add($"--- source\n{item[1]!}\n--- expected\n{expected}\n--- actual\n{actual}");
        }
        Assert.NotEqual(0, count);
        Assert.True(failures.Count == 0, $"{failures.Count} of {count} differ\n{string.Join("\n\n", failures.OrderBy(text => text.Length).Take(show))}");
    }

    private static string Describe(IEnumerable<string> plain, int width, IEnumerable<string> warnings, IEnumerable<string> classes, IEnumerable<string> spans) =>
        string.Join('\n', [.. plain, $"width {width}", .. warnings, .. classes.Order(StringComparer.Ordinal), .. spans]);

    [Fact]
    public void Diagrams_match_the_original() => Compare("render", item =>
    {
        var expected = item[2] is not { } art ? "nothing" : Describe(
            art["plain"]!.AsArray().Select(line => (string)line!), (int)art["width"]!, art["warnings"]!.AsArray().Select(text => (string)text!),
            art["classes"]!.AsObject().SelectMany(style => style.Value!.AsObject().Select(property => $"{style.Key} {property.Key}:{property.Value}")),
            art["lines"]!.AsArray().Select(line => string.Concat(line!.AsArray().Select(span => $"<{span![0]} {span[2]} {span[3]}>{span[1]}"))));
        var actual = Mermaid.Render((string)item[1]!) is not { } drawn ? "nothing" : Describe(
            drawn.PlainLines, drawn.Width, drawn.Warnings,
            drawn.ClassDefinitions.SelectMany(style => style.Value.Select(property => $"{style.Key} {property.Key}:{property.Value}")),
            drawn.Lines.Select(line => string.Concat(line.Select(span => $"<{char.ToLowerInvariant(span.Role.ToString()[0])}{span.Role.ToString()[1..]} {string.Join(' ', span.Classes ?? [])} {span.Href}>{span.Text}"))));
        return (expected, actual);
    });

    [Fact]
    public void Markdown_with_diagrams_matches_pi()
    {
        static Func<string, string> Color(string code) => text => $"\x1b[{code}m{text}\x1b[39m";
        var theme = new MermaidTheme
        {
            Border = Color("38;5;240"),
            Text = Color("39"),
            Edge = Color("38;5;45"),
            EdgeLabel = Color("39"),
            Title = text => $"\x1b[1;38;5;45m{text}\x1b[22;39m",
            Warning = Color("33"),
        };
        try
        {
            Compare("transform", item =>
            {
                var input = item[1]!;
                TerminalCapabilities.SetOverrides(hyperlinks: (bool)input["hyperlinks"]!);
                var actual = MermaidMarkdown.Transform((string)input["md"]!, (int)input["width"]!, new() { IsStreaming = (bool)input["isStreaming"]!, Theme = (bool)input["themed"]! ? theme : null });
                return (Show((string)item[2]!), Show(actual));
            });
        }
        finally { TerminalCapabilities.SetOverrides(); }
    }

    [Fact]
    public void Diagrams_show_in_the_markdown_component()
    {
        var markdown = new Markdown("Plan:\n\n```mermaid\ngraph LR\n  A[Start] -->|go| B{Ready?}\n```\n\nDone", 0, 0, new(),
            options: new() { Transform = (text, width) => MermaidMarkdown.Transform(text, width) });
        Assert.Equal(
            ["Plan:", "", "┌───────┐ go  ╔════════╗", "│ Start ├────▶║ Ready? ║", "└───────┘     ╚════════╝", "", "Done"],
            markdown.Render(40).Select(line => AnsiText.Strip(line).TrimEnd()));
    }

    [Fact]
    public void Large_and_broken_diagrams_take_little_time()
    {
        var watch = Stopwatch.StartNew();
        foreach (var header in (string[])["graph TD", "graph LR", "sequenceDiagram", "stateDiagram", "classDiagram", "erDiagram", "pie", "mindmap", "timeline", "gitGraph"])
            foreach (var piece in (string[])["A[", "<a", "\"", "&", "`", "-", "A-->B&", "A --- ", "a ->> b", ":", "[x]", "a\n", " \n", "日", "class A[ {", "class a[]:::", "A -- \"", "|", "%", "((", "\n  a -->"])
                Mermaid.Render($"{header}\n{new StringBuilder().Insert(0, piece, 5_000)}");
        // Every node has an edge to many others.
        foreach (var direction in (string[])["TD", "LR"])
            Mermaid.Render($"graph {direction}\n{string.Join('\n', Enumerable.Range(0, 512).Select(i => $"n{i % 128} -->|label {i}| n{i * 37 % 127}"))}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"{watch.Elapsed}");
    }

    /// <summary>The text as a terminal shows it. Different sequences can mean the same.</summary>
    private static string Show(string text)
    {
        var lines = text.Split('\n');
        var terminal = new VirtualTerminal(lines.Max(line => AnsiText.VisibleWidth(line)) + 1, lines.Length);
        terminal.Write(string.Join("\r\n", lines));
        return string.Join('\n', terminal.StyledScreen);
    }
}
