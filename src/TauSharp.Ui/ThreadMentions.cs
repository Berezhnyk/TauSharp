using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;

namespace TauSharp.Ui;

/// <summary>The threads that a text can mention.</summary>
public interface IThreadLinks
{
    /// <summary>The title of a thread, or null when there is none with this number.</summary>
    string? TitleOf(int id);
    void Open(int id);
}

/// <summary>Finds threads in text, such as "Thread #8" or "threads #7 and #8", and shows them as links.</summary>
public static partial class ThreadMentions
{
    // A number after one of these words is something on GitHub. In "PRs #3 and #4" that goes for the whole list.
    [GeneratedRegex(@"(?<![\w/&#])(?:(?<other>(?:PRs?|MRs?|pull requests?|merge requests?|pull|issues?|bugs?|tickets?|discussions?|fix(?:es|ed)?|close[sd]?)\s+)|(?<word>threads?\s+))?(?<list>#\d{1,6}\b(?:(?:\s*,\s*(?:and\s+|or\s+)?|\s+and\s+|\s+or\s+|\s*[&+]\s*)#\d{1,6}\b)*)", RegexOptions.IgnoreCase)]
    private static partial Regex Mentions();
    [GeneratedRegex(@"#(\d+)")] private static partial Regex Number();

    /// <summary>Splits text into plain parts and mentions of threads that exist.</summary>
    public static IEnumerable<(string Text, int? Thread)> Split(string text, Func<int, bool> exists)
    {
        var at = 0;
        foreach (Match m in Mentions().Matches(text))
        {
            if (m.Groups["other"].Success) continue;
            var numbers = Number().Matches(m.Groups["list"].Value);
            foreach (Match n in numbers)
            {
                if (!int.TryParse(n.Groups[1].Value, out var id) || !exists(id)) continue;
                // "Thread #8" is one link. In a list, each number is its own.
                var start = numbers.Count == 1 ? m.Index : m.Groups["list"].Index + n.Index;
                if (start > at) yield return (text[at..start], null);
                at = m.Groups["list"].Index + n.Index + n.Length;
                yield return (text[start..at], id);
            }
        }
        if (at < text.Length) yield return (text[at..], null);
    }

    public static void Add(InlineCollection target, string text, IThreadLinks? threads)
    {
        if (threads is null || !text.Contains('#')) { target.Add(new Run(text)); return; }
        foreach (var (part, thread) in Split(text, id => threads.TitleOf(id) is not null))
            target.Add(thread is { } id ? MarkdownView.Link(part, $"Open thread #{id}: {threads.TitleOf(id)}", _ => threads.Open(id)) : new Run(part));
    }
}

/// <summary>
/// Text that can be selected with a mouse. A finger scrolls instead: by itself, a <see cref="SelectableTextBlock"/> takes every touch and selects
/// while the page moves. Where <see cref="InputElement.Focusable"/> is off, as in the phone app, nothing selects.
/// </summary>
public class ReadingText : SelectableTextBlock
{
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    // Unhandled, the touch goes on to what the text is in, which can scroll or notice a long press.
    protected override void OnPointerPressed(PointerPressedEventArgs e) { if (Selects(e)) base.OnPointerPressed(e); }
    // A touch belongs to what it began on, so the moves come here even so.
    protected override void OnPointerMoved(PointerEventArgs e) { if (Selects(e)) base.OnPointerMoved(e); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { if (Selects(e)) base.OnPointerReleased(e); }

    private bool Selects(PointerEventArgs e) => Focusable && e.Pointer.Type != PointerType.Touch;
}

/// <summary>Text that can be selected. A link is a control inside it, which copies as nothing by itself, so its words are put back.</summary>
public class LinkedTextBlock : ReadingText
{
    private const char Placeholder = '\uFFFC';

    /// <summary>What stands behind inline code. The text draws it itself, because the background of a run would cover the selection.</summary>
    public static readonly StyledProperty<IBrush?> CodeBackgroundProperty = AvaloniaProperty.Register<LinkedTextBlock, IBrush?>(nameof(CodeBackground));

    static LinkedTextBlock() => AffectsRender<LinkedTextBlock>(CodeBackgroundProperty);

    public LinkedTextBlock()
    {
        Bind(CodeBackgroundProperty, this.GetResourceObservable("Sunken"));
        CopyingToClipboard += OnCopying;
    }

    public IBrush? CodeBackground { get => GetValue(CodeBackgroundProperty); set => SetValue(CodeBackgroundProperty, value); }

    private async void OnCopying(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        // The area copies the selection when it goes on in other texts.
        if (SelectionArea.HasSeveralAround(this) || !SelectedText.Contains(Placeholder) || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        e.Handled = true;
        await clipboard.SetTextAsync(SelectedWords);
    }

    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        if (CodeBackground is { } brush)
            foreach (var (run, start) in CodeRuns(Inlines, 0))
                foreach (var part in TextLayout.HitTestTextRange(start, run.Text!.Length))
                {
                    // The range is as high as the line, and the background only as high as the letters.
                    double top = 0, baseline = 0;
                    foreach (var line in TextLayout.TextLines) { baseline = top + line.Baseline; top += line.Height; if (part.Center.Y < top) break; }
                    context.FillRectangle(brush, new Rect(part.X, baseline - run.FontSize * 1.02, part.Width, run.FontSize * 1.32).Translate(origin));
                }
        base.RenderTextLayout(context, origin);
    }

    /// <summary>The pieces of inline code and where they start.</summary>
    private static IEnumerable<(Run Run, int Start)> CodeRuns(InlineCollection? inlines, int at)
    {
        foreach (var i in inlines ?? [])
        {
            if (i is Run { Text.Length: > 0 } run && run.Classes.Contains("code")) yield return (run, at);
            if (i is Span span) foreach (var inner in CodeRuns(span.Inlines, at)) yield return inner;
            at += LengthOf(i);
        }
    }

    private static int LengthOf(Inline inline) => inline switch
    {
        Run r => r.Text?.Length ?? 0,
        Span s => s.Inlines.Sum(LengthOf),
        LineBreak => Environment.NewLine.Length,
        _ => 1,
    };

    /// <summary>The selected text, with the words of its links.</summary>
    public string SelectedWords
    {
        get
        {
            var before = (Inlines?.Text ?? "")[..Math.Min(SelectionStart, SelectionEnd)].Count(c => c == Placeholder);
            using var labels = Labels(Inlines).Skip(before).GetEnumerator();
            return string.Concat(SelectedText.Select(c => c == Placeholder && labels.MoveNext() ? labels.Current : c.ToString()));
        }
    }

    private static IEnumerable<string> Labels(InlineCollection? inlines) => (inlines ?? []).SelectMany(i => i switch
    {
        InlineUIContainer c => [((c.Child as ContentControl)?.Content as TextBlock)?.Text ?? ""],
        Span s => Labels(s.Inlines),
        _ => Enumerable.Empty<string>(),
    });
}

/// <summary>Plain text that can be selected, with links to the threads it mentions.</summary>
public sealed class MentionText : LinkedTextBlock
{
    public static readonly StyledProperty<string?> SourceProperty = AvaloniaProperty.Register<MentionText, string?>(nameof(Source));
    public static readonly StyledProperty<IThreadLinks?> ThreadsProperty = AvaloniaProperty.Register<MentionText, IThreadLinks?>(nameof(Threads));

    static MentionText()
    {
        SourceProperty.Changed.AddClassHandler<MentionText>((t, _) => t.Update());
        ThreadsProperty.Changed.AddClassHandler<MentionText>((t, _) => t.Update());
    }

    public string? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public IThreadLinks? Threads { get => GetValue(ThreadsProperty); set => SetValue(ThreadsProperty, value); }

    private void Update()
    {
        var inlines = new InlineCollection();
        ThreadMentions.Add(inlines, Source ?? "", Threads);
        Inlines = inlines;
    }
}
