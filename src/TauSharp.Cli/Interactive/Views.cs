using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

/// <summary>A part of the transcript that is built when it is first drawn and again after a change.</summary>
abstract class View(Look look) : IMouseComponent
{
    static readonly IComponent Nothing = new Container();
    IComponent? _content;
    protected Look Look => look;
    protected abstract IComponent? Build();

    /// <summary>Whether everything shows. Follows the setting for all views until the user clicks this one.</summary>
    protected bool Expanded => _expanded ?? look.Expanded;
    bool? _expanded;
    protected virtual bool CanExpand => false;

    public void Refresh() => _content = null;
    public void Reset() { _expanded = null; Refresh(); }
    public virtual void Invalidate() => Refresh();
    public virtual IReadOnlyList<string> Render(int width) => (_content ??= Build() ?? Nothing).Render(width);

    public MouseResult? HandleMouse(MouseEvent e)
    {
        if (_content is not null && MouseDispatch.Dispatch(_content, e) is { } r) return r;
        if (!CanExpand || e is not { Type: MouseEventType.Click, Button: MouseButton.Left }) return null;
        _expanded = !Expanded; Refresh();
        return MouseResult.Handled;
    }

    // Marks prompts and answers, so that keys can jump between them.
    IReadOnlyList<string>? _source, _zoned;
    protected IReadOnlyList<string> Zone(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return lines;
        if (ReferenceEquals(_source, lines)) return _zoned!;
        var copy = lines.ToArray();
        copy[0] = "\x1b]133;A\a" + copy[0]; copy[^1] = "\x1b]133;B\a\x1b]133;C\a" + copy[^1];
        (_source, _zoned) = (lines, copy);
        return copy;
    }

    protected Container Stack(params IEnumerable<IComponent?> parts) => new(parts.OfType<IComponent>());
}

/// <summary>Lines that follow the theme.</summary>
sealed class Note(Look look, Func<string> text, int padX = 1, int space = 1) : View(look)
{
    protected override IComponent? Build() => text() is { Length: > 0 } t ? Stack(space > 0 ? new Spacer(space) : null, new Text(t, padX, 0)) : null;
}

/// <summary>A line over the whole width.</summary>
sealed class Border(Func<string, string> color) : IComponent
{
    public IReadOnlyList<string> Render(int width) => [color(new string('─', Math.Max(1, width)))];
}

/// <summary>Shows at most some rows of wrapped text, from its start or its end.</summary>
sealed class Preview(string text, int max, bool end, Func<int, string> hint) : IComponent
{
    IReadOnlyList<string>? _lines; int _width;
    public void Invalidate() => _lines = null;
    public IReadOnlyList<string> Render(int width)
    {
        if (_lines is not null && _width == width) return _lines;
        _width = width;
        var all = new Text(text, 0, 0).Render(width);
        if (all.Count <= max) return _lines = all;
        var more = new Text(hint(all.Count - max), 0, 0).Render(width);
        return _lines = end ? [.. more, .. all.Skip(all.Count - max)] : [.. all.Take(max), .. more];
    }
}

sealed partial class UserView(Look look, string text, int images) : View(look)
{
    [GeneratedRegex(@"^<skill name=""([^""]+)"" location=""[^""]*"">\n(.*?)\n</skill>(?:\n\n(.*))?$", RegexOptions.Singleline)]
    private static partial Regex Skill { get; }

    readonly Match _skill = Skill.Match(text);
    protected override bool CanExpand => _skill.Success;

    protected override IComponent? Build()
    {
        var shown = _skill.Success ? _skill.Groups[3].Value : text;
        if (images > 0) shown = (shown.Trim() + "\n\n" + (images == 1 ? "[1 image]" : $"[{images} images]")).Trim();
        var parts = new List<IComponent?> { new Spacer(1) };
        if (_skill.Success)
        {
            var box = new Box(Look.Pad, 1, Look.Bg("customMessageBg"));
            box.AddChild(new Text(Look.Fg("customMessageLabel", Look.Bold("[skill]")) + " " + Look.Fg("customMessageText", _skill.Groups[1].Value) + (Expanded ? "" : Look.Dim($" ({AppKeys.Text("app.tools.expand")} to expand)")), 0, 0));
            if (Expanded) { box.AddChild(new Spacer(1)); box.AddChild(Look.Markdown(_skill.Groups[2].Value, 0, 0, "customMessageText")); }
            parts.Add(box);
            if (shown.Length > 0) parts.Add(new Spacer(1));
        }
        if (shown.Length > 0) parts.Add(Look.Markdown(shown, Look.Pad, 1, "userMessageText", "userMessageBg", streaming: () => false));
        return Stack(parts);
    }

    public override IReadOnlyList<string> Render(int width) => Zone(base.Render(width));
}

sealed class AssistantView(Look look) : View(look)
{
    IReadOnlyList<ContentBlock> _content = [];
    readonly List<(bool Thinking, Markdown View)> _slots = [];
    readonly Dictionary<int, bool> _hidden = [];
    bool _hasCalls; StopReason _stop = StopReason.Pending; string? _error;

    /// <param name="content">The blocks as they are now. The live message goes on changing on another thread.</param>
    public void Set(IReadOnlyList<ContentBlock> content, StopReason stop, string? error)
    {
        // Diagrams look different once they are complete.
        if (_stop != stop && content.Any(c => c is TextContent t && t.Text.Contains("mermaid", StringComparison.OrdinalIgnoreCase))) _slots.Clear();
        (_content, _stop, _error, _hasCalls) = (content, stop, error, content.Any(c => c is ToolCall)); Refresh();
    }
    public override void Invalidate() { _slots.Clear(); base.Invalidate(); }

    protected override IComponent? Build()
    {
        var parts = new List<IComponent?>(); var slot = 0; var run = 0; var space = true;
        // Views are kept while text streams in, so that only the changed end is laid out again.
        Markdown Text(bool thinking, string text)
        {
            if (slot < _slots.Count && _slots[slot].Thinking == thinking) _slots[slot].View.SetText(Look.Transform(text));
            else { _slots.RemoveRange(slot, _slots.Count - slot); _slots.Add((thinking, thinking ? Look.Markdown(text, Look.Pad, 0, "thinkingText", italic: true) : Look.Markdown(text, Look.Pad, streaming: () => _stop == StopReason.Pending))); }
            return _slots[slot++].View;
        }
        void Add(IComponent c) { if (space) { parts.Add(new Spacer(1)); space = false; } parts.Add(c); }

        for (var i = 0; i < _content.Count; i++)
        {
            if (_content[i] is TextContent t && t.Text.Trim() is { Length: > 0 } text) Add(Text(false, text));
            else if (_content[i] is ThinkingContent)
            {
                var thoughts = new List<string>();
                for (; i < _content.Count && _content[i] is ThinkingContent x; i++) if (x.Thinking.Trim() is { Length: > 0 } s) thoughts.Add(s);
                i--;
                if (thoughts.Count == 0) continue;
                var index = run++; var hidden = _hidden.GetValueOrDefault(index, Look.HideThinking);
                IComponent c = hidden ? new Text(Look.Theme.Italic(Look.Fg("thinkingText", Look.ThinkingLabel)), Look.Pad, 0) : Text(true, string.Join("\n\n", thoughts));
                Add(new MouseRegion(c, e => { if (e is not { Type: MouseEventType.Click, Button: MouseButton.Left }) return null; _hidden[index] = !hidden; Refresh(); return MouseResult.Handled; }));
                space = true;
            }
        }
        var error = _stop switch
        {
            StopReason.Length => "Response was truncated before completion.",
            StopReason.Aborted when !_hasCalls => "Operation aborted",
            StopReason.Error when !_hasCalls => "Error: " + (_error ?? "Unknown error"),
            _ => null,
        };
        if (error is not null) { parts.Add(new Spacer(1)); parts.Add(new Text(Look.Lines("error", error), Look.Pad, 0)); }
        return Stack(parts);
    }

    public void ShowThinking() { _hidden.Clear(); Refresh(); }
    public override IReadOnlyList<string> Render(int width) => _hasCalls ? base.Render(width) : Zone(base.Render(width));
}

/// <summary>A tool call with its result.</summary>
sealed class ToolView(Look look, string name, ToolDefinition? tool, bool builtIn, string cwd, ToolRenderer? renderer = null) : View(look)
{
    JsonObject _args = [];
    ToolResult? _result; bool _partial = true; long? _started, _duration;

    public void SetArguments(JsonObject args) { _args = args; Refresh(); }
    public void Start() { _started ??= Environment.TickCount64; Refresh(); }
    public void Set(ToolResult result, bool partial, long? duration = null)
    {
        (_result, _partial) = (result, partial);
        if (!partial) _duration = duration ?? (_started is { } s ? Environment.TickCount64 - s : null);
        Refresh();
    }
    public bool IsDone => !_partial;
    /// <summary>Shows a running clock, so it has to be drawn again every second.</summary>
    public bool HasClock => _partial && _started is not null && name is "bash" or "powershell";
    protected override bool CanExpand => _result is not null;

    protected override IComponent? Build()
    {
        var failed = _result?.IsError == true;
        var box = new Box(Look.Pad, 1, Look.Bg(_partial ? "toolPendingBg" : failed ? "toolErrorBg" : "toolSuccessBg"));
        var context = new ToolRenderContext(name, _args, _result, _partial, Expanded, Look.Theme, cwd);
        IComponent? Custom(Func<ToolRenderContext, IComponent?>? render) { try { return render?.Invoke(context); } catch (Exception e) when (e is not OutOfMemoryException) { return null; } }

        box.AddChild(Custom(renderer?.Call ?? tool?.RenderCall) ?? new Text((builtIn ? ToolText.Call(Look, name, _args, cwd, Expanded) : null) ?? ToolText.Fallback(Look, tool?.Label ?? name, _args, Expanded), 0, 0));
        if (_result is not null)
        {
            var time = name is not ("bash" or "powershell") ? null : _duration is { } d ? "Took " + Look.Seconds(TimeSpan.FromMilliseconds(d)) : _partial && _started is { } s ? "Elapsed " + Look.Seconds(TimeSpan.FromMilliseconds(Environment.TickCount64 - s)) : null;
            foreach (var part in Custom(renderer?.Result ?? tool?.RenderResult) is { } own ? [own] : builtIn ? ToolText.Result(Look, name, _args, _result, _partial, Expanded, time) : ToolText.Plain(Look, _result.Content.PlainText(), 10, Expanded, _result.IsError)) box.AddChild(part);
        }
        var parts = new List<IComponent?> { new Spacer(1), box };
        if (Look.ShowImages && _result is not null) foreach (var i in _result.Content.OfType<ImageContent>()) { parts.Add(new Spacer(1)); parts.Add(new Image(i.Data, i.MimeType, Look.Fg("toolOutput"), new() { MaxWidthCells = Look.ImageWidth })); }
        return Stack(parts);
    }
}

/// <summary>How the built-in tools look.</summary>
static class ToolText
{
    static string Arg(JsonObject a, string name) => a[name].Str() ?? "";
    static string Title(Look l, string t) => l.Fg("toolTitle", l.Bold(t));

    static string PathOf(Look l, JsonObject a, string cwd, string fallback = "...")
    {
        var p = Arg(a, "path");
        if (p.Length == 0) return l.Fg("toolOutput", fallback);
        var shown = l.Accent(AppPaths.Display(p, cwd));
        if (!TerminalCapabilities.Current.Hyperlinks) return shown;
        try { return TerminalCapabilities.Hyperlink(shown, new Uri(ToolPaths.Resolve(p, cwd)).AbsoluteUri); } catch (Exception e) when (e is ArgumentException or UriFormatException or IOException) { return shown; }
    }

    public static string? Call(Look l, string name, JsonObject a, string cwd, bool expanded)
    {
        var limit = a["limit"].Int() is { } n ? l.Fg("toolOutput", $" limit {n}") : "";
        switch (name)
        {
            case "bash" or "powershell":
                return Title(l, $"{(name == "bash" ? "$" : "PS>")} {(Arg(a, "command") is { Length: > 0 } c ? c : "...")}") + (a["timeout"].Num() is { } t ? l.Muted($" (timeout {t}s)") : "");
            case "read":
                var (from, count) = (a["offset"].Int(), a["limit"].Int());
                var range = from is null && count is null ? "" : l.Fg("warning", $":{from ?? 1}" + (count is { } k ? $"-{(from ?? 1) + k - 1}" : ""));
                var file = Path.GetFileName(Arg(a, "path"));
                if (!expanded && file == "SKILL.md") return l.Fg("customMessageLabel", l.Bold("[skill]")) + " " + l.Fg("customMessageText", Path.GetFileName(Path.GetDirectoryName(Arg(a, "path"))) ?? file) + range + l.Dim($" ({AppKeys.Text("app.tools.expand")} to expand)");
                return Title(l, "read") + " " + PathOf(l, a, cwd) + range;
            case "edit": return Title(l, "edit") + " " + PathOf(l, a, cwd);
            case "write":
                var text = Arg(a, "content");
                if (text.Length == 0) return Title(l, "write") + " " + PathOf(l, a, cwd);
                var lines = l.Code(text.TrimEnd().Replace("\t", "   "), CodeLanguages.NameForPath(Arg(a, "path") ?? ""), "toolOutput"); var show = expanded ? lines.Count : Math.Min(10, lines.Count);
                return Title(l, "write") + " " + PathOf(l, a, cwd) + "\n\n" + string.Join('\n', lines.Take(show)) + (show < lines.Count ? "\n" + l.More(lines.Count - show) : "");
            case "ls": return Title(l, "ls") + " " + PathOf(l, a, cwd, ".") + limit;
            case "find": return Title(l, "find") + " " + l.Accent(Arg(a, "pattern")) + l.Fg("toolOutput", " in ") + PathOf(l, a, cwd, ".") + limit;
            case "grep": return Title(l, "grep") + " " + l.Accent($"/{Arg(a, "pattern")}/") + l.Fg("toolOutput", " in ") + PathOf(l, a, cwd, ".") + (Arg(a, "glob") is { Length: > 0 } g ? l.Fg("toolOutput", $" ({g})") : "") + limit;
            default: return null;
        }
    }

    public static string Fallback(Look l, string name, JsonObject args, bool expanded)
    {
        if (args.Count == 0) return Title(l, name);
        if (expanded) return Title(l, name) + "\n\n" + l.Lines("toolOutput", args.ToJsonString(Json.Indented));
        var one = string.Join(" ", args.Select(a => $"{a.Key}={(a.Value.Str() ?? a.Value?.ToJsonString() ?? "null").ReplaceLineEndings(" ")}"));
        return Title(l, name) + " " + l.Fg("toolOutput", AnsiText.Truncate(AnsiText.ReplaceControlCharacters(one), 200));
    }

    public static IEnumerable<IComponent> Plain(Look l, string output, int max, bool expanded, bool error)
    {
        output = AnsiText.NormalizeOutput(output).Trim('\n').TrimEnd();
        if (output.Length == 0) yield break;
        var lines = output.Split('\n'); var show = expanded || lines.Length <= max ? lines.Length : max;
        yield return new Spacer(1);
        yield return new Text(l.Lines(error ? "error" : "toolOutput", string.Join('\n', lines.Take(show))) + (show < lines.Length ? "\n" + l.More(lines.Length - show) : ""), 0, 0);
    }

    static string? TruncationNote(JsonNode? t) => t is null ? null : t.Get("firstLineExceedsLimit").Bool() == true ? $"First line exceeds the {Truncate.Size(Truncate.MaxBytes)} limit"
        : t.Get("truncatedBy").Str() == "lines" ? $"Truncated: showing {t.Get("outputLines").Int()} of {t.Get("totalLines").Int()} lines" : $"Truncated: {t.Get("outputLines").Int()} lines shown ({Truncate.Size(Truncate.MaxBytes)} limit)";

    public static IEnumerable<IComponent> Result(Look l, string name, JsonObject args, ToolResult r, bool partial, bool expanded, string? time)
    {
        var text = r.Content.PlainText(); var note = TruncationNote(r.Details.Get("truncation"));
        IComponent Warn(string s) => new Text("\n" + l.Fg("warning", $"[{s}]"), 0, 0);
        switch (name)
        {
            case "bash" or "powershell":
                var output = AnsiText.NormalizeOutput(text).TrimEnd(); var full = r.Details.Get("fullOutputPath").Str();
                // The model's own note about the full output says the same as the line below.
                if (!partial && full is not null && output.EndsWith(']') && output.LastIndexOf("\n\n[", StringComparison.Ordinal) is >= 0 and var at && output[at..].Contains(full)) output = output[..at].TrimEnd();
                if (output.Trim().Length > 0)
                {
                    yield return new Spacer(1);
                    var styled = l.Lines("toolOutput", output.Trim('\n'));
                    yield return expanded ? new Text(styled, 0, 0) : new Preview(styled, 5, true, n => l.More(n, "earlier"));
                }
                if (string.Join(". ", new[] { full is null ? null : "Full output: " + full, note }.OfType<string>()) is { Length: > 0 } w) yield return Warn(w);
                if (time is not null) yield return new Text("\n" + l.Muted(time), 0, 0);
                break;
            case "read":
                if (r.Details.Get("imageUnsupportedByModel").Str() is { } model) yield return Warn($"{model} does not support images; it saw a placeholder instead");
                if (r.IsError) { foreach (var c in Plain(l, text, 10, expanded, true)) yield return c; break; }
                if (!expanded || text.Length == 0) break;
                yield return new Spacer(1);
                yield return new Text(string.Join('\n', l.Code(text.TrimEnd().Replace("\t", "   "), CodeLanguages.NameForPath(Arg(args, "path") ?? ""), "toolOutput")), 0, 0);
                if (note is not null) yield return Warn(note);
                break;
            case "edit" when !r.IsError && r.Details.Get("diff").Str() is { } diff:
                yield return new Spacer(1); yield return new Text(DiffText(l, diff), 0, 0); break;
            case "write" when !r.IsError: break;
            default:
                foreach (var c in Plain(l, text, name switch { "grep" => 15, "ls" or "find" => 20, _ => 10 }, expanded, r.IsError)) yield return c;
                break;
        }
    }

    /// <summary>Colors a diff. When one line was replaced by one other, the part that differs is marked.</summary>
    public static string DiffText(Look l, string diff)
    {
        var lines = diff.Replace("\t", "   ").Split('\n'); var r = new List<string>();
        bool Is(int i, char c) => i >= 0 && i < lines.Length && lines[i].Length > 0 && lines[i][0] == c;
        for (var i = 0; i < lines.Length; i++)
        {
            if (Is(i, '-') && !Is(i - 1, '-') && Is(i + 1, '+') && !Is(i + 2, '+') && Split(lines[i]) is { } a && Split(lines[i + 1]) is { } b)
            {
                var (x, y) = Mark(a.Text, b.Text);
                r.Add(l.Fg("toolDiffRemoved", a.Head + x)); r.Add(l.Fg("toolDiffAdded", b.Head + y)); i++;
            }
            else r.Add(l.Fg(Is(i, '-') ? "toolDiffRemoved" : Is(i, '+') ? "toolDiffAdded" : "toolDiffContext", lines[i]));
        }
        return string.Join('\n', r);
        static (string Head, string Text)? Split(string s) { var m = Regex.Match(s, @"^([+-]\s*\d+ )(.*)$"); return m.Success ? (m.Groups[1].Value, m.Groups[2].Value) : null; }
        static (string, string) Mark(string a, string b)
        {
            int start = 0, end = 0;
            while (start < a.Length && start < b.Length && a[start] == b[start]) start++;
            while (end < a.Length - start && end < b.Length - start && a[^(end + 1)] == b[^(end + 1)]) end++;
            // Whole words read better, and keep characters of several code units together.
            while (start > 0 && char.IsLetterOrDigit(a[start - 1]) | char.IsSurrogate(a[start - 1])) start--;
            while (end > 0 && char.IsLetterOrDigit(a[^end]) | char.IsSurrogate(a[^end])) end--;
            string Paint(string s) => s.Length - start - end <= 0 ? s : s[..start] + "\x1b[7m" + s[start..^end] + "\x1b[27m" + s[^end..];
            return start + end == 0 ? (a, b) : (Paint(a), Paint(b));
        }
    }
}

/// <summary>A command that the user ran with <c>!</c>.</summary>
sealed class BashView(Look look, string command, bool excluded) : View(look)
{
    readonly System.Text.StringBuilder _output = new();
    BashExecutionMessage? _done;
    public void Append(string chunk) { _output.Append(chunk); if (_output.Length > 400_000) _output.Remove(0, _output.Length - 200_000); Refresh(); }
    public void Finish(BashExecutionMessage m) { _done = m; Refresh(); }
    protected override bool CanExpand => true;

    protected override IComponent? Build()
    {
        var color = excluded ? "dim" : "bashMode";
        var output = AnsiText.NormalizeOutput(_done?.Output ?? _output.ToString()).TrimEnd();
        var parts = new List<IComponent?> { new Spacer(1), new Border(Look.Fg(color)), new Text(Look.Fg(color, Look.Bold("$ " + command)), Look.Pad, 0) };
        if (output.Length > 0)
        {
            var lines = Look.Lines("muted", output);
            var body = new Box(Look.Pad, 0); body.AddChild(new Spacer(1)); body.AddChild(Expanded ? new Text(lines, 0, 0) : new Preview(lines, 20, true, n => Look.More(n, "earlier"))); parts.Add(body);
        }
        var status = _done switch
        {
            null => Look.Muted($"Running... ({AppKeys.Text("app.interrupt")} to cancel)"),
            { Cancelled: true } => Look.Fg("warning", "(cancelled)"),
            { ExitCode: not (null or 0) and var code } => Look.Fg("error", $"(exit {code})"),
            _ => "",
        };
        if (_done?.Truncated == true) status = (status + "\n" + Look.Fg("warning", "Output truncated." + (_done.FullOutputPath is { } f ? " Full output: " + f : ""))).Trim('\n');
        if (status.Length > 0) parts.Add(new Text("\n" + status, Look.Pad, 0));
        parts.Add(new Border(Look.Fg(color)));
        return Stack(parts);
    }
}

/// <summary>A summary that replaced earlier messages.</summary>
sealed class SummaryView(Look look, string label, string title, string summary) : View(look)
{
    protected override bool CanExpand => true;
    protected override IComponent? Build()
    {
        var box = new Box(Look.Pad, 1, Look.Bg("customMessageBg"));
        box.AddChild(new Text(Look.Fg("customMessageLabel", Look.Bold($"[{label}]")), 0, 0)); box.AddChild(new Spacer(1));
        if (Expanded) { box.AddChild(new Text(Look.Fg("customMessageText", Look.Bold(title)), 0, 0)); box.AddChild(new Spacer(1)); box.AddChild(Look.Markdown(summary, 0, 0, "customMessageText", streaming: () => false)); }
        else box.AddChild(new Text(Look.Fg("customMessageText", title + " (") + Look.Dim(AppKeys.Text("app.tools.expand")) + Look.Fg("customMessageText", " to expand)"), 0, 0));
        return Stack(new Spacer(1), box);
    }
}

sealed class CustomView(Look look, CustomMessage m, Func<CustomMessageView, ITheme, IComponent?>? render) : View(look)
{
    protected override bool CanExpand => true;
    protected override IComponent? Build()
    {
        try { if (render?.Invoke(new(m.CustomType, m.Content, m.Details, Expanded), Look.Theme) is { } own) return Stack(new Spacer(1), own); }
        catch (Exception e) when (e is not OutOfMemoryException) { } // The plain form still shows the message
        var box = new Box(Look.Pad, 1, Look.Bg("customMessageBg"));
        box.AddChild(new Text(Look.Fg("customMessageLabel", Look.Bold($"[{m.CustomType}]")), 0, 0)); box.AddChild(new Spacer(1));
        box.AddChild(Look.Markdown(m.Content.PlainText(), 0, 0, "customMessageText"));
        return Stack(new Spacer(1), box);
    }
}

sealed class EntryView(Look look, JsonNode? data, Func<JsonNode?, ITheme, IComponent?> render) : View(look)
{
    protected override IComponent? Build() { try { return render(data, Look.Theme) is { } c ? Stack(new Spacer(1), c) : null; } catch (Exception e) when (e is not OutOfMemoryException) { return new Text(Look.Fg("error", "This entry could not be shown: " + e.Message), 1, 0); } }
}
