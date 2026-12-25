using System.Globalization;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

public enum MouseEventType { Press, Release, Move, Drag, Click, Wheel }
public enum MouseButton { None, Left, Middle, Right }

/// <summary>A mouse event in terminal cells. Coordinates start at zero.</summary>
public sealed record MouseEvent
{
    public required MouseEventType Type { get; init; }
    public MouseButton Button { get; init; }
    /// <summary>Position inside the component that gets the event.</summary>
    public int X { get; init; }
    public int Y { get; init; }
    /// <summary>Position on the screen.</summary>
    public int ScreenX { get; init; }
    public int ScreenY { get; init; }
    /// <summary>Size of the component that gets the event.</summary>
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Shift { get; init; }
    public bool Alt { get; init; }
    public bool Ctrl { get; init; }
    /// <summary>Lines to scroll. Negative is up.</summary>
    public int WheelDelta { get; init; }
    /// <summary>Clicks in a row, for <see cref="MouseEventType.Click"/>.</summary>
    public int ClickCount { get; init; }

    internal MouseEvent RelativeTo(MouseTarget target) =>
        this with { X = ScreenX - target.OriginX, Y = ScreenY - target.OriginY, Width = target.Width, Height = target.Height };
}

/// <summary>What a component did with a mouse event. Return null when it was not used.</summary>
/// <param name="Capture">Sends the following drag and release events here too.</param>
/// <param name="Focus">Gives the component keyboard focus.</param>
/// <param name="Render">Asks for a new frame, or not. By default moves and releases do not, and all other events do.</param>
public sealed record MouseResult(bool Capture = false, bool Focus = false, bool? Render = null)
{
    public static MouseResult Handled { get; } = new();
    /// <summary>The component that handled the event. Set by <see cref="MouseDispatch"/>.</summary>
    internal MouseTarget? Target { get; init; }
    /// <summary>The component to focus, which can be a parent that passes keys on.</summary>
    internal IFocusable? FocusTarget { get; init; }
}

internal sealed record MouseTarget(IComponent Component, int OriginX, int OriginY, int Width, int Height);

/// <summary>A component that reacts to the mouse. Only fullscreen mode reports mouse events.</summary>
public interface IMouseComponent : IComponent
{
    MouseResult? HandleMouse(MouseEvent e);
}

/// <summary>Passes mouse events to components.</summary>
public static class MouseDispatch
{
    /// <summary>Sends an event to a component. Containers use this to pass events on to their children, with adjusted coordinates.</summary>
    public static MouseResult? Dispatch(IComponent component, MouseEvent e)
    {
        if (component is not IMouseComponent mouse || mouse.HandleMouse(e) is not { } result) return null;
        var focusTarget = result.Focus && component is IFocusable focusable ? focusable : result.FocusTarget;
        return result with
        {
            FocusTarget = focusTarget,
            Target = result.Target ?? new(component, e.ScreenX - e.X, e.ScreenY - e.Y, e.Width, e.Height),
        };
    }
}

/// <summary>A mouse report of the terminal, before clicks and drags are recognized.</summary>
internal readonly partial record struct MouseReport(int Code, int X, int Y, bool Released)
{
    [GeneratedRegex(@"^\x1b\[<(\d+);(\d+);(\d+)([Mm])$")]
    private static partial Regex Sgr { get; }

    public bool Shift => (Code & 4) != 0;
    public bool Alt => (Code & 8) != 0;
    public bool Ctrl => (Code & 16) != 0;
    public bool IsMotion => (Code & 32) != 0;
    public bool IsWheel => (Code & 64) != 0;
    public MouseButton Button => (Code & 3) switch { 0 => MouseButton.Left, 1 => MouseButton.Middle, 2 => MouseButton.Right, _ => MouseButton.None };

    public static MouseReport? Parse(string data)
    {
        // The old format. It has no release of a certain button, so only its wheel events are used.
        if (data.Length == 6 && data.StartsWith("\x1b[M", StringComparison.Ordinal))
            return new MouseReport(data[3] - 32, data[4] - 33, data[5] - 33, false) is { IsWheel: true } wheel ? wheel : null;
        var match = Sgr.Match(data);
        if (!match.Success) return null;
        int Number(int group) => int.TryParse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
        return new(Number(1), Math.Max(0, Number(2) - 1), Math.Max(0, Number(3) - 1), match.Groups[4].ValueSpan is "m");
    }

    /// <summary>Any mouse report, also the old format, so that it is never read as typing.</summary>
    public static bool IsReport(string data) => data.StartsWith("\x1b[<", StringComparison.Ordinal) || data.Length == 6 && data.StartsWith("\x1b[M", StringComparison.Ordinal);
}
