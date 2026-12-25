namespace TauSharp.Tui;

public record SelectItem(string Value, string Label = "", string? Description = null)
{
    internal string Display => Label.Length > 0 ? Label : Value;
}

public sealed record SelectListTheme
{
    public Func<string, string> SelectedText { get; init; } = text => text;
    public Func<string, string> Description { get; init; } = text => text;
    public Func<string, string> ScrollInfo { get; init; } = text => text;
    public Func<string, string> NoMatch { get; init; } = text => text;
    public string NoMatchText { get; init; } = "No matching commands";
}

/// <summary>What to shorten: the item's text, and the width that it has.</summary>
public readonly record struct SelectListTruncation(string Text, int MaxWidth, int ColumnWidth, SelectItem Item, bool IsSelected);

public sealed record SelectListLayout
{
    private const int DefaultWidth = 32;

    /// <summary>The column of the labels is as wide as the widest label, within these limits.</summary>
    public int? MinPrimaryColumnWidth { get; init; }
    public int? MaxPrimaryColumnWidth { get; init; }
    /// <summary>Shortens labels in another way than cutting their end.</summary>
    public Func<SelectListTruncation, string>? TruncatePrimary { get; init; }

    internal int Clamp(int width)
    {
        var a = MinPrimaryColumnWidth ?? MaxPrimaryColumnWidth ?? DefaultWidth;
        var b = MaxPrimaryColumnWidth ?? MinPrimaryColumnWidth ?? DefaultWidth;
        return Math.Clamp(width, Math.Max(1, Math.Min(a, b)), Math.Max(1, Math.Max(a, b)));
    }
}

/// <summary>The rows of a list that show, with the selected row in the middle where possible.</summary>
internal static class ListWindow
{
    public static (int Start, int End) Around(int selected, int count, int maxVisible)
    {
        var start = Math.Max(0, Math.Min(selected - maxVisible / 2, count - maxVisible));
        return (start, Math.Min(start + maxVisible, count));
    }
}

/// <summary>A list to choose one item from.</summary>
public sealed class SelectList(IReadOnlyList<SelectItem> items, int maxVisible, SelectListTheme theme, SelectListLayout? layout = null) : IFocusable, IFocusOptions, IMouseComponent
{
    private const int ColumnGap = 2, MinDescriptionWidth = 10;

    private readonly SelectListLayout _layout = layout ?? new();
    private readonly IReadOnlyList<SelectItem> _items = items;
    private IReadOnlyList<SelectItem> _shown = items;
    private int _selected;
    private int? _pressed;

    public Action<SelectItem>? OnSelect { get; set; }
    public Action? OnCancel { get; set; }
    public Action<SelectItem>? OnSelectionChange { get; set; }
    public bool Focused { get; set; }
    bool IFocusOptions.CapturesViewportInput => true;

    public SelectItem? SelectedItem => _selected < _shown.Count ? _shown[_selected] : null;

    public int SelectedIndex
    {
        get => _selected;
        set => _selected = Math.Max(0, Math.Min(value, _shown.Count - 1));
    }

    /// <summary>Shows only the items whose value starts with the text.</summary>
    public void SetFilter(string filter)
    {
        _shown = [.. _items.Where(item => item.Value.StartsWith(filter, StringComparison.OrdinalIgnoreCase))];
        _selected = 0;
    }

    private void Select(int index)
    {
        if (index < 0 || index >= _shown.Count) return;
        _selected = index;
        OnSelectionChange?.Invoke(_shown[index]);
    }

    private void SelectOther(int index)
    {
        if (index != _selected) Select(index);
    }

    public bool HandleKey(KeyEvent key)
    {
        var keys = Keybindings.Current;
        var count = _shown.Count;
        if (keys.Matches(key, TuiKeybindings.SelectUp)) Select(_selected == 0 ? count - 1 : _selected - 1);
        else if (keys.Matches(key, TuiKeybindings.SelectDown)) Select(_selected == count - 1 ? 0 : _selected + 1);
        else if (keys.SelectPageIndex(key, _selected, count, maxVisible) is { } page) SelectOther(page);
        else if (keys.Matches(key, TuiKeybindings.SelectConfirm))
        {
            if (SelectedItem is { } item) OnSelect?.Invoke(item);
        }
        else if (keys.Matches(key, TuiKeybindings.SelectCancel)) OnCancel?.Invoke();
        else return false;
        return true;
    }

    public MouseResult? HandleMouse(MouseEvent e)
    {
        if (_shown.Count == 0) return null;
        if (e is { Type: MouseEventType.Wheel, WheelDelta: not 0 })
        {
            var before = _selected;
            SelectOther(Math.Clamp(_selected + Math.Sign(e.WheelDelta), 0, _shown.Count - 1));
            return new(Render: _selected != before);
        }
        // Moving the mouse must not change the selection: the list scrolls around it.
        if (e.Button != MouseButton.Left || e.Type is not (MouseEventType.Press or MouseEventType.Click)) return null;
        var (start, end) = ListWindow.Around(_selected, _shown.Count, maxVisible);
        var index = start + e.Y;
        if (index < start || index >= end) return null;
        if (e.Type == MouseEventType.Press)
        {
            _pressed = index;
            SelectOther(index);
            return new(Focus: true);
        }
        // The press may have scrolled the list, so its item counts.
        SelectOther(_pressed ?? index);
        _pressed = null;
        if (SelectedItem is { } item) OnSelect?.Invoke(item);
        return MouseResult.Handled;
    }

    public IReadOnlyList<string> Render(int width)
    {
        if (_shown.Count == 0) return [theme.NoMatch(AnsiText.Truncate("  " + theme.NoMatchText, width))];
        var columnWidth = _layout.Clamp(_shown.Max(item => AnsiText.VisibleWidth(item.Display)) + ColumnGap);
        var (start, end) = ListWindow.Around(_selected, _shown.Count, maxVisible);
        var lines = new List<string>(end - start + 1);
        for (var i = start; i < end; i++) lines.Add(RenderItem(_shown[i], i == _selected, width, columnWidth));
        if (start > 0 || end < _shown.Count) lines.Add(theme.ScrollInfo(AnsiText.Truncate($"  ({_selected + 1}/{_shown.Count})", width - 2, "")));
        return lines;
    }

    private string RenderItem(SelectItem item, bool isSelected, int width, int columnWidth)
    {
        const int prefixWidth = 2;
        var prefix = isSelected ? "→ " : "  ";
        if (item.Description is { Length: > 0 } && width > 40)
        {
            var column = Math.Max(1, Math.Min(columnWidth, width - prefixWidth - 4));
            var label = Truncate(item, isSelected, Math.Max(1, column - ColumnGap), column);
            var labelWidth = AnsiText.VisibleWidth(label);
            var spacing = new string(' ', Math.Max(1, column - labelWidth));
            var remaining = width - prefixWidth - labelWidth - spacing.Length - 2;
            if (remaining > MinDescriptionWidth)
            {
                var description = spacing + AnsiText.Truncate(item.Description.ReplaceLineEndingsSimple().Replace('\n', ' ').Trim(), remaining, "");
                return isSelected ? theme.SelectedText(prefix + label + description) : prefix + label + theme.Description(description);
            }
        }
        var room = Math.Max(0, width - prefixWidth - 2);
        var text = prefix + Truncate(item, isSelected, room, room);
        return isSelected ? theme.SelectedText(text) : text;
    }

    private string Truncate(SelectItem item, bool isSelected, int maxWidth, int columnWidth)
    {
        var text = _layout.TruncatePrimary?.Invoke(new(item.Display, maxWidth, columnWidth, item, isSelected)) ?? item.Display;
        return AnsiText.Truncate(text, maxWidth, "");
    }
}
