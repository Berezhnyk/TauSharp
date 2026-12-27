using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace TauSharp.Ui;

public enum DiffKind { Context, Added, Removed, Gap }
public sealed record DiffLine(DiffKind Kind, int? Old, int? New, string Text);

public static class UnifiedDiff
{
    /// <summary>Reads the hunks of a unified diff. File headers are skipped.</summary>
    public static IReadOnlyList<DiffLine> Parse(string patch)
    {
        var lines = new List<DiffLine>();
        int old = 0, now = 0;
        var inHunk = false;
        foreach (var raw in patch.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("@@"))
            {
                var parts = line.Split(' ');
                old = Start(parts.ElementAtOrDefault(1)); now = Start(parts.ElementAtOrDefault(2));
                if (inHunk) lines.Add(new(DiffKind.Gap, null, null, ""));
                inHunk = true;
            }
            else if (!inHunk || line.Length == 0 || line[0] == '\\') continue;
            else if (line[0] == '+') lines.Add(new(DiffKind.Added, null, now++, line[1..]));
            else if (line[0] == '-') lines.Add(new(DiffKind.Removed, old++, null, line[1..]));
            else lines.Add(new(DiffKind.Context, old++, now++, line[1..]));
        }
        return lines;
        static int Start(string? s) => int.TryParse(s?.TrimStart('-', '+').Split(',')[0], out var n) ? n : 1;
    }

    public static (int Added, int Removed) Count(string patch)
    {
        var lines = Parse(patch);
        return (lines.Count(l => l.Kind == DiffKind.Added), lines.Count(l => l.Kind == DiffKind.Removed));
    }
}

/// <summary>A unified diff with line numbers. The sign column keeps it readable without color.</summary>
public sealed class DiffView : Border
{
    private const int MaxLines = 600;
    public static readonly StyledProperty<string?> PatchProperty = AvaloniaProperty.Register<DiffView, string?>(nameof(Patch));

    static DiffView() => PatchProperty.Changed.AddClassHandler<DiffView>((v, _) => v.Build());
    public DiffView() => Classes.Add("codeBlock");

    public string? Patch { get => GetValue(PatchProperty); set => SetValue(PatchProperty, value); }

    private void Build()
    {
        var lines = UnifiedDiff.Parse(Patch ?? "");
        var digits = Math.Max(2, lines.Select(l => (l.New ?? l.Old ?? 0).ToString().Length).DefaultIfEmpty(2).Max());
        var stack = new StackPanel { Margin = new(0, 8), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var l in lines.Take(MaxLines))
        {
            if (l.Kind == DiffKind.Gap) { stack.Children.Add(new TextBlock { Text = "⋯", Margin = new(14, 2) }.With("codeText", "muted")); continue; }
            var sign = l.Kind switch { DiffKind.Added => "+", DiffKind.Removed => "−", _ => " " };
            var number = new TextBlock { Text = (l.New ?? l.Old)?.ToString().PadLeft(digits) }.With("codeText", "lineNo");
            var text = new SelectableTextBlock { Text = $"{sign} {l.Text}", TextWrapping = TextWrapping.NoWrap }.With("codeText");
            SelectionArea.SetLead(text, "\n");
            if (l.Kind != DiffKind.Context) text.Classes.Add(l.Kind == DiffKind.Added ? "added" : "removed");
            var row = new Border { Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { number, text } }, Padding = new(12, 0) };
            if (l.Kind != DiffKind.Context) row.Classes.Add(l.Kind == DiffKind.Added ? "addedRow" : "removedRow");
            stack.Children.Add(row);
        }
        if (lines.Count > MaxLines) stack.Children.Add(new TextBlock { Text = $"{lines.Count - MaxLines} more lines", Margin = new(14, 4) }.With("small", "muted"));
        Child = new ScrollViewer { Content = stack, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }
}
