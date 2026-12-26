using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TauSharp.Extensions.ComputerUse;

/// <summary>Windows through GDI and SendInput.</summary>
sealed unsafe partial class WindowsDesktop : IDesktop
{
    const string Blocked = "Windows did not accept the input. The screen may be locked, or a window with administrator rights may be in front.";

    /// <summary>
    /// Makes this thread see physical pixels. Otherwise Windows scales positions and screenshots for programs that do not declare
    /// that they know about display scaling, and clicks land next to their target.
    /// </summary>
    readonly struct PhysicalPixels : IDisposable
    {
        readonly nint _previous = SetThreadDpiAwarenessContext(-4); // Per monitor, version 2
        public PhysicalPixels() { }
        public void Dispose() { if (_previous != 0) SetThreadDpiAwarenessContext(_previous); }
    }

    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        using var _ = new PhysicalPixels();
        var displays = new List<DisplayInfo>();
        MonitorCallback add = (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = sizeof(MonitorInfo) };
            if (GetMonitorInfoW(monitor, ref info)) displays.Add(new(new(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top), (info.Flags & 1) != 0));
            return true;
        };
        EnumDisplayMonitors(0, 0, add, 0);
        return displays.Count > 0 ? [.. displays.OrderByDescending(d => d.Primary)] : throw new InvalidOperationException("Windows reports no display.");
    }

    public Frame Capture(Area area)
    {
        using var _ = new PhysicalPixels();
        using var hidden = _highlight?.HideForScreenshot();
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        nint bitmap = 0;
        try
        {
            // A negative height puts the top row first.
            var info = new BitmapInfoHeader { Size = sizeof(BitmapInfoHeader), Width = area.Width, Height = -area.Height, Planes = 1, BitCount = 32 };
            bitmap = CreateDIBSection(screen, info, 0, out var bits, 0, 0);
            if (bitmap == 0) throw new InvalidOperationException("Windows could not create the screenshot.");
            var previous = SelectObject(memory, bitmap);
            const uint copyWithLayeredWindows = 0x00CC0020 | 0x40000000;
            var copied = BitBlt(memory, 0, 0, area.Width, area.Height, screen, area.X, area.Y, copyWithLayeredWindows);
            var error = Marshal.GetLastPInvokeError();
            GdiFlush();
            SelectObject(memory, previous);
            if (!copied) throw new InvalidOperationException("Windows did not allow a screenshot. The screen may be locked or show a permission prompt. " + new Win32Exception(error).Message);
            return new(area.Width, area.Height, new Span<byte>((void*)bits, area.Width * area.Height * 4).ToArray());
        }
        finally { if (bitmap != 0) DeleteObject(bitmap); DeleteDC(memory); ReleaseDC(0, screen); }
    }

    WindowsHighlight? _highlight;
    /// <summary>False behaves like an older Windows, for tests.</summary>
    internal bool CanExcludeWindows { get; init; } = true;
    public IHighlight? CreateHighlight() => _highlight ??= new(CanExcludeWindows);

    public IReadOnlyList<WindowInfo> GetWindows()
    {
        using var _ = new PhysicalPixels();
        var windows = new List<WindowInfo>();
        var shell = GetShellWindow();
        var buffer = stackalloc char[512];
        // From front to back
        for (var window = GetTopWindow(0); window != 0; window = GetWindow(window, 2))
        {
            const int toolWindow = 0x80;
            if (window == shell || !IsWindowVisible(window) || (GetWindowLongW(window, -20) & toolWindow) != 0) continue;
            // Windows keeps the windows of other desktops and of sleeping apps "cloaked".
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            var title = new string(buffer, 0, GetWindowTextW(window, buffer, 512));
            if (title.Length > 0 && BoundsOf(window) is { } bounds) windows.Add(new(window, title, bounds));
        }
        return windows;
    }

    public IReadOnlyList<ControlInfo> GetControls()
    {
        using var _ = new PhysicalPixels();
        var active = GetForegroundWindow();
        // TauSharp's own window is the conversation itself.
        if (active == 0 || GetWindowThreadProcessId(active, out var process) == 0 || process == Environment.ProcessId) return [];
        // Menus and the like are windows of their own in front of the active one.
        List<nint> windows = [];
        for (var window = GetTopWindow(0); window != 0 && window != active && windows.Count < 4; window = GetWindow(window, 2))
            if (BoundsOf(window) is not null && GetWindowThreadProcessId(window, out var id) != 0 && id == process && (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) != 0 || cloaked == 0)) windows.Add(window);
        windows.Add(active);
        return [.. windows.SelectMany(WindowsControls.Read)];
    }

    public double? SetValue(ControlInfo control, double value)
    {
        using var _ = new PhysicalPixels();
        return GetForegroundWindow() is not 0 and var active ? WindowsControls.SetValue(active, control, value) : null;
    }

    // The keys for this move a window that is maximized already to the upper half of the screen.
    public void Maximize(nint window) => ShowWindow(window, 3);

    /// <summary>Null when the window is closed, hidden or minimized.</summary>
    internal static Area? BoundsOf(nint window)
    {
        if (!IsWindowVisible(window) || IsIconic(window)) return null;
        if (DwmGetWindowAttribute(window, 9, out Rect r, sizeof(Rect)) != 0 && !GetWindowRect(window, out r)) return null;
        return r.Right > r.Left && r.Bottom > r.Top ? new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top) : null;
    }

    public (int X, int Y)? Mouse { get { using var _ = new PhysicalPixels(); return GetCursorPos(out var point) ? (point.X, point.Y) : null; } }

    public string? ActiveWindow
    {
        get
        {
            var window = GetForegroundWindow();
            if (window == 0) return null;
            var buffer = stackalloc char[512];
            var title = new string(buffer, 0, GetWindowTextW(window, buffer, 512));
            _ = GetWindowThreadProcessId(window, out var id);
            string? program = null;
            try { using var process = Process.GetProcessById((int)id); program = process.ProcessName; }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { }
            return title.Length == 0 ? program : program is null ? title : $"{title} ({program})";
        }
    }

    public bool Activate(nint window)
    {
        if (IsIconic(window)) ShowWindow(window, 9);
        if (GetForegroundWindow() == window) return true;
        // Windows only lets a program change the front window that had the last input. A key without effect counts as such.
        Send(Keyboard(0xFF, 0, 0)); Send(Keyboard(0xFF, 0, 2));
        SetForegroundWindow(window);
        for (var i = 0; i < 20 && GetForegroundWindow() != window; i++) Thread.Sleep(10);
        return GetForegroundWindow() == window;
    }

    public void Launch(string what) => Desktops.Start(what);

    public void Move(int x, int y)
    {
        using var _ = new PhysicalPixels();
        // Programs that read the pointer's own messages, such as the Paint of Windows 11, see no movement when only the cursor is set.
        // So this sends movements as a mouse does. Windows wants them as 65536ths of all displays together, rounded up to hit the pixel.
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77), width = Math.Max(1, GetSystemMetrics(78)), height = Math.Max(1, GetSystemMetrics(79));
        static int Part(int at, int size) => (int)(((long)at * 65536 + size - 1) / size);
        const uint moveAbsoluteOnAllDisplays = 0x0001 | 0x8000 | 0x4000;
        Send(new Input { Type = 0, Mouse = new() { X = Part(x - left, width), Y = Part(y - top, height), Flags = moveAbsoluteOnAllDisplays } });
        if (GetCursorPos(out var now) && (now.X != x || now.Y != y) && !SetCursorPos(x, y)) throw new InvalidOperationException(Blocked);
    }

    public void Button(MouseButton button, bool down)
    {
        _highlight?.Pressed = down;
        // The flags mean the physical buttons, so a left click of a left-handed user needs the other one.
        if (GetSystemMetrics(23) != 0) button = button switch { MouseButton.Left => MouseButton.Right, MouseButton.Right => MouseButton.Left, _ => button };
        Send(MouseEvent(button switch { MouseButton.Left => down ? 0x0002u : 0x0004, MouseButton.Right => down ? 0x0008u : 0x0010, _ => down ? 0x0020u : 0x0040 }));
    }

    public void Scroll(int right, int down)
    {
        if (down != 0) Send(MouseEvent(0x0800, -down * 120));
        if (right != 0) Send(MouseEvent(0x1000, right * 120));
    }

    static readonly Dictionary<string, int> Codes = new()
    {
        ["ctrl"] = 0x11, ["alt"] = 0x12, ["shift"] = 0x10, ["win"] = 0x5B, ["enter"] = 0x0D, ["escape"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20, ["backspace"] = 0x08,
        ["delete"] = 0x2E, ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27, ["printscreen"] = 0x2C, ["menu"] = 0x5D,
    };
    static readonly HashSet<int> Extended = [0x5B, 0x5D, 0x2E, 0x2D, 0x24, 0x23, 0x21, 0x22, 0x26, 0x28, 0x25, 0x27, 0x2C];

    public IReadOnlyList<int> ResolveKeys(KeyCombination keys)
    {
        var codes = keys.Modifiers.Select(m => Codes[m]).ToList();
        if (keys.Key is not { } key) return codes;
        if (Codes.TryGetValue(key, out var code)) codes.Add(code);
        else if (key.Length > 1) codes.Add(0x6F + int.Parse(key.AsSpan(1))); // F1 is 0x70
        else
        {
            var scan = VkKeyScanW(key[0]);
            if (scan == -1) throw new ArgumentException($"The keyboard layout has no key for \"{key}\". Use the action \"type\" for text.");
            foreach (var (bit, modifier) in new[] { (1, "shift"), (2, "ctrl"), (4, "alt") }) if ((scan >> 8 & bit) != 0 && !codes.Contains(Codes[modifier])) codes.Add(Codes[modifier]);
            codes.Add(scan & 0xFF);
        }
        return codes;
    }

    public void Key(int code, bool down) => Send(Keyboard((ushort)code, (ushort)MapVirtualKeyW((uint)code, 0), (down ? 0u : 2) | (Extended.Contains(code) ? 1u : 0)));

    public void Type(string text)
    {
        var inputs = new List<Input>();
        foreach (var c in text)
            if (c is '\n' or '\t') { ushort key = c == '\n' ? (ushort)0x0D : (ushort)0x09, scan = (ushort)MapVirtualKeyW(key, 0); inputs.Add(Keyboard(key, scan, 0)); inputs.Add(Keyboard(key, scan, 2)); }
            else { inputs.Add(Keyboard(0, c, 4)); inputs.Add(Keyboard(0, c, 4 | 2)); }
        Send([.. inputs]);
    }

    static Input MouseEvent(uint flags, int data = 0) => new() { Type = 0, Mouse = new() { Flags = flags, Data = data } };
    static Input Keyboard(ushort key, ushort scan, uint flags) => new() { Type = 1, Keyboard = new() { Key = key, Scan = scan, Flags = flags } };
    static void Send(params ReadOnlySpan<Input> inputs)
    {
        fixed (Input* first = inputs)
            if (SendInput((uint)inputs.Length, first, sizeof(Input)) != inputs.Length) throw new InvalidOperationException(Blocked);
    }

    public IDisposable? WatchStopKey(Action stop)
    {
        // Windows delivers a hot key to the thread that registered it, so that thread must wait for messages.
        var started = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            const uint controlAltNoRepeat = 0x4003;
            if (!RegisterHotKey(0, 1, controlAltNoRepeat, 0x1B)) { started.SetResult(0); return; }
            PeekMessageW(out _, 0, 0, 0, 0); // Creates the message queue, so that Dispose can post to it.
            started.SetResult(GetCurrentThreadId());
            while (GetMessageW(out var message, 0, 0, 0) > 0) if (message.Id == 0x0312) stop();
            UnregisterHotKey(0, 1);
        }) { IsBackground = true, Name = "Computer use stop key" };
        thread.Start();
        return started.Task.GetAwaiter().GetResult() is not 0 and var id ? new Watch(thread, id) : null;
    }

    sealed class Watch(Thread thread, uint id) : IDisposable
    {
        public void Dispose() { PostThreadMessageW(id, 0x0012, 0, 0); if (Thread.CurrentThread != thread) thread.Join(1000); }
    }

    public void Dispose() => _highlight?.Dispose();

    // ---- Windows API ----

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfoHeader { public int Size, Width, Height; public ushort Planes, BitCount; public uint Compression, ImageSize; public int XPerMeter, YPerMeter; public uint Used, Important; }
    [StructLayout(LayoutKind.Sequential)] struct MouseInput { public int X, Y, Data; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Explicit)] struct Input { [FieldOffset(0)] public uint Type; [FieldOffset(8)] public MouseInput Mouse; [FieldOffset(8)] public KeyboardInput Keyboard; } // 64-bit layout
    [StructLayout(LayoutKind.Sequential)] struct WindowMessage { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] [return: MarshalAs(UnmanagedType.Bool)] delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);

    [LibraryImport("user32")] private static partial nint SetThreadDpiAwarenessContext(nint context);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [LibraryImport("user32")] private static partial nint GetDC(nint window);
    [LibraryImport("user32")] private static partial int ReleaseDC(nint window, nint dc);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint window);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(nint window, int how);
    [LibraryImport("user32")] private static partial int GetWindowTextW(nint window, char* text, int count);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("user32")] private static partial nint GetShellWindow();
    [LibraryImport("user32")] private static partial nint GetTopWindow(nint parent);
    [LibraryImport("user32")] private static partial nint GetWindow(nint window, uint relation);
    [LibraryImport("user32")] private static partial int GetWindowLongW(nint window, int index);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindowVisible(nint window);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsIconic(nint window);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetWindowRect(nint window, out Rect bounds);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorPos(out Point point);
    [LibraryImport("dwmapi")] private static partial int DwmGetWindowAttribute(nint window, uint attribute, out Rect value, int size);
    [LibraryImport("dwmapi")] private static partial int DwmGetWindowAttribute(nint window, uint attribute, out int value, int size);
    [LibraryImport("user32")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetCursorPos(int x, int y);
    [LibraryImport("user32")] private static partial uint SendInput(uint count, Input* inputs, int size);
    [LibraryImport("user32")] private static partial short VkKeyScanW(ushort c);
    [LibraryImport("user32")] private static partial uint MapVirtualKeyW(uint code, uint type);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool UnregisterHotKey(nint window, int id);
    [LibraryImport("user32")] private static partial int GetMessageW(out WindowMessage message, nint window, uint min, uint max);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PeekMessageW(out WindowMessage message, nint window, uint min, uint max, uint remove);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostThreadMessageW(uint thread, uint message, nint w, nint l);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("gdi32")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32")] private static partial nint CreateDIBSection(nint dc, in BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);
    [LibraryImport("gdi32")] private static partial nint SelectObject(nint dc, nint item);
    [LibraryImport("gdi32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool BitBlt(nint target, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint operation);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GdiFlush();
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(nint item);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteDC(nint dc);
}
