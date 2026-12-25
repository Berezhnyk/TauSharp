using System.Globalization;
using System.Text.RegularExpressions;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Extensions.BuiltIn.Codemode;

/// <summary>Shows the script, then its calls with status, time and cost, then the output without its header.</summary>
static partial class CodemodeRenderer
{
    const int CodePreviewLines = 10, CallPreviewCount = 8, OutputPreviewLines = 5, CollapsedArgsChars = 80;

    [GeneratedRegex(@"^Script (completed|failed)\nWall time ([\d.]+) seconds\nOutput:\n")] private static partial Regex Header();

    static string Clean(string text) => text.Replace("\r", "").Replace("\t", "    ");
    static string ExpandHint(ITheme t, int hidden, string noun) => t.Fg("muted", $"... ({hidden} {noun}, ctrl+o to expand)");
    static string Cost(double c) => "$" + (c >= 0.01 ? c.ToString("F2", CultureInfo.InvariantCulture) : decimal.Parse(c.ToString("G2", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
    static string Duration(double ms) => ms < 1000 ? $"{Math.Round(ms)}ms" : (ms / 1000).ToString("F1", CultureInfo.InvariantCulture) + "s";

    static TextBlock Preview(string text, ToolRenderContext c, int rows) => c.Expanded ? new(text) : new(text, maxRows: rows, more: hidden => ExpandHint(c.Theme, hidden, "more lines"));

    public static IComponent? Call(ToolRenderContext c)
    {
        var title = c.Theme.Fg("toolTitle", c.Theme.Bold(CodemodeExtension.ToolName));
        if (c.Arguments["code"] is { } node && node.Str() is null) return new TextBlock($"{title} {c.Theme.Fg("error", "[invalid arg]")}");
        var code = Clean(c.Arguments["code"].Str() ?? "").TrimEnd();
        return code.Length == 0 ? new TextBlock(title) : new Stack(new TextBlock(title), Preview(code, c, CodePreviewLines));
    }

    public static IComponent? Result(ToolRenderContext c)
    {
        if (c.Result is not { } result) return null;
        var t = c.Theme;
        var details = Json.FromNode<CodemodeDetails>(result.Details) ?? new();
        var parts = new List<IComponent>();
        void Add(params IComponent[] block) { parts.Add(new TextBlock("")); parts.AddRange(block); }

        if (details.Calls.Count > 0)
        {
            var shown = c.Expanded ? details.Calls : details.Calls.TakeLast(CallPreviewCount).ToList();
            var lines = shown.Select(call => Line(call, t, c.Expanded)).ToList();
            if (shown.Count < details.Calls.Count) lines.Insert(0, ExpandHint(t, details.Calls.Count - shown.Count, "earlier calls"));
            // Collapsed rows hide earlier calls, so the total covers every call.
            var costs = details.Calls.Select(call => call.Cost).Where(cost => cost > 0).ToList();
            if (costs.Count > 1) lines.Add(t.Fg("muted", $"Model calls: {Cost(costs.Sum()!.Value)}"));
            Add(new TextBlock(string.Join("\n", lines)));
        }
        if (c.IsPartial) return new Stack(parts);

        // Rejected input has no header. Text after it may have been joined with it.
        var text = string.Join("\n", result.Content.Select(b => b switch { TextContent x => x.Text, ImageContent i => $"[image: {i.MimeType}]", _ => "" }));
        var header = Header().Match(text);
        var output = Clean(text[header.Length..]).Trim();
        if (output.Length > 0)
        {
            var color = result.IsError ? "error" : "toolOutput";
            Add(Preview(string.Join("\n", output.Split('\n').Select(l => t.Fg(color, l))), c, OutputPreviewLines));
            // The collapsed preview hides the truncation notice at the end.
            if (!c.Expanded && details.FullOutputPath is { } path) parts.Add(new TextBlock(t.Fg("muted", $"Full output: {path}")));
        }
        if (header.Success) Add(new TextBlock(t.Fg("muted", $"Took {header.Groups[2].Value}s")));
        return new Stack(parts);
    }

    static string Line(CallRow call, ITheme t, bool expanded)
    {
        var icon = call.Status switch { "running" => t.Fg("warning", "…"), "ok" => t.Fg("success", "✓"), "error" => t.Fg("error", "✗"), _ => t.Fg("muted", "⊘") };
        var args = Clean(!expanded && call.Args.Length > CollapsedArgsChars ? Discovery.Js.Truncate(call.Args, CollapsedArgsChars) : call.Args);
        var line = $"{icon} {t.Fg("toolTitle", call.Name)}";
        if (args.Length > 0) line += " " + t.Fg("muted", args);
        if (call.DurationMs is { } ms) line += " " + t.Fg("dim", Duration(ms));
        if (call.Cost is > 0 and var cost) line += " " + t.Fg("dim", Cost(cost));
        if (expanded && call.Error is { } error) line += string.Concat(Clean(error).Split('\n').Select(l => "\n    " + t.Fg("error", l)));
        return line;
    }
}
