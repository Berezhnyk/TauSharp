using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using TauSharp.Desktop.Hosting;
using TauSharp.Ui;
using Span = TauSharp.Desktop.Hosting.Span;

namespace TauSharp.Desktop.Views;

/// <summary>The text, tables and pictures of a Word or PowerPoint file.</summary>
public sealed class DocumentView : StackPanel
{
    private DocumentView() => Spacing = 12;

    public static async Task<DocumentView> OpenAsync(byte[] data, FileKind kind)
    {
        var (parts, pictures) = await Task.Run(() =>
        {
            var parts = OfficeFile.ReadParts(new MemoryStream(data), kind);
            return (parts, Pictures(parts).ToDictionary(p => p, Decode, ReferenceEqualityComparer.Instance as IEqualityComparer<PicturePart>));
        });
        var view = new DocumentView();
        foreach (var p in parts) view.Children.Add(Show(p, pictures));
        return view;
    }

    private static IEnumerable<PicturePart> Pictures(IEnumerable<Part> parts) =>
        parts.SelectMany(p => p switch { PicturePart x => [x], TablePart t => t.Rows.SelectMany(r => r).SelectMany(Pictures), _ => (IEnumerable<PicturePart>)[] });

    private static Bitmap? Decode(PicturePart p)
    {
        try { using var s = new MemoryStream(p.Data); var full = new Bitmap(s); if (full.PixelSize.Width <= 1600) return full; s.Position = 0; return Bitmap.DecodeToWidth(s, 1600); }
        catch (Exception) { return null; } // Such as the vector formats of Windows.
    }

    private static Control Show(Part part, Dictionary<PicturePart, Bitmap?> pictures)
    {
        switch (part)
        {
            case SlidePart s:
                var line = new StackPanel { Spacing = 8, Margin = new(0, s.Number == 1 ? 0 : 20, 0, 0) };
                if (s.Number > 1) line.Children.Add(new Border { Height = 1 }.With("rule"));
                line.Children.Add(new TextBlock { Text = $"Slide {s.Number}" }.With("small", "muted", "strong"));
                return line;
            case HeadingPart h: return Text(h.Spans, h.Level == 0 ? "title" : h.Level <= 2 ? "h2" : "h3");
            case TextPart { Marker: { } marker } t:
                var item = new DockPanel { Margin = new(t.Level * 24, -5, 0, 0) };
                var mark = new TextBlock { Text = marker, Margin = new(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top }.With("md", "marker");
                DockPanel.SetDock(mark, Dock.Left);
                SelectionArea.SetLead(item, $"\n{new string(' ', t.Level * 2)}{marker} ");
                item.Children.AddRange([mark, Text(t.Spans)]);
                return item;
            case TextPart t:
                var text = Text(t.Spans);
                text.Margin = new(t.Level * 24, 0, 0, 0);
                return text;
            case PicturePart p when pictures.GetValueOrDefault(p) is { } bitmap: return new Image { Source = bitmap, MaxWidth = Math.Min(720, bitmap.PixelSize.Width), HorizontalAlignment = HorizontalAlignment.Left };
            case PicturePart: return new TextBlock { Text = "A picture that can't be shown here" }.With("small", "muted");
            case TablePart table: return Table(table, pictures);
            default: return new Panel();
        }
    }

    private static SelectableTextBlock Text(IReadOnlyList<Span> spans, params string[] classes)
    {
        var block = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Inlines = [] }.With(classes is ["title"] ? classes : ["md", .. classes]);
        foreach (var s in spans)
        {
            var run = new Run(s.Text);
            if (s.Bold) run.FontWeight = FontWeight.SemiBold;
            if (s.Italic) run.FontStyle = FontStyle.Italic;
            block.Inlines!.Add(run);
        }
        return block;
    }

    private static Control Table(TablePart table, Dictionary<PicturePart, Bitmap?> pictures)
    {
        var grid = new Grid();
        for (var c = 0; c < table.Rows.Select(r => r.Count).DefaultIfEmpty(1).Max(); c++) grid.ColumnDefinitions.Add(new(GridLength.Auto) { MaxWidth = 360 });
        foreach (var (row, r) in table.Rows.Select((row, r) => (row, r)))
        {
            grid.RowDefinitions.Add(new(GridLength.Auto));
            foreach (var (parts, c) in row.Select((parts, c) => (parts, c)))
            {
                var stack = new StackPanel { Spacing = 4 };
                foreach (var p in parts) stack.Children.Add(Show(p, pictures));
                var cell = new Border { Child = stack }.With(r == 0 ? "cellHeader" : "cell");
                SelectionArea.SetLead(cell, c > 0 ? "\t" : r > 0 ? "\n" : "\n\n");
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        return new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }
}

/// <summary>The sheets of a workbook, or the one table of a CSV file. Only the rows in view exist as controls.</summary>
public sealed class SheetView : DockPanel
{
    private sealed record Row(int Number, string[] Cells);
    private readonly ListBox _rows = new() { SelectionMode = SelectionMode.Single };
    private readonly TextBlock _note = new TextBlock { Margin = new(24, 8) }.With("small", "muted");

    public SheetView(IReadOnlyList<SheetTable> sheets)
    {
        ScrollViewer.SetHorizontalScrollBarVisibility(_rows, ScrollBarVisibility.Auto);
        _rows.Classes.Add("table");
        SetDock(_note, Dock.Bottom);
        if (sheets.Count > 1)
        {
            // At the top, where the keyboard gets to first.
            var names = new ComboBox { ItemsSource = sheets.Select(s => s.Name).ToList(), SelectedIndex = 0, Margin = new(24, 0, 24, 8), HorizontalAlignment = HorizontalAlignment.Left };
            Avalonia.Automation.AutomationProperties.SetName(names, "Sheet");
            names.SelectionChanged += (_, _) => { if (names.SelectedIndex >= 0) Show(sheets[names.SelectedIndex]); };
            SetDock(names, Dock.Top);
            Children.Add(names);
        }
        Children.AddRange([_note, _rows]);
        if (sheets.Count > 0) Show(sheets[0]);
    }

    private void Show(SheetTable sheet)
    {
        // Widths come from the first rows, in letters of about 7.5 units.
        var columns = sheet.Rows.Select(r => r.Length).DefaultIfEmpty().Max();
        var widths = new double[columns];
        var numeric = new bool[columns];
        for (var c = 0; c < columns; c++)
        {
            var cells = sheet.Rows.Take(200).Where(r => r.Length > c && r[c].Length > 0).Select(r => r[c]).ToList();
            widths[c] = Math.Clamp(cells.Select(x => x.Length).DefaultIfEmpty().Max() * 7.5 + 28, 56, 340);
            numeric[c] = cells.Count > 1 && cells.Skip(1).All(x => double.TryParse(x.TrimEnd('%'), out _));
        }
        var numbers = sheet.Rows.Count.ToString().Length * 8 + 24;
        _rows.ItemTemplate = new FuncDataTemplate<Row>((row, _) =>
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            if (row is null) return line;
            line.Children.Add(new TextBlock { Text = row.Number.ToString(), Width = numbers, TextAlignment = TextAlignment.Right, Padding = new(0, 0, 16, 0) }.With("small", "muted"));
            foreach (var (text, c) in row.Cells.Select((text, c) => (text, c)))
            {
                var cell = new TextBlock { Text = text.ReplaceLineEndings(" "), Width = widths[c], Padding = new(0, 0, 20, 0), TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = numeric[c] ? TextAlignment.Right : TextAlignment.Left };
                if (row.Number == 1) cell.Classes.Add("strong");
                if (cell.Width >= 340) ToolTip.SetTip(cell, text);
                line.Children.Add(cell);
            }
            return line;
        });
        _rows.ItemsSource = sheet.Rows.Select((r, i) => new Row(i + 1, r)).ToList();
        _note.Text = sheet.IsCut ? $"The first {sheet.Rows.Count:N0} rows and {columns} columns. The file has more." : $"{sheet.Rows.Count:N0} {(sheet.Rows.Count == 1 ? "row" : "rows")}, {columns} {(columns == 1 ? "column" : "columns")}";
    }

    public void TakeFocus() { _rows.SelectedIndex = 0; if (_rows.ContainerFromIndex(0) is { } first) first.Focus(); else _rows.Focus(); }
}
