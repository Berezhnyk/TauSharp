namespace TauSharp.Tui;

internal readonly record struct Rect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;

    public Rect Intersect(Rect other)
    {
        int x = Math.Max(X, other.X), y = Math.Max(Y, other.Y);
        return new(x, y, Math.Max(0, Math.Min(Right, other.Right) - x), Math.Max(0, Math.Min(Bottom, other.Bottom) - y));
    }
}

/// <summary>A component's place on the screen.</summary>
internal sealed class LayoutBox(IComponent component, Rect rect, Rect clip)
{
    public IComponent Component => component;
    public Rect Rect { get; private set; } = rect;
    /// <summary>The part that shows.</summary>
    public Rect Clip { get; private set; } = clip.Intersect(rect);
    public List<LayoutBox> Children { get; } = [];
    /// <summary>The output of a component without its own layout, and the first line of it that shows.</summary>
    public IReadOnlyList<string>? Lines { get; init; }
    public int LineOffset { get; init; }
    public ScrollView? ScrollView => component as ScrollView;
    /// <summary>All lines of a scroll view's content.</summary>
    public IReadOnlyList<string> Content { get; init; } = [];

    public void Translate(int deltaY)
    {
        if (deltaY == 0) return;
        Rect = Rect with { Y = Rect.Y + deltaY };
        foreach (var child in Children) child.Translate(deltaY);
    }

    public void UpdateClips(Rect parentClip)
    {
        Clip = parentClip.Intersect(Rect);
        foreach (var child in Children) child.UpdateClips(Clip);
    }
}

internal readonly record struct ScrollbarGeometry(int Column, int TrackTop, int TrackHeight, int ThumbTop, int ThumbHeight, int MaxScrollTop)
{
    public static ScrollbarGeometry? Of(LayoutBox box, bool includeHidden = false)
    {
        if (box.ScrollView is not { } view || box.Rect.Width <= 0 || box.Rect.Height <= 0) return null;
        int content = box.Children[0].Rect.Height, track = box.Rect.Height;
        if (!view.IsScrollbarVisible && !(includeHidden && view.Scrollbar == ScrollbarMode.Auto && content > track)) return null;
        var column = box.Rect.Right - 1;
        if (column < box.Clip.X || column >= box.Clip.Right) return null;
        var thumb = Math.Max(Math.Min(2, track), content == 0 ? track : Math.Min(track, Round((double)track * track / content)));
        var maxScroll = Math.Max(0, content - track);
        var offset = maxScroll == 0 ? 0 : Round((double)view.ScrollTop / maxScroll * (track - thumb));
        return new(column, box.Rect.Y, track, box.Rect.Y + offset, thumb, maxScroll);
    }

    internal static int Round(double value) => (int)Math.Floor(value + 0.5);
}

/// <summary>One laid out and painted screen.</summary>
internal sealed class LayoutFrame
{
    private readonly int _width, _height;
    private readonly ScrollHost _host;
    private readonly LayoutFrame? _reusable;
    // A component is measured and painted from one rendering per width.
    private readonly Dictionary<(IComponent, int), IReadOnlyList<string>> _output = [];

    public LayoutBox Root { get; }
    public string[] Lines { get; }
    public ScrollView? PrimaryScrollView { get; private set; }

    /// <param name="reusable">An earlier frame with the same content, when only a scroll position changed since then. Its output is used
    /// instead of rendering a long transcript again.</param>
    public LayoutFrame(IComponent root, int width, int height, ScrollHost host, LayoutFrame? reusable = null)
    {
        (_width, _height, _host, _reusable) = (width, height, host, reusable);
        Root = Layout(root, 0, 0, width, height, new(0, 0, width, height));
        Lines = new string[height];
        Array.Fill(Lines, "");
        Paint(Root);
        _reusable = null;
    }

    private IReadOnlyList<string> Render(IComponent component, int width)
    {
        var key = (component, Math.Max(1, width));
        if (_output.TryGetValue(key, out var lines)) return lines;
        if (_reusable is null || !_reusable._output.TryGetValue(key, out lines)) lines = component.Render(key.Item2);
        return _output[key] = lines;
    }

    private LayoutBox Layout(IComponent component, int x, int y, int width, int? height, Rect clip)
    {
        width = Math.Max(1, width);
        return component switch
        {
            ScrollView view => LayoutScrollView(view, x, y, width, height, clip),
            VStack stack => LayoutVertical(stack, x, y, width, height, clip),
            HStack stack => LayoutHorizontal(stack, x, y, width, height, clip),
            _ => LayoutLines(component, x, y, width, height, clip),
        };
    }

    private LayoutBox LayoutLines(IComponent component, int x, int y, int width, int? height, Rect clip)
    {
        var lines = Render(component, width);
        var allocated = height ?? lines.Count;
        var offset = 0;
        // Keep the cursor in view when there is not enough room.
        if (lines.Count > allocated && allocated > 0)
            for (var i = 0; i < lines.Count; i++)
                if (lines[i].Contains(LineComposer.CursorMarker, StringComparison.Ordinal)) { offset = Math.Max(0, i - allocated + 1); break; }
        return new(component, new(x, y, width, allocated), clip) { Lines = lines, LineOffset = offset };
    }

    private LayoutBox LayoutScrollView(ScrollView view, int x, int y, int width, int? height, Rect clip)
    {
        var top = view.ScrollTop;
        var contentWidth = view.ContentWidth(width);
        var child = Layout(view.Child, x, y - top, contentWidth, null, clip);
        var viewport = height ?? child.Rect.Height;
        view.UpdateLayout(child.Rect.Height, viewport, _host);
        child.Translate(top - view.ScrollTop);
        if (view.Options.Primary || PrimaryScrollView is null) PrimaryScrollView = view;
        var box = new LayoutBox(view, new(x, y, width, viewport), clip) { Content = Render(view.Child, contentWidth) };
        box.Children.Add(child);
        child.UpdateClips(box.Clip);
        return box;
    }

    private LayoutBox LayoutVertical(VStack stack, int x, int y, int width, int? height, Rect clip)
    {
        var entries = StackEntry.VisibleOf(stack.Entries, _width, _height);
        var sizes = StackEntry.Allocate(entries, entries.ConvertAll(entry => entry.Basis ?? Render(entry.Component, width).Count), height, stack.Gap);
        var box = new LayoutBox(stack, new(x, y, width, height ?? sizes.Sum() + Math.Max(0, entries.Count - 1) * stack.Gap), clip);
        for (var i = 0; i < entries.Count; i++)
        {
            box.Children.Add(Layout(entries[i].Component, x, y, width, sizes[i], box.Clip));
            y += sizes[i] + stack.Gap;
        }
        return box;
    }

    private LayoutBox LayoutHorizontal(HStack stack, int x, int y, int width, int? height, Rect clip)
    {
        var entries = StackEntry.VisibleOf(stack.Entries, _width, _height);
        var widths = StackEntry.Allocate(entries, entries.ConvertAll(entry => entry.Basis ?? Render(entry.Component, width).Max(line => (int?)AnsiText.VisibleWidth(line)) ?? 0), width, stack.Gap);
        var heights = entries.Select((entry, i) => widths[i] == 0 ? 0 : Render(entry.Component, widths[i]).Count).ToArray();
        var box = new LayoutBox(stack, new(x, y, width, height ?? heights.DefaultIfEmpty().Max()), clip);
        for (var i = 0; i < entries.Count; i++)
        {
            var childHeight = stack.Align == StackAlign.Stretch ? box.Rect.Height : Math.Min(box.Rect.Height, heights[i]);
            var free = box.Rect.Height - childHeight;
            var childY = y + stack.Align switch { StackAlign.Center => free / 2, StackAlign.End => free, _ => 0 };
            if (widths[i] > 0) box.Children.Add(Layout(entries[i].Component, x, childY, widths[i], childHeight, box.Clip));
            x += widths[i] + stack.Gap;
        }
        return box;
    }

    // ---- Painting ----

    private void Paint(LayoutBox box)
    {
        if (box.Lines is { } lines)
        {
            var end = Math.Min(box.Clip.Bottom, _height);
            for (var row = Math.Max(box.Clip.Y, 0); row < end; row++)
            {
                var index = box.LineOffset + row - box.Rect.Y;
                if (index >= lines.Count) break;
                var line = LineComposer.StripZoneMarkers(lines[index]);
                if (TerminalImages.GetKittyImage(line) is { } image && image.Cells.Rows > end - row) line = TerminalImages.CropKitty(line, 0, end - row);
                // A line across the whole screen is used as it is. Taking it apart would cost time in every frame.
                Lines[row] = box.Rect.X == 0 && box.Rect.Width >= _width && (TerminalImages.IsImageLine(line) || Lines[row].Length == 0)
                    ? line : LineComposer.Composite(Lines[row], line, box.Rect.X, box.Rect.Width, _width);
            }
        }
        foreach (var child in box.Children) Paint(child);
        if (box.ScrollView is not { } view) return;
        if (view.ScrollTop > 0 && box.Clip.Height > 0 && box.Rect.X == 0 && box.Rect.Width >= _width) PaintCutImage(box, view.ScrollTop);
        PaintScrollbar(box, view);
    }

    /// <summary>Draws the lower part of an image whose line is above the view.</summary>
    private void PaintCutImage(LayoutBox box, int scrollTop)
    {
        for (var row = Math.Min(scrollTop, box.Content.Count) - 1; row >= Math.Max(0, scrollTop - TerminalImages.MaxKittyRows); row--)
        {
            if (TerminalImages.GetKittyImage(box.Content[row]) is not { } image) continue;
            var hidden = scrollTop - row;
            if (hidden < image.Cells.Rows && box.Rect.Y >= 0 && box.Rect.Y < _height)
                Lines[box.Rect.Y] = TerminalImages.CropKitty(box.Content[row], hidden, Math.Min(box.Rect.Height, image.Cells.Rows - hidden));
            return;
        }
    }

    private void PaintScrollbar(LayoutBox box, ScrollView view)
    {
        if (ScrollbarGeometry.Of(box) is not { } bar) return;
        for (var row = Math.Max(0, Math.Max(bar.TrackTop, box.Clip.Y)); row < Math.Min(_height, Math.Min(bar.TrackTop + bar.TrackHeight, box.Clip.Bottom)); row++)
        {
            var isThumb = row >= bar.ThumbTop && row < bar.ThumbTop + bar.ThumbHeight;
            var cell = isThumb ? view.Options.ScrollbarThumbStyle(view.IsScrollbarActive ? "█" : "┃") : view.Options.ScrollbarTrackStyle("│");
            Lines[row] = ReplaceCell(Lines[row], bar.Column, cell, keepBackground: view.Scrollbar != ScrollbarMode.Always);
        }
    }

    private string ReplaceCell(string line, int column, string cell, bool keepBackground)
    {
        if (TerminalImages.IsImageLine(line)) return line;
        var (start, end) = AnsiText.GraphemeCellsAt(line, column) ?? (column, column + 1);
        var (before, beforeWidth) = AnsiText.SliceWithWidth(line, 0, start, strict: true);
        var target = AnsiText.Slice(line, start, end - start, strict: true);
        var after = AnsiText.Slice(line, end, Math.Max(0, _width - end), strict: true);
        var prefix = 0;
        while (prefix < target.Length && AnsiText.SequenceLength(target, prefix) is > 0 and var length) prefix += length;
        var background = keepBackground ? AnsiText.ActiveBackground(target[..prefix]) : "";
        return before + new string(' ', Math.Max(0, start - beforeWidth)) + LineComposer.Reset + background + new string(' ', Math.Max(0, column - start))
            + cell + new string(' ', Math.Max(0, end - column - 1)) + after;
    }

    // ---- Finding boxes ----

    /// <summary>The boxes at a place, the innermost first.</summary>
    public IEnumerable<LayoutBox> BoxesAt(int x, int y)
    {
        var found = new List<(LayoutBox Box, int Depth)>();
        Visit(Root, 0);
        return found.OrderByDescending(item => item.Depth).Select(item => item.Box);

        void Visit(LayoutBox box, int depth)
        {
            if (!box.Clip.Contains(x, y)) return;
            found.Add((box, depth));
            foreach (var child in box.Children) Visit(child, depth + 1);
        }
    }

    public IEnumerable<ScrollView> ScrollViewsAt(int x, int y) => BoxesAt(x, y).Select(box => box.ScrollView).OfType<ScrollView>();

    public LayoutBox? Find(ScrollView view) => Find(Root, view);

    private static LayoutBox? Find(LayoutBox box, ScrollView view)
    {
        if (box.Component == view) return box;
        foreach (var child in box.Children)
            if (Find(child, view) is { } found) return found;
        return null;
    }
}
