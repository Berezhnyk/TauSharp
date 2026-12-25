namespace TauSharp.Tui;

/// <summary>Closes a submenu.</summary>
/// <param name="value">The new value, or null to keep the old one.</param>
/// <param name="navigateTo">The id of another setting, to select it and open its submenu.</param>
public delegate void CloseSubmenu(string? value = null, string? navigateTo = null);

/// <summary>A setting in a <see cref="SettingsList"/>.</summary>
public sealed class SettingItem(string id, string label, string currentValue)
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public string CurrentValue { get; set; } = currentValue;
    /// <summary>Shown below the list while the setting is selected.</summary>
    public string? Description { get; init; }
    /// <summary>Enter goes through these values.</summary>
    public IReadOnlyList<string>? Values { get; init; }
    /// <summary>Enter opens this component. It gets the current value and a function that closes it.</summary>
    public Func<string, CloseSubmenu, IComponent>? Submenu { get; init; }
}

public sealed record SettingsListTheme
{
    /// <summary>Styles a label. The second argument says if it is selected.</summary>
    public Func<string, bool, string> Label { get; init; } = (text, _) => text;
    public Func<string, bool, string> Value { get; init; } = (text, _) => text;
    public Func<string, string> Description { get; init; } = text => text;
    public Func<string, string> Hint { get; init; } = text => text;
    public string Cursor { get; init; } = "→ ";
}

/// <summary>A list of settings with their values.</summary>
public sealed class SettingsList(IReadOnlyList<SettingItem> items, int maxVisible, SettingsListTheme theme, Action<string, string> onChange, Action onCancel, bool enableSearch = false)
    : IFocusable, IFocusOptions, IMouseComponent
{
    private const int MaxLabelWidth = 36;

    private readonly Input? _search = enableSearch ? new() : null;
    private readonly IReadOnlyList<SettingItem> _items = items;
    private IReadOnlyList<SettingItem> _shown = items;
    private int _selected;
    private int? _pressed;
    private IComponent? _submenu;
    private int _submenuItem;
    private bool _focused;

    bool IFocusOptions.CapturesViewportInput => true;

    public bool Focused
    {
        get => _focused;
        set
        {
            _focused = value;
            if (_search is not null) _search.Focused = value && _submenu is null;
            if (_submenu is IFocusable submenu) submenu.Focused = value;
        }
    }

    public void UpdateValue(string id, string value)
    {
        if (_items.FirstOrDefault(item => item.Id == id) is { } item) item.CurrentValue = value;
    }

    public void SelectItem(string id)
    {
        for (var i = 0; i < _shown.Count; i++)
            if (_shown[i].Id == id) { _selected = i; return; }
    }

    public void Invalidate() => _submenu?.Invalidate();

    public bool HandleKey(KeyEvent key)
    {
        if (_submenu is not null) return _submenu is IFocusable submenu && submenu.HandleKey(key);
        var keys = Keybindings.Current;
        var count = _shown.Count;
        if (keys.Matches(key, TuiKeybindings.SelectUp)) { if (count > 0) _selected = _selected == 0 ? count - 1 : _selected - 1; }
        else if (keys.Matches(key, TuiKeybindings.SelectDown)) { if (count > 0) _selected = _selected == count - 1 ? 0 : _selected + 1; }
        else if (keys.SelectPageIndex(key, _selected, count, maxVisible) is { } page) { if (count > 0) _selected = page; }
        else if (keys.Matches(key, TuiKeybindings.SelectConfirm) || key is { Text: " ", IsPaste: false } && _search is not { Value.Length: > 0 }) Activate();
        else if (keys.Matches(key, TuiKeybindings.SelectCancel)) onCancel();
        else if (_search is not null)
        {
            var before = _search.Value;
            var handled = _search.HandleKey(key);
            if (_search.Value == before) return handled;
            _shown = FuzzyMatcher.Filter(_items, _search.Value, item => item.Label);
            _selected = 0;
        }
        else return false;
        return true;
    }

    public MouseResult? HandleMouse(MouseEvent e)
    {
        // The keys go through this list, so it takes the focus for its parts.
        if (_submenu is not null) return MouseDispatch.Dispatch(_submenu, e) is { } inner ? inner with { Focus = true, FocusTarget = this } : null;
        if (_search is not null && e.Y <= 1) return e.Y == 0 && _search.HandleMouse(e) is { } input ? input with { Focus = true } : null;
        if (_shown.Count == 0) return null;
        if (e is { Type: MouseEventType.Wheel, WheelDelta: not 0 })
        {
            var before = _selected;
            _selected = Math.Clamp(_selected + Math.Sign(e.WheelDelta), 0, _shown.Count - 1);
            return new(Render: _selected != before);
        }
        if (e.Button != MouseButton.Left || e.Type is not (MouseEventType.Press or MouseEventType.Click)) return null;
        var (start, end) = ListWindow.Around(_selected, _shown.Count, maxVisible);
        var index = start + e.Y - (_search is null ? 0 : 2);
        if (index < start || index >= end) return null;
        if (e.Type == MouseEventType.Press)
        {
            _pressed = _selected = index;
            return new(Focus: true);
        }
        _selected = _pressed ?? index;
        _pressed = null;
        Activate();
        return MouseResult.Handled;
    }

    private void Activate()
    {
        if (_selected >= _shown.Count) return;
        var item = _shown[_selected];
        if (item.Submenu is { } submenu)
        {
            _submenuItem = _selected;
            var closed = false;
            var component = submenu(item.CurrentValue, (value, navigateTo) =>
            {
                closed = true;
                if (value is not null) Change(item, value);
                Close(navigateTo);
            });
            if (closed) return; // It closed before it was even shown
            _submenu = component;
            Focused = _focused;
        }
        else if (item.Values is { Count: > 0 } values)
        {
            var index = 0;
            while (index < values.Count && values[index] != item.CurrentValue) index++;
            Change(item, values[index < values.Count ? (index + 1) % values.Count : 0]);
        }
    }

    private void Change(SettingItem item, string value)
    {
        item.CurrentValue = value;
        onChange(item.Id, value);
    }

    private void Close(string? navigateTo)
    {
        _submenu = null;
        Focused = _focused;
        if (navigateTo is null) _selected = _submenuItem;
        else
        {
            SelectItem(navigateTo);
            Activate();
        }
    }

    public IReadOnlyList<string> Render(int width)
    {
        if (_submenu is not null) return _submenu.Render(width);
        var lines = new List<string>();
        if (_search is not null) lines.AddRange([.. _search.Render(width), ""]);
        if (_shown.Count == 0)
        {
            lines.Add(AnsiText.Truncate(theme.Hint(_items.Count == 0 ? "  No settings available" : "  No matching settings"), width));
            if (_items.Count > 0 || _search is not null) AddHint();
            return lines;
        }

        var (start, end) = ListWindow.Around(_selected, _shown.Count, maxVisible);
        var labelWidth = Math.Min(MaxLabelWidth, _items.Max(item => AnsiText.VisibleWidth(item.Label)));
        for (var i = start; i < end; i++)
        {
            var item = _shown[i];
            var isSelected = i == _selected;
            var prefix = isSelected ? theme.Cursor : "  ";
            var label = theme.Label(item.Label + new string(' ', Math.Max(0, labelWidth - AnsiText.VisibleWidth(item.Label))), isSelected);
            var value = AnsiText.Truncate(item.CurrentValue, Math.Max(0, width - AnsiText.VisibleWidth(prefix) - labelWidth - 4), "");
            lines.Add(AnsiText.Truncate(prefix + label + "  " + theme.Value(value, isSelected), width));
        }
        if (start > 0 || end < _shown.Count) lines.Add(theme.Hint(AnsiText.Truncate($"  ({_selected + 1}/{_shown.Count})", width - 2, "")));
        if (_shown[_selected].Description is { Length: > 0 } description)
        {
            lines.Add("");
            lines.AddRange(AnsiText.Wrap(description, Math.Max(1, width - 4)).Select(line => theme.Description("  " + line)));
        }
        AddHint();
        return lines;

        void AddHint()
        {
            var keys = Keybindings.Current;
            var hint = $"{string.Join('/', [.. keys.GetKeys(TuiKeybindings.SelectConfirm), "space"])} to change · {string.Join('/', keys.GetKeys(TuiKeybindings.SelectCancel))} to cancel";
            lines.AddRange(["", AnsiText.Truncate(theme.Hint(_search is null ? $"  {hint}" : $"  Type to search · {hint}"), width)]);
        }
    }
}
