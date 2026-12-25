using System.Runtime.InteropServices;

namespace TauSharp.Extensions.ComputerUse;

/// <summary>
/// The yellow frame, its label and the ring around the mouse. They are small windows that clicks go through, on a thread of their own
/// that keeps them at the watched window and at the mouse. Windows leaves them out of screenshots.
/// </summary>
sealed unsafe partial class WindowsHighlight : IHighlight
{
    sealed record Look(Area Display, nint Window, string Label, bool Mouse);

    // Blue, green, red
    static readonly (byte, byte, byte) Yellow = (0x00, 0xE6, 0xFF), Black = (0x11, 0x11, 0x11);

    readonly Thread _thread;
    readonly ManualResetEventSlim _hidden = new(), _started = new();
    volatile Look? _look;
    volatile bool _pressed, _suspended, _stopped, _excluded;

    /// <param name="exclude">False behaves like an older Windows.</param>
    public WindowsHighlight(bool exclude = true)
    {
        _excluded = exclude;
        _thread = new(Run) { IsBackground = true, Name = "Computer use highlight" };
        _thread.Start();
        _started.Wait(2000);
    }

    public void Show(Area display, WindowInfo? window, string label, bool mouse) => _look = new(display, window?.Id ?? 0, label, mouse);
    public void Hide() => _look = null;
    /// <summary>The mouse button is down, which fills the ring.</summary>
    public bool Pressed { set { if (!value) Volatile.Write(ref _releasedAt, Environment.TickCount64); _pressed = value; } }
    long _releasedAt = long.MinValue / 2;
    /// <summary>A click is over in a moment, so it stays visible a little longer.</summary>
    bool ShowsPress => _pressed || Environment.TickCount64 - Volatile.Read(ref _releasedAt) < 300;

    /// <summary>For Windows before 10 version 2004, which cannot leave windows out of screenshots: they disappear while one is taken.</summary>
    public IDisposable? HideForScreenshot()
    {
        if (_excluded || _look is null) return null;
        _hidden.Reset(); _suspended = true;
        _hidden.Wait(500);
        _ = DwmFlush();
        return new Resume(this);
    }
    sealed class Resume(WindowsHighlight owner) : IDisposable { public void Dispose() => owner._suspended = false; }

    public void Dispose() { _stopped = true; if (Thread.CurrentThread != _thread) _thread.Join(1000); }

    void Run()
    {
        SetThreadDpiAwarenessContext(-4);
        Sprite New() => new(_excluded);
        Sprite[] edges = [New(), New(), New(), New()];
        Sprite label = New(), ring = New(), ringPressed = New();
        Sprite[] all = [.. edges, label, ring, ringPressed];
        _excluded = all.All(s => s.IsExcluded);
        _started.Set();
        (Area Area, string Label, int Dpi)? drawn = null;
        var ringDpi = 0;
        var lastRaise = 0L;
        while (!_stopped)
        {
            while (PeekMessageW(out var message, 0, 0, 0, 1)) DispatchMessageW(message);
            var look = _suspended ? null : _look;
            var area = look is null ? null : look.Window == 0 ? look.Display : WindowsDesktop.BoundsOf(look.Window);
            if (area is { } a)
            {
                var (monitor, dpi) = MonitorAt(a.X + a.Width / 2, a.Y + a.Height / 2);
                if (drawn != (a, look!.Label, dpi)) { Draw(edges, label, a, monitor, look.Label, dpi); drawn = (a, look.Label, dpi); }
            }
            else if (drawn is not null) { foreach (var s in edges) s.Hide(); label.Hide(); drawn = null; }

            if (look?.Mouse == true && GetCursorPos(out var mouse))
            {
                var (_, dpi) = MonitorAt(mouse.X, mouse.Y);
                if (dpi != ringDpi) { ring.Draw(Ring(dpi, false)); ringPressed.Draw(Ring(dpi, true)); ringDpi = dpi; }
                var (visible, other) = ShowsPress ? (ringPressed, ring) : (ring, ringPressed);
                visible.MoveTo(mouse.X - visible.Width / 2, mouse.Y - visible.Height / 2);
                other.Hide();
            }
            else { ring.Hide(); ringPressed.Hide(); }

            if (_suspended) _hidden.Set();
            // Other windows can put themselves on top later.
            if (look is not null && Environment.TickCount64 - lastRaise > 1000) { foreach (var s in all) s.Raise(); lastRaise = Environment.TickCount64; }
            Thread.Sleep(look is null ? 50 : 10);
        }
        foreach (var s in all) s.Dispose();
    }

    static void Draw(Sprite[] edges, Sprite label, Area area, Area monitor, string text, int dpi)
    {
        var thick = 8 * dpi / 96;
        // Around the window, and inside of the display where there is no room around it.
        int left = Math.Max(area.X - thick, monitor.X), top = Math.Max(area.Y - thick, monitor.Y);
        int right = Math.Min(area.X + area.Width + thick, monitor.X + monitor.Width), bottom = Math.Min(area.Y + area.Height + thick, monitor.Y + monitor.Height);
        if (right - left < 4 * thick || bottom - top < 4 * thick) { foreach (var s in edges) s.Hide(); label.Hide(); return; }
        Edge(edges[0], left, top, right - left, thick); Edge(edges[1], left, bottom - thick, right - left, thick);
        Edge(edges[2], left, top, thick, bottom - top); Edge(edges[3], right - thick, top, thick, bottom - top);
        label.Draw(Label(text, dpi));
        label.MoveTo((left + right - label.Width) / 2, top);

        void Edge(Sprite sprite, int x, int y, int width, int height)
        {
            var picture = new Picture(width, height);
            // Dark lines at both sides, so that the frame shows on white and yellow too.
            for (var py = 0; py < height; py++)
                for (var px = 0; px < width; px++)
                {
                    int fromX = Math.Min(px + x - left, right - 1 - px - x), fromY = Math.Min(py + y - top, bottom - 1 - py - y), depth = Math.Min(fromX, fromY);
                    picture.Set(px, py, depth == 0 || depth >= thick - 1 ? Black : Yellow, 1);
                }
            sprite.Draw(picture);
            sprite.MoveTo(x, y);
        }
    }

    static Picture Ring(int dpi, bool pressed)
    {
        double scale = dpi / 96.0, outer = (pressed ? 32 : 42) * scale, width = (pressed ? 10 : 8) * scale, line = 2 * scale;
        var size = (int)(88 * scale) | 1;
        var picture = new Picture(size, size);
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var distance = Math.Sqrt(Math.Pow(x - size / 2, 2) + Math.Pow(y - size / 2, 2));
                double Inside(double radius) => Math.Clamp(radius - distance + 0.5, 0, 1);
                double all = Inside(outer), yellow = Inside(outer - line), hole = Inside(outer - line - width), fill = Inside(outer - 2 * line - width);
                var black = Math.Max(all - yellow, hole - fill);
                picture.Set(x, y, Black, black);
                picture.Add(x, y, Yellow, yellow - hole + fill * (pressed ? 0.45 : 0.2));
            }
        return picture;
    }

    static Picture Label(string text, int dpi)
    {
        const uint measure = 0x400, singleLine = 0x20, center = 0x5; // Both ways
        var dc = CreateCompatibleDC(0);
        var font = CreateFontW(-16 * dpi / 96, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI"); // Smooth without colored edges
        var oldFont = SelectObject(dc, font);
        try
        {
            var size = new Rect();
            _ = DrawTextW(dc, text, text.Length, ref size, measure | singleLine);
            int width = size.Right + 28 * dpi / 96, height = size.Bottom + 10 * dpi / 96, radius = 8 * dpi / 96;
            var info = new BitmapInfoHeader { Size = sizeof(BitmapInfoHeader), Width = width, Height = -height, Planes = 1, BitCount = 32 };
            var bitmap = CreateDIBSection(dc, info, 0, out var bits, 0, 0);
            var oldBitmap = SelectObject(dc, bitmap);
            var pixels = new Span<byte>((void*)bits, width * height * 4);
            for (var i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 1], pixels[i + 2]) = Yellow;
            _ = SetBkMode(dc, 1);
            _ = SetTextColor(dc, 0x111111);
            var all = new Rect { Right = width, Bottom = height };
            _ = DrawTextW(dc, text, text.Length, ref all, singleLine | center);
            GdiFlush();
            var picture = new Picture(width, height);
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    // Round corners at the bottom; the top joins the frame.
                    double dx = Math.Max(0, Math.Max(radius - x, x - (width - 1 - radius))), dy = Math.Max(0, y - (height - 1 - radius));
                    var i = (y * width + x) * 4;
                    picture.Set(x, y, (pixels[i], pixels[i + 1], pixels[i + 2]), Math.Clamp(radius - Math.Sqrt(dx * dx + dy * dy) + 0.5, 0, 1));
                }
            SelectObject(dc, oldBitmap); DeleteObject(bitmap);
            return picture;
        }
        finally { SelectObject(dc, oldFont); DeleteObject(font); DeleteDC(dc); }
    }

    static (Area Bounds, int Dpi) MonitorAt(int x, int y)
    {
        var monitor = MonitorFromPoint(new() { X = x, Y = y }, 2);
        var info = new MonitorInfo { Size = sizeof(MonitorInfo) };
        GetMonitorInfoW(monitor, ref info);
        return (new(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top), GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? (int)dpi : 96);
    }

    /// <summary>Pixels with transparency, colors multiplied by it, as Windows wants them.</summary>
    sealed class Picture(int width, int height)
    {
        public int Width => width;
        public int Height => height;
        public byte[] Pixels { get; } = new byte[width * height * 4];
        public void Set(int x, int y, (byte B, byte G, byte R) color, double alpha)
        {
            var p = Pixels.AsSpan((y * width + x) * 4, 4);
            p[0] = (byte)(color.B * alpha); p[1] = (byte)(color.G * alpha); p[2] = (byte)(color.R * alpha); p[3] = (byte)(255 * alpha);
        }
        public void Add(int x, int y, (byte B, byte G, byte R) color, double alpha)
        {
            var p = Pixels.AsSpan((y * width + x) * 4, 4);
            alpha = Math.Clamp(alpha, 0, 1 - p[3] / 255.0);
            p[0] += (byte)(color.B * alpha); p[1] += (byte)(color.G * alpha); p[2] += (byte)(color.R * alpha); p[3] += (byte)(255 * alpha);
        }
    }

    /// <summary>A borderless window that shows a picture and lets the mouse through.</summary>
    sealed class Sprite : IDisposable
    {
        const uint TopMost = 0x8, Transparent = 0x20, ToolWindow = 0x80, Layered = 0x80000, NoActivate = 0x08000000, Popup = 0x80000000;
        readonly nint _window = CreateWindowExW(TopMost | Transparent | ToolWindow | Layered | NoActivate, "STATIC", null, Popup, 0, 0, 1, 1, 0, 0, 0, 0);
        bool _visible;
        (int, int) _at;

        public Sprite(bool exclude) => IsExcluded = exclude && SetWindowDisplayAffinity(_window, 0x11);
        public bool IsExcluded { get; }
        public int Width { get; private set; }
        public int Height { get; private set; }

        public void Draw(Picture picture)
        {
            (Width, Height) = (picture.Width, picture.Height);
            var dc = CreateCompatibleDC(0);
            var info = new BitmapInfoHeader { Size = sizeof(BitmapInfoHeader), Width = Width, Height = -Height, Planes = 1, BitCount = 32 };
            var bitmap = CreateDIBSection(dc, info, 0, out var bits, 0, 0);
            picture.Pixels.CopyTo(new Span<byte>((void*)bits, picture.Pixels.Length));
            var old = SelectObject(dc, bitmap);
            Point size = new() { X = Width, Y = Height }, from = default;
            uint blend = 0x01FF0000; // Use the transparency of each pixel
            UpdateLayeredWindow(_window, 0, null, &size, dc, &from, 0, &blend, 2);
            SelectObject(dc, old); DeleteObject(bitmap); DeleteDC(dc);
        }

        const uint NoSize = 0x1, NoMove = 0x2, NoActivation = 0x10, ShowIt = 0x40, HideIt = 0x80;
        public void MoveTo(int x, int y)
        {
            if (_visible && _at == (x, y)) return;
            SetWindowPos(_window, -1, x, y, 0, 0, NoSize | NoActivation | ShowIt);
            (_visible, _at) = (true, (x, y));
        }
        public void Raise() { if (_visible) SetWindowPos(_window, -1, 0, 0, 0, 0, NoSize | NoMove | NoActivation); }
        public void Hide() { if (_visible) SetWindowPos(_window, 0, 0, 0, 0, 0, NoSize | NoMove | NoActivation | HideIt | 0x4); _visible = false; }
        public void Dispose() => DestroyWindow(_window);
    }

    // ---- Windows API ----

    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfoHeader { public int Size, Width, Height; public ushort Planes, BitCount; public uint Compression, ImageSize; public int XPerMeter, YPerMeter; public uint Used, Important; }
    [StructLayout(LayoutKind.Sequential)] struct WindowMessage { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; }

    [LibraryImport("user32")] private static partial nint SetThreadDpiAwarenessContext(nint context);
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateWindowExW(uint extended, string type, string? title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint module, nint data);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowDisplayAffinity(nint window, uint affinity);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool UpdateLayeredWindow(nint window, nint screen, Point* at, Point* size, nint dc, Point* from, uint key, uint* blend, uint flags);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PeekMessageW(out WindowMessage message, nint window, uint min, uint max, uint remove);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(in WindowMessage message);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32")] private static partial nint MonitorFromPoint(Point point, uint otherwise);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] private static partial int DrawTextW(nint dc, string text, int length, ref Rect area, uint format);
    [LibraryImport("shcore")] private static partial int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [LibraryImport("dwmapi")] private static partial int DwmFlush();
    [LibraryImport("gdi32")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32")] private static partial nint CreateDIBSection(nint dc, in BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);
    [LibraryImport("gdi32")] private static partial nint SelectObject(nint dc, nint item);
    [LibraryImport("gdi32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateFontW(int height, int width, int angle, int orientation, int weight, uint italic, uint underline, uint strike, uint charset, uint precision, uint clip, uint quality, uint family, string name);
    [LibraryImport("gdi32")] private static partial int SetBkMode(nint dc, int mode);
    [LibraryImport("gdi32")] private static partial uint SetTextColor(nint dc, uint color);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GdiFlush();
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(nint item);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteDC(nint dc);
}
