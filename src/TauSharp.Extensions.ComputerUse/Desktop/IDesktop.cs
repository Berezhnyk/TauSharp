namespace TauSharp.Extensions.ComputerUse;

/// <summary>An area in physical pixels. The origin of the desktop is the top left corner of the primary display, so other displays can have negative positions.</summary>
public readonly record struct Area(int X, int Y, int Width, int Height);

public sealed record DisplayInfo(Area Bounds, bool Primary);

public enum MouseButton { Left, Right, Middle }

/// <summary>The screen, mouse and keyboard of one operating system. Positions are physical pixels of the desktop. Failures throw with a text that the model can understand.</summary>
public interface IDesktop : IDisposable
{
    /// <summary>The primary display comes first.</summary>
    IReadOnlyList<DisplayInfo> GetDisplays();
    Frame Capture(Area area);
    /// <summary>Title of the window that gets the keyboard input, or null when unknown.</summary>
    string? ActiveWindow { get; }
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
}

public static class Desktops
{
    public static IDesktop Open()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return new WindowsDesktop();
        if (OperatingSystem.IsLinux()) return X11Desktop.Open();
        throw new PlatformNotSupportedException("Computer use works on Windows 10 and later, and on Linux with X11. It is not available on this system.");
    }
}
