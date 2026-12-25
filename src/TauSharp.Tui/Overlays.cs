using System.Globalization;

namespace TauSharp.Tui;

public enum OverlayAnchor { Center, TopLeft, TopRight, BottomLeft, BottomRight, TopCenter, BottomCenter, LeftCenter, RightCenter }

/// <summary>A number of cells, or a share of the terminal such as <c>50%</c>.</summary>
public readonly record struct SizeValue(double Value, bool IsPercent = false)
{
    public static implicit operator SizeValue(int cells) => new(cells);
    public static implicit operator SizeValue(string text) => text.EndsWith('%')
        ? Percent(double.Parse(text.AsSpan(0, text.Length - 1), CultureInfo.InvariantCulture)) : new(int.Parse(text, CultureInfo.InvariantCulture));
    public static SizeValue Percent(double value) => new(value, true);

    /// <summary>The number of cells, with percentages taken of <paramref name="whole"/>.</summary>
    internal int Resolve(int whole) => (int)Math.Floor(IsPercent ? whole * Value / 100 : Value);
}

public readonly record struct OverlayMargin(int Top = 0, int Right = 0, int Bottom = 0, int Left = 0)
{
    public static implicit operator OverlayMargin(int all) => new(all, all, all, all);
}

/// <summary>Size and position of an overlay. By default it is centered and up to 80 cells wide.</summary>
public sealed record OverlayOptions
{
    public SizeValue? Width { get; init; }
    public int? MinWidth { get; init; }
    public SizeValue? MaxHeight { get; init; }
    public OverlayAnchor Anchor { get; init; } = OverlayAnchor.Center;
    public int OffsetX { get; init; }
    public int OffsetY { get; init; }
    /// <summary>Replaces the anchor's row. 0% is the top and 100% the bottom, always inside the margins.</summary>
    public SizeValue? Row { get; init; }
    /// <summary>Replaces the anchor's column.</summary>
    public SizeValue? Column { get; init; }
    public OverlayMargin Margin { get; init; }
    /// <summary>Decides from the terminal's width and height whether the overlay shows.</summary>
    public Func<int, int, bool>? Visible { get; init; }
    /// <summary>Leaves the keyboard focus where it is.</summary>
    public bool NonCapturing { get; init; }

    internal (int Width, int? MaxHeight) ResolveSize(int terminalWidth, int terminalHeight)
    {
        var available = Math.Max(1, terminalWidth - Math.Max(0, Margin.Left) - Math.Max(0, Margin.Right));
        var width = Math.Clamp(Math.Max(Width?.Resolve(terminalWidth) ?? Math.Min(80, available), MinWidth ?? 0), 1, available);
        var availableHeight = Math.Max(1, terminalHeight - Math.Max(0, Margin.Top) - Math.Max(0, Margin.Bottom));
        return (width, MaxHeight is { } max ? Math.Clamp(max.Resolve(terminalHeight), 1, availableHeight) : null);
    }

    internal OverlayBounds ResolvePosition(int width, int height, int terminalWidth, int terminalHeight)
    {
        static int Place(SizeValue? value, int position, int offset, int size, int total, int before, int after)
        {
            before = Math.Max(0, before);
            after = Math.Max(0, after);
            var free = Math.Max(1, total - before - after) - size;
            var start = value switch
            {
                { IsPercent: true } share => before + (int)Math.Floor(Math.Max(0, free) * share.Value / 100),
                { } cells => (int)cells.Value,
                null => before + position switch { < 0 => 0, > 0 => free, _ => (int)Math.Floor(free / 2.0) },
            };
            return Math.Max(before, Math.Min(start + offset, total - after - size));
        }
        var vertical = Anchor switch
        {
            OverlayAnchor.TopLeft or OverlayAnchor.TopCenter or OverlayAnchor.TopRight => -1,
            OverlayAnchor.BottomLeft or OverlayAnchor.BottomCenter or OverlayAnchor.BottomRight => 1,
            _ => 0,
        };
        var horizontal = Anchor switch
        {
            OverlayAnchor.TopLeft or OverlayAnchor.LeftCenter or OverlayAnchor.BottomLeft => -1,
            OverlayAnchor.TopRight or OverlayAnchor.RightCenter or OverlayAnchor.BottomRight => 1,
            _ => 0,
        };
        return new(Place(Row, vertical, OffsetY, height, terminalHeight, Margin.Top, Margin.Bottom),
            Place(Column, horizontal, OffsetX, width, terminalWidth, Margin.Left, Margin.Right), width, height);
    }
}

/// <summary>Where an overlay was drawn, in screen cells.</summary>
public readonly record struct OverlayBounds(int Row, int Column, int Width, int Height)
{
    internal bool Contains(int x, int y) => x >= Column && x < Column + Width && y >= Row && y < Row + Height;
}

/// <summary>Controls an overlay that was shown with <see cref="TuiBase.ShowOverlay"/>.</summary>
public sealed class OverlayHandle
{
    private readonly TuiBase _tui;

    internal OverlayHandle(TuiBase tui, IComponent component, OverlayOptions options, IComponent? previousFocus) =>
        (_tui, Component, Options, PreviousFocus) = (tui, component, options, previousFocus);

    internal IComponent Component { get; }
    internal OverlayOptions Options { get; }
    internal IComponent? PreviousFocus { get; set; }
    internal int Order { get; set; }
    internal OverlayBounds? LastBounds { get; set; }

    /// <summary>Hidden for now with <see cref="SetHidden"/>.</summary>
    public bool IsHidden { get; internal set; }
    public bool IsFocused => _tui.FocusedComponent == Component;
    /// <summary>Where the overlay was last drawn. Null when it does not show.</summary>
    public OverlayBounds? Bounds => _tui.IsOverlayShown(this) ? LastBounds : null;

    /// <summary>Removes the overlay for good.</summary>
    public void Hide() => _tui.RemoveOverlay(this);
    public void SetHidden(bool hidden) => _tui.SetOverlayHidden(this, hidden);
    /// <summary>Focuses the overlay and brings it to the front.</summary>
    public void Focus() => _tui.FocusOverlay(this);
    /// <summary>Gives the focus back to the next overlay or to what had it before.</summary>
    public void Unfocus() => _tui.UnfocusOverlay(this, null, false);
    /// <summary>Gives the focus to a component, or to none.</summary>
    public void Unfocus(IComponent? target) => _tui.UnfocusOverlay(this, target, true);
}
