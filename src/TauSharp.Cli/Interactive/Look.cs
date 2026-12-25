using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

/// <summary>The active theme. Extensions and components keep this object, so a theme change reaches them.</summary>
sealed class LiveTheme : ITheme
{
    public Theme Current { get; set; } = Theme.Dark;
    public string Name => Current.Name;
    public bool IsDark => Current.IsDark;
    public string Fg(string color, string text) => Current.Fg(color, text);
    public string Bg(string color, string text) => Current.Bg(color, text);
    public string Bold(string text) => Current.Bold(text);
    public string Italic(string text) => Current.Italic(text);
}

/// <summary>What components need to draw themselves: colors, display settings and hints.</summary>
sealed class Look
{
    public LiveTheme Theme { get; } = new();
    public bool HideThinking, ShowImages = true, Expanded, ShowLinkUrls;
    public int ImageWidth = 60, Pad = 1;
    public MermaidMode Mermaid = MermaidMode.Streaming;
    public string CodeIndent = "  ", ThinkingLabel = "Thinking...";
    /// <summary>Lets extensions rewrite Markdown before it is shown.</summary>
    public Func<string, string> Transform = t => t;

    public void Read(Settings s)
    {
        (HideThinking, ShowImages, ShowLinkUrls) = (s.Bool("hideThinkingBlock"), s.Bool("terminal.showImages", true), s.Bool("markdown.showLinkUrls"));
        (ImageWidth, Pad, CodeIndent) = (Math.Max(1, s.Int("terminal.imageWidthCells", 60)), Math.Clamp(s.Int("outputPad", 1), 0, 1), s.Str("markdown.codeBlockIndent", "  "));
        Mermaid = Enum.TryParse<MermaidMode>(s.Str("markdown.mermaid"), true, out var m) ? m : MermaidMode.Streaming;
    }

    public string Fg(string color, string text) => Theme.Fg(color, text);
    public Func<string, string> Fg(string color) => t => Theme.Fg(color, t);
    public Func<string, string> Bg(string color) => t => Theme.Bg(color, t);
    public string Bold(string text) => Theme.Bold(text);
    public string Dim(string text) => Fg("dim", text);
    public string Muted(string text) => Fg("muted", text);
    public string Accent(string text) => Fg("accent", text);

    public string Key(string key, string what) => Dim(key) + Muted(" " + what);
    public string Hint(string id, string what) => Key(AppKeys.Text(id), what);
    public string More(int lines, string what = "more") => Muted($"... ({lines} {what} lines, ") + Hint("app.tools.expand", "to expand") + Muted(")");

    /// <summary>Colors every line, because styles end at line breaks.</summary>
    public string Lines(string color, string text) => string.Join('\n', text.Split('\n').Select(l => Fg(color, l)));

    public SelectListTheme SelectList => new() { SelectedText = Fg("accent"), Description = Fg("muted"), ScrollInfo = Fg("muted"), NoMatch = Fg("muted") };
    public SettingsListTheme SettingsList => new() { Label = (t, s) => s ? Accent(t) : t, Value = (t, s) => s ? Accent(t) : Muted(t), Description = Fg("dim"), Hint = Fg("dim"), Cursor = Accent("→ ") };

    /// <summary>The colored lines of some code.</summary>
    public IReadOnlyList<string> Code(string code, string? language, string plain = "mdCodeBlock") => CodeHighlighter.Highlight(code, language, new()
    {
        Text = Fg(plain), Comment = Fg("syntaxComment"), Keyword = Fg("syntaxKeyword"), Function = Fg("syntaxFunction"), Variable = Fg("syntaxVariable"), String = Fg("syntaxString"),
        Number = Fg("syntaxNumber"), Type = Fg("syntaxType"), Operator = Fg("syntaxOperator"), Punctuation = Fg("syntaxPunctuation"), Added = Fg("toolDiffAdded"), Removed = Fg("toolDiffRemoved"),
    });

    public MarkdownTheme MarkdownTheme => new()
    {
        Heading = Fg("mdHeading"), Link = Fg("mdLink"), LinkUrl = Fg("mdLinkUrl"), Code = Fg("mdCode"), CodeBlock = Fg("mdCodeBlock"), CodeBlockBorder = Fg("mdCodeBlockBorder"),
        Quote = Fg("mdQuote"), QuoteBorder = Fg("mdQuoteBorder"), Hr = Fg("mdHr"), ListBullet = Fg("mdListBullet"), Bold = Theme.Bold, Italic = Theme.Italic,
        Strikethrough = t => $"\x1b[9m{t}\x1b[29m", Underline = t => $"\x1b[4m{t}\x1b[24m",
        HighlightCode = (code, language) => Code(code, language), CodeBlockIndent = CodeIndent, ShowLinkUrls = ShowLinkUrls,
    };

    /// <param name="streaming">Whether more of the text will come, asked when it is drawn. Null does not draw diagrams.</param>
    public Markdown Markdown(string text, int padX, int padY = 0, string? color = null, string? background = null, bool italic = false, Func<bool>? streaming = null) =>
        new(Transform(text), padX, padY, MarkdownTheme, color is null && background is null ? null : new() { Color = color is null ? null : Fg(color), Background = background is null ? null : Bg(background), Italic = italic },
            streaming is null ? null : new() { Transform = (t, width) => Diagrams(t, width, streaming()) });

    string Diagrams(string text, int width, bool streaming) => Mermaid == MermaidMode.Off || Mermaid == MermaidMode.Final && streaming ? text : MermaidMarkdown.Transform(text, width, new()
    {
        IsStreaming = streaming,
        Theme = new() { Border = Fg("borderMuted"), Text = Fg("text"), Edge = Fg("accent"), EdgeLabel = Fg("text"), Title = t => Bold(Accent(t)), Warning = Fg("warning") },
    });

    public static string Tokens(long n) => n < 1000 ? n.ToString() : n < 10_000 ? $"{n / 1000.0:0.0}k" : n < 1_000_000 ? $"{n / 1000}k" : n < 10_000_000 ? $"{n / 1_000_000.0:0.0}M" : $"{n / 1_000_000}M";

    public static string Seconds(TimeSpan t) => t.TotalSeconds < 60 ? $"{t.TotalSeconds:0.0}s" : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes}m {t.Seconds}s" : $"{(int)t.TotalHours}h {t.Minutes}m";

    public static string Age(DateTimeOffset t)
    {
        var d = DateTimeOffset.Now - t;
        return d.TotalMinutes < 1 ? "now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes}m" : d.TotalDays < 1 ? $"{(int)d.TotalHours}h" : d.TotalDays < 7 ? $"{(int)d.TotalDays}d" : d.TotalDays < 30 ? $"{(int)(d.TotalDays / 7)}w" : d.TotalDays < 365 ? $"{(int)(d.TotalDays / 30)}mo" : $"{(int)(d.TotalDays / 365)}y";
    }
}

/// <summary>Chooses the theme from the settings and the terminal's own colors.</summary>
static class ThemeChoice
{
    /// <summary>The theme for a setting: a name, <c>light/dark</c> as a pair of names, or <c>system</c>.</summary>
    public static Theme Pick(string setting, IReadOnlyList<Theme> themes, TerminalColors? terminal)
    {
        var dark = terminal?.Background is not { } b || 0.2126 * b.R + 0.7152 * b.G + 0.0722 * b.B < 128;
        if (setting.Split('/') is [var light, var other]) setting = dark ? other : light;
        return themes.FirstOrDefault(t => t.Name == setting) ?? (terminal is null ? Theme.Dark : FromTerminal(terminal, dark));
    }

    // Accents come from the terminal's palette where they are readable, backgrounds are tints of its background.
    static Theme FromTerminal(TerminalColors c, bool dark)
    {
        var basis = dark ? Theme.Dark : Theme.Light;
        if (c.Background is not { } bg) return basis;
        static ThemeColor To(RgbColor x) => new((byte)Math.Clamp(x.R, 0, 255), (byte)Math.Clamp(x.G, 0, 255), (byte)Math.Clamp(x.B, 0, 255));
        static double Light(double v) { v /= 255; return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        static double Luminance(ThemeColor x) => 0.2126 * Light(x.R) + 0.7152 * Light(x.G) + 0.0722 * Light(x.B);
        var back = To(bg);
        double Contrast(ThemeColor x) { var (a, b) = (Luminance(x), Luminance(back)); return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05); }
        ThemeColor Mix(ThemeColor x, double amount) => new((byte)(back.R + (x.R - back.R) * amount), (byte)(back.G + (x.G - back.G) * amount), (byte)(back.B + (x.B - back.B) * amount));

        var changes = new Dictionary<string, ThemeColor>();
        if (c.Palette is { Count: >= 16 } p)
        {
            var hues = new (int Index, string[] Names)[]
            {
                (1, ["error", "toolDiffRemoved"]), (2, ["success", "toolDiffAdded", "mdCodeBlock", "syntaxNumber", "bashMode"]), (3, ["warning", "mdHeading", "syntaxFunction"]),
                (4, ["border", "mdLink", "syntaxKeyword"]), (5, ["accent", "borderAccent", "mdCode", "mdListBullet", "customMessageLabel", "syntaxType"]), (6, ["syntaxVariable"]),
            };
            foreach (var (i, names) in hues)
                // The bright variant when the normal one is hard to read, else the built-in color.
                if (new[] { To(p[i]), To(p[i + 8]) }.Where(x => Contrast(x) >= 4.5).Select(x => (ThemeColor?)x).FirstOrDefault() is { } color) foreach (var n in names) changes[n] = color;
        }
        ThemeColor Of(string n) => changes.TryGetValue(n, out var x) ? x : basis[n];
        var t = dark ? 0.22 : 0.16;
        foreach (var (name, from) in new[] { ("selectedBg", "border"), ("userMessageBg", "border"), ("customMessageBg", "accent"), ("toolSuccessBg", "success"), ("toolErrorBg", "error"), ("searchMatchBg", "warning") }) changes[name] = Mix(Of(from), t);
        changes["toolPendingBg"] = Mix(Of("muted"), t);
        if (c.Foreground is not null) foreach (var n in new[] { "text", "userMessageText", "toolTitle" }) changes[n] = new(0, 0, 0, null, true);
        return Theme.With(basis, "system", changes);
    }
}
