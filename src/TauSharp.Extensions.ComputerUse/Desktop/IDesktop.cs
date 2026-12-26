namespace TauSharp.Extensions.ComputerUse;

/// <summary>An area in physical pixels. The origin of the desktop is the top left corner of the primary display, so other displays can have negative positions.</summary>
public readonly record struct Area(int X, int Y, int Width, int Height);

public sealed record DisplayInfo(Area Bounds, bool Primary);

/// <param name="Bounds">What the user sees of it, without the invisible border for resizing.</param>
public sealed record WindowInfo(nint Id, string Title, Area Bounds);

/// <summary>Something in a window that a person can use or read, as the system knows it.</summary>
/// <param name="State">Such as "selected" or "disabled", or empty.</param>
/// <param name="Value">What a field contains.</param>
public sealed record ControlInfo(string Kind, string Name, Area Bounds, string State = "", string? Value = null)
{
    /// <summary>The kind of a large place without controls in it, such as the canvas of a drawing program.</summary>
    public const string Area = "area";
}

public enum MouseButton { Left, Right, Middle }

/// <summary>The screen, mouse and keyboard of one operating system. Positions are physical pixels of the desktop. Failures throw with a text that the model can understand.</summary>
public interface IDesktop : IDisposable
{
    /// <summary>The primary display comes first.</summary>
    IReadOnlyList<DisplayInfo> GetDisplays();
    Frame Capture(Area area);
    /// <summary>Title of the window that gets the keyboard input, or null when unknown.</summary>
    string? ActiveWindow { get; }
    /// <summary>Visible windows with a title, front first. Empty when unknown.</summary>
    IReadOnlyList<WindowInfo> GetWindows();
    /// <summary>The controls of the active window and of its open menus. Empty when this system does not tell. May take seconds when the program is busy.</summary>
    IReadOnlyList<ControlInfo> GetControls() => [];
    /// <summary>Gives a slider or number field a value, or the nearest one that it takes. Returns that, or null when the control cannot be set this way.</summary>
    double? SetValue(ControlInfo control, double value) => null;
    /// <summary>Lets a window fill the screen. Nothing happens when it does already.</summary>
    void Maximize(nint window) => throw new InvalidOperationException("Windows cannot be maximized this way on this system.");
    /// <summary>Brings a window to the front and gives it the keyboard. False when the system refuses.</summary>
    bool Activate(nint window);
    /// <summary>Starts a program, or opens a file or address with its program.</summary>
    void Launch(string what);
    /// <summary>Position of the mouse, or null when unknown.</summary>
    (int X, int Y)? Mouse { get; }
    void Move(int x, int y);
    void Button(MouseButton button, bool down);
    /// <param name="right">Wheel steps to the right; negative is left.</param>
    /// <param name="down">Wheel steps down; negative is up.</param>
    void Scroll(int right, int down);
    /// <summary>Finds the keys of a combination on the current keyboard layout, in the order in which they are pressed.</summary>
    IReadOnlyList<int> ResolveKeys(KeyCombination keys);
    void Key(int code, bool down);
    /// <summary>Types text whatever the keyboard layout. Called with a few characters at a time.</summary>
    void Type(string text);
    /// <summary>Calls <paramref name="stop"/> when the user presses Ctrl+Alt+Escape in any program. Null when the combination is taken.</summary>
    IDisposable? WatchStopKey(Action stop);
    /// <summary>Shows the user what the agent watches. Null when this system cannot do it without disturbing screenshots or clicks.</summary>
    IHighlight? CreateHighlight();
}

/// <summary>Marks what the agent watches and the mouse while it uses it. Screenshots do not show it, and clicks go through it.</summary>
public interface IHighlight : IDisposable
{
    /// <param name="window">The watched window, which the frame follows. Null frames the display.</param>
    /// <param name="mouse">Highlight the mouse too.</param>
    void Show(Area display, WindowInfo? window, string label, bool mouse);
    void Hide();
}

public static class Desktops
{
    /// <summary>Whether <see cref="Open"/> has a chance here.</summary>
    public static bool MayWork => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) || OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 };

    /// <summary>Starts a program by its name, or opens a file or address.</summary>
    public static void Start(string what)
    {
        try { using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(what) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException or InvalidOperationException) { throw new InvalidOperationException($"\"{what}\" could not be opened: {e.Message}"); }
    }

    public static IDesktop Open()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return new WindowsDesktop();
        if (OperatingSystem.IsLinux()) return X11Desktop.Open();
        throw new PlatformNotSupportedException("Computer use works on Windows 10 and later, and on Linux with X11. It is not available on this system.");
    }
}
