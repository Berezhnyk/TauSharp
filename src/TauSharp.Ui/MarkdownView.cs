using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using System.Windows.Input;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Inline = Avalonia.Controls.Documents.Inline;

namespace TauSharp.Ui;

/// <summary>
/// Shows markdown with native controls. While text streams in, only the blocks whose source changed are built again.
/// Raw HTML is shown as text, and images from the web are shown as links, so that a reply cannot load anything by itself.
/// </summary>
public sealed class MarkdownView : StackPanel
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<MarkdownView, string?>(nameof(Text));
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseTaskLists().UseAutoLinks().UseEmphasisExtras().Build();
    /// <summary>Turns "#7" into a link to that thread. Without it, the text stays as it is.</summary>
    public static readonly StyledProperty<IThreadLinks?> ThreadsProperty = AvaloniaProperty.Register<MarkdownView, IThreadLinks?>(nameof(Threads));
    /// <summary>Opens the file that a link leads to, given its target. Without it, such links stay text.</summary>
    public static readonly StyledProperty<ICommand?> OpenFileProperty = AvaloniaProperty.Register<MarkdownView, ICommand?>(nameof(OpenFile));
    private readonly List<string> _sources = [];

    static MarkdownView()
    {
        TextProperty.Changed.AddClassHandler<MarkdownView>((v, _) => v.Update());
        ThreadsProperty.Changed.AddClassHandler<MarkdownView>((v, _) => { v._sources.Clear(); v.Children.Clear(); v.Update(); });
        OpenFileProperty.Changed.AddClassHandler<MarkdownView>((v, _) => { v._sources.Clear(); v.Children.Clear(); v.Update(); });
    }

    public MarkdownView() => Spacing = 12;

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public ICommand? OpenFile { get => GetValue(OpenFileProperty); set => SetValue(OpenFileProperty, value); }
    public IThreadLinks? Threads { get => GetValue(ThreadsProperty); set => SetValue(ThreadsProperty, value); }

    private void Update()
    {
        var text = Text ?? "";
        var document = Markdown.Parse(text, Pipeline);
        var blocks = document.Where(b => b is not LinkReferenceDefinitionGroup).ToList();
        for (var i = 0; i < blocks.Count; i++)
        {
            var span = blocks[i].Span;
            // Reference links can change when their definition arrives later, so a block that has brackets is keyed on the whole text.
            var source = span.IsEmpty || span.End >= text.Length ? text : text.Substring(span.Start, span.Length);
            if (document.OfType<LinkReferenceDefinitionGroup>().Any() && source.Contains('[')) source += "\0" + text.Length;
            if (i < _sources.Count && _sources[i] == source) continue;
            var control = Block(blocks[i]);
            if (i < _sources.Count) { _sources[i] = source; Children[i] = control; }
            else { _sources.Add(source); Children.Add(control); }
        }
        while (Children.Count > blocks.Count) { Children.RemoveAt(Children.Count - 1); _sources.RemoveAt(_sources.Count - 1); }
    }

    private SelectableTextBlock TextBlockFor(ContainerInline? inlines, params string[] classes)
    {
        var t = new LinkedTextBlock { TextWrapping = TextWrapping.Wrap, Inlines = [] };
        t.Classes.Add("md");
        t.Classes.AddRange(classes);
        if (inlines is not null) foreach (var i in inlines) Add(t.Inlines!, i);
        return t;
    }

    private Control Block(Block block)
    {
        switch (block)
        {
            case HeadingBlock h: return TextBlockFor(h.Inline, h.Level <= 2 ? "h2" : "h3");
            case ParagraphBlock p: return TextBlockFor(p.Inline);
            case FencedCodeBlock f: return new CodeView { Language = f.Info, Code = f.Lines.ToString() };
            case CodeBlock c: return new CodeView { Code = c.Lines.ToString() };
            case HtmlBlock html: return new CodeView { Code = html.Lines.ToString() };
            case ThematicBreakBlock: return new Border { Height = 1, Margin = new(0, 8) }.With("rule");
            case QuoteBlock q: return new Border { Child = Stack(q) }.With("quote");
            case ListBlock list: return List(list);
            case Table table: return TableOf(table);
            case ContainerBlock container: return Stack(container);
            case LeafBlock leaf: return TextBlockFor(leaf.Inline);
            default: return new Panel();
        }
    }

    private StackPanel Stack(ContainerBlock blocks, double spacing = 8)
    {
        var s = new StackPanel { Spacing = spacing };
        foreach (var b in blocks) s.Children.Add(Block(b));
        return s;
    }

    private Control List(ListBlock list)
    {
        var grid = new Grid { ColumnDefinitions = new("Auto,*"), RowSpacing = list.IsLoose ? 10 : 5, ColumnSpacing = 10 };
        // Copied text shows how deep a nested list is.
        var indent = "";
        for (var parent = list.Parent; parent is not null; parent = parent.Parent) if (parent is ListItemBlock) indent += "  ";
        var number = int.TryParse(list.OrderedStart, out var n) ? n : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new(GridLength.Auto));
            var marker = new TextBlock { Text = list.IsOrdered ? $"{number++}." : "•", HorizontalAlignment = HorizontalAlignment.Right }.With("md", "marker");
            var body = Stack(item, 6);
            SelectionArea.SetLead(body, $"{(row == 0 && indent == "" ? "\n\n" : "\n")}{indent}{(list.IsOrdered ? marker.Text : "-")} ");
            Grid.SetRow(marker, row);
            Grid.SetRow(body, row);
            Grid.SetColumn(body, 1);
            grid.Children.Add(marker);
            grid.Children.Add(body);
        }
        return grid;
    }

    private Control TableOf(Table table)
    {
        var grid = new Grid();
        var columns = table.OfType<TableRow>().Select(r => r.Count).DefaultIfEmpty(1).Max();
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new(GridLength.Auto) { MaxWidth = 420 });
        foreach (var row in table.OfType<TableRow>())
        {
            var r = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new(GridLength.Auto));
            foreach (var (cell, c) in row.OfType<TableCell>().Select((cell, c) => (cell, c)))
            {
                var border = new Border { Child = Stack(cell, 4) }.With(row.IsHeader ? "cellHeader" : "cell");
                SelectionArea.SetLead(border, c > 0 ? "\t" : r > 0 ? "\n" : "\n\n");
                Grid.SetRow(border, r);
                Grid.SetColumn(border, c);
                grid.Children.Add(border);
            }
        }
        return new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    private void Add(InlineCollection target, Markdig.Syntax.Inlines.Inline inline)
    {
        switch (inline)
        {
            case LiteralInline l: ThreadMentions.Add(target, l.Content.ToString(), Threads); break;
            case CodeInline c: target.Add(new Run(c.Content).With("code")); break;
            case LineBreakInline b: if (b.IsHard) target.Add(new LineBreak()); else target.Add(new Run(" ")); break;
            case HtmlEntityInline e: target.Add(new Run(e.Transcoded.ToString())); break;
            case HtmlInline h: target.Add(new Run(h.Tag)); break;
            case TaskList t: target.Add(new Run(t.Checked ? "☑ " : "☐ ")); break;
            case AutolinkInline a: target.Add(LinkTo(a.IsEmail ? "mailto:" + a.Url : a.Url, a.Url)); break;
            case LinkInline link:
                var label = string.Concat(link.Descendants<LiteralInline>().Select(x => x.Content.ToString()).Concat(link.Descendants<CodeInline>().Select(x => x.Content)));
                target.Add(LinkTo(link.Url, label.Length > 0 ? label : link.Url ?? ""));
                break;
            case EmphasisInline e:
                var span = new Span();
                if (e.DelimiterChar == '~') span.TextDecorations = TextDecorations.Strikethrough;
                else if (e.DelimiterCount >= 2) span.FontWeight = FontWeight.SemiBold;
                else span.FontStyle = FontStyle.Italic;
                foreach (var child in e) Add(span.Inlines, child);
                target.Add(span);
                break;
            case ContainerInline container: foreach (var child in container) Add(target, child); break;
        }
    }

    private Inline LinkTo(string? url, string label)
    {
        // A drive letter looks like a scheme, and so does "Cart.cs" in "Cart.cs:12".
        if (OpenFile is { } open && url is { Length: > 0 } && url[0] != '#' && (!Uri.TryCreate(url, UriKind.Absolute, out var file) || file.IsFile || file.Scheme.Contains('.'))) return Link(label, url, _ => open.Execute(url));
        // Only web and mail addresses open. Anything else stays text with its target visible.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto"))
            return new Run(url is null || url == label ? label : $"{label} ({url})");
        return Link(label, uri.AbsoluteUri, async button => { if (TopLevel.GetTopLevel(button) is { } top) await top.Launcher.LaunchUriAsync(uri); });
    }

    internal static Inline Link(string label, string tip, Action<Button> open)
    {
        var button = new InlineLink { Content = new TextBlock { Text = label }.With("link"), Cursor = new Cursor(StandardCursorType.Hand) }.With("inlineLink");
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => open(button);
        return new InlineUIContainer(button) { BaselineAlignment = BaselineAlignment.Baseline };
    }
}

/// <summary>A link inside a line of text. It tells the line where its own letters stand, so that both share one baseline.</summary>
internal sealed class InlineLink : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Notices and headings have their own size.
        if (this.GetVisualParent() is not TextBlock line) return;
        Bind(FontSizeProperty, line.GetObservable(TextBlock.FontSizeProperty));
        Bind(FontWeightProperty, line.GetObservable(TextBlock.FontWeightProperty));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        if (Content is TextBlock text) TextBlock.SetBaselineOffset(this, text.TextLayout.Baseline);
        return size;
    }
}

internal static class ControlExtensions
{
    public static T With<T>(this T element, params string[] classes) where T : StyledElement { element.Classes.AddRange(classes); return element; }
}

/// <summary>A highlighted code block with a copy button.</summary>
public sealed class CodeView : Border
{
    private readonly SelectableTextBlock _text = new SelectableTextBlock { TextWrapping = TextWrapping.NoWrap }.With("codeText");
    private readonly TextBlock _language = new TextBlock { VerticalAlignment = VerticalAlignment.Center }.With("small", "muted");
    private string _code = "";
    private string? _lang;

    public CodeView()
    {
        Classes.Add("codeBlock");
        var copy = new Button { Content = new Icon { NameKey = "copy", Size = 14 } }.With("icon");
        ToolTip.SetTip(copy, "Copy code");
        Avalonia.Automation.AutomationProperties.SetName(copy, "Copy code");
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(_code);
            copy.Content = new Icon { NameKey = "check", Size = 14 };
            await Task.Delay(1400);
            copy.Content = new Icon { NameKey = "copy", Size = 14 };
        };
        var head = new DockPanel { Children = { copy, _language }, Margin = new(14, 4, 6, 0) };
        DockPanel.SetDock(copy, Dock.Right);
        var scroll = new ScrollViewer { Content = _text, Padding = new(14, 2, 14, 14), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        DockPanel.SetDock(head, Dock.Top);
        Child = new DockPanel { Children = { head, scroll } };
    }

    public string? Language { get => _lang; set { _lang = value; _language.Text = string.IsNullOrWhiteSpace(value) ? "text" : value; Build(); } }
    public string Code { get => _code; set { _code = value; Build(); } }

    private void Build()
    {
        var inlines = new InlineCollection();
        foreach (var t in CodeHighlighter.Tokenize(_code, _lang))
        {
            var run = new Run(_code.Substring(t.Start, t.Length));
            if (t.Kind != TokenKind.Plain) run.Classes.Add("tok" + t.Kind);
            inlines.Add(run);
        }
        _text.Inlines = inlines;
    }
}
