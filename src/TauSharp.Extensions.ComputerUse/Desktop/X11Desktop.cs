using System.Runtime.InteropServices;
using System.Text;

namespace TauSharp.Extensions.ComputerUse;

/// <summary>Linux through Xlib and the XTest extension. All monitors are one display.</summary>
sealed unsafe partial class X11Desktop : IDesktop
{
    readonly Lock _lock = new();
    readonly nint _x, _root;
    readonly int _spareKey;

    readonly string? _name;

    X11Desktop(nint x, string? name)
    {
        _x = x; _name = name; _root = XDefaultRootWindow(x);
        // A key without a symbol is lent to characters that the layout does not have.
        XDisplayKeycodes(x, out var min, out var max);
        for (var code = max; code >= min && _spareKey == 0; code--) if (Symbols(code).All(s => s == 0)) _spareKey = code;
    }

    /// <param name="name">Such as <c>:0</c>. Null takes it from DISPLAY.</param>
    public static X11Desktop Open(string? name = null)
    {
        if (name is null && Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland") throw new PlatformNotSupportedException("Computer use needs an X11 session. Wayland does not let programs see the screen or use the mouse of others.");
        try
        {
            _ = XInitThreads();
            XSetErrorHandler(&Ignore);
            var x = XOpenDisplay(name);
            if (x == 0) throw new PlatformNotSupportedException("There is no X11 display to use. Is DISPLAY set?");
            if (!XTestQueryExtension(x, out _, out _, out _, out _)) { _ = XCloseDisplay(x); throw new PlatformNotSupportedException("The X11 display does not have the XTEST extension."); }
            return new(x, name);
        }
        catch (DllNotFoundException) { throw new PlatformNotSupportedException("Computer use needs the libraries libX11 and libXtst."); }
    }

    // The standard handler ends the process, for example when a window closes while its title is read.
    [UnmanagedCallersOnly] static int Ignore(nint display, nint error) => 0;

    public IReadOnlyList<DisplayInfo> GetDisplays() { lock (_lock) return [new(new(0, 0, XDisplayWidth(_x, XDefaultScreen(_x)), XDisplayHeight(_x, XDefaultScreen(_x))), true)]; }

    public Frame Capture(Area area)
    {
        lock (_lock)
        {
            const int zPixmap = 2;
            var image = XGetImage(_x, _root, area.X, area.Y, (uint)area.Width, (uint)area.Height, nuint.MaxValue, zPixmap);
            if (image is null) throw new InvalidOperationException("X11 did not allow a screenshot.");
            try
            {
                if (image->BitsPerPixel != 32) throw new PlatformNotSupportedException($"Screens with {image->BitsPerPixel} bits per pixel are not supported.");
                var pixels = new byte[area.Width * area.Height * 4];
                for (var y = 0; y < area.Height; y++) new Span<byte>(image->Data + y * image->BytesPerLine, area.Width * 4).CopyTo(pixels.AsSpan(y * area.Width * 4));
                return new(area.Width, area.Height, pixels);
            }
            finally { _ = XDestroyImage(image); }
        }
    }

    public string? ActiveWindow
    {
        get
        {
            lock (_lock)
            {
                if (Property(_root, "_NET_ACTIVE_WINDOW") is not { Length: >= 8 } id || BitConverter.ToInt64(id) is not (not 0 and var window)) return null;
                return (Property((nint)window, "_NET_WM_NAME") ?? Property((nint)window, "WM_NAME")) is { Length: > 0 } name ? Encoding.UTF8.GetString(name) : null;
            }
        }
    }

    byte[]? Property(nint window, string name)
    {
        if (XGetWindowProperty(_x, window, XInternAtom(_x, name, false), 0, 256, false, 0, out _, out var format, out var count, out _, out var data) != 0 || data is null) return null;
        // Xlib hands out 32-bit items as longs.
        var bytes = new Span<byte>(data, (int)count * (format == 32 ? sizeof(nint) : format / 8)).ToArray();
        _ = XFree(data);
        return bytes.Length == 0 ? null : bytes;
    }

    // A frame would be in the screenshots here, and X11 has no common way to leave it out.
    public IHighlight? CreateHighlight() => null;
    public IReadOnlyList<WindowInfo> GetWindows() => [];
    public bool Activate(nint window) => false;
    public void Launch(string what) => Desktops.Start(what);
    public (int X, int Y)? Mouse => null;

    public void Move(int x, int y) { lock (_lock) { XTestFakeMotionEvent(_x, -1, x, y, 0); _ = XSync(_x, false); } }

    public void Button(MouseButton button, bool down) => Button(button switch { MouseButton.Left => 1, MouseButton.Middle => 2, _ => 3 }, down);
    void Button(uint number, bool down) { lock (_lock) { XTestFakeButtonEvent(_x, number, down, 0); _ = XSync(_x, false); } }

    public void Scroll(int right, int down)
    {
        for (var i = 0; i < Math.Abs(down); i++) Click(down > 0 ? 5u : 4);
        for (var i = 0; i < Math.Abs(right); i++) Click(right > 0 ? 7u : 6);
        void Click(uint number) { Button(number, true); Button(number, false); }
    }

    static readonly Dictionary<string, nuint> KeySymbols = new()
    {
        ["ctrl"] = 0xffe3, ["alt"] = 0xffe9, ["shift"] = 0xffe1, ["win"] = 0xffeb, ["enter"] = 0xff0d, ["escape"] = 0xff1b, ["tab"] = 0xff09, ["space"] = 0x20, ["backspace"] = 0xff08,
        ["delete"] = 0xffff, ["insert"] = 0xff63, ["home"] = 0xff50, ["end"] = 0xff57, ["pageup"] = 0xff55, ["pagedown"] = 0xff56,
        ["up"] = 0xff52, ["down"] = 0xff54, ["left"] = 0xff51, ["right"] = 0xff53, ["printscreen"] = 0xff61, ["menu"] = 0xff67,
    };

    public IReadOnlyList<int> ResolveKeys(KeyCombination keys)
    {
        lock (_lock)
        {
            var codes = keys.Modifiers.Select(m => (int)XKeysymToKeycode(_x, KeySymbols[m])).ToList();
            if (keys.Key is not { } key) return codes;
            var symbol = KeySymbols.TryGetValue(key, out var known) ? known : key.Length > 1 ? 0xffbd + nuint.Parse(key.AsSpan(1)) : Symbol(new Rune(key[0]));
            if (Find(symbol) is not { } found) throw new ArgumentException($"The keyboard layout has no key for \"{key}\". Use the action \"type\" for text.");
            var shift = (int)XKeysymToKeycode(_x, KeySymbols["shift"]);
            if (found.Shift && !codes.Contains(shift)) codes.Add(shift);
            codes.Add(found.Code);
            return codes;
        }
    }

    public void Key(int code, bool down) { lock (_lock) { XTestFakeKeyEvent(_x, (uint)code, down, 0); _ = XSync(_x, false); } }

    public void Type(string text)
    {
        lock (_lock)
        {
            var shift = (int)XKeysymToKeycode(_x, KeySymbols["shift"]);
            foreach (var rune in text.EnumerateRunes())
            {
                var symbol = rune.Value switch { '\n' => (nuint)0xff0d, '\t' => (nuint)0xff09, _ => Symbol(rune) };
                if (Find(symbol) is { } key)
                {
                    if (key.Shift) Key(shift, true);
                    Key(key.Code, true); Key(key.Code, false);
                    if (key.Shift) Key(shift, false);
                }
                else if (_spareKey != 0)
                {
                    _ = XChangeKeyboardMapping(_x, _spareKey, 1, &symbol, 1); _ = XSync(_x, false);
                    Thread.Sleep(30); // Programs read the new layout first.
                    Key(_spareKey, true); Key(_spareKey, false);
                    Thread.Sleep(30);
                    nuint none = 0; _ = XChangeKeyboardMapping(_x, _spareKey, 1, &none, 1); _ = XSync(_x, false);
                }
                else throw new InvalidOperationException($"\"{rune}\" cannot be typed with this keyboard layout.");
            }
        }
    }

    static nuint Symbol(Rune rune) => rune.Value is >= 0x20 and < 0x100 ? (nuint)rune.Value : 0x01000000 + (nuint)rune.Value;

    (int Code, bool Shift)? Find(nuint symbol)
    {
        var code = XKeysymToKeycode(_x, symbol);
        if (code == 0) return null;
        var symbols = Symbols(code);
        return symbols.ElementAtOrDefault(0) == symbol ? (code, false) : symbols.ElementAtOrDefault(1) == symbol ? (code, true) : null;
    }

    nuint[] Symbols(int code)
    {
        var list = XGetKeyboardMapping(_x, (byte)code, 1, out var count);
        if (list is null) return [];
        var symbols = new Span<nuint>(list, count).ToArray();
        _ = XFree(list);
        // A letter key may only list the small letter.
        if (symbols is [>= 'a' and <= 'z', 0, ..]) symbols[1] = symbols[0] - 32;
        return symbols;
    }

    public IDisposable? WatchStopKey(Action stop)
    {
        // Its own connection, because reading events would otherwise hold up everything else.
        var x = XOpenDisplay(_name);
        if (x == 0) return null;
        var code = XKeysymToKeycode(x, KeySymbols["escape"]);
        const uint controlAlt = 4 | 8, capsLock = 2, numLock = 16;
        foreach (var locks in (ReadOnlySpan<uint>)[0, capsLock, numLock, capsLock | numLock]) _ = XGrabKey(x, code, controlAlt | locks, XDefaultRootWindow(x), true, 1, 1);
        _ = XSync(x, false);
        var watch = new CancellationTokenSource();
        var thread = new Thread(() =>
        {
            var buffer = stackalloc nint[24]; // An XEvent has the size of 24 longs and starts with its type.
            while (!watch.IsCancellationRequested)
                if (XPending(x) == 0) Thread.Sleep(50);
                else { _ = XNextEvent(x, buffer); if (*(int*)buffer == 2) stop(); }
            _ = XCloseDisplay(x); // Also ends the grab.
        }) { IsBackground = true, Name = "Computer use stop key" };
        thread.Start();
        return new Watch(thread, watch);
    }

    sealed class Watch(Thread thread, CancellationTokenSource source) : IDisposable { public void Dispose() { source.Cancel(); if (Thread.CurrentThread != thread) thread.Join(1000); } }

    public void Dispose() { lock (_lock) _ = XCloseDisplay(_x); }

    // ---- Xlib. Window, Atom, KeySym and mask are longs. ----

    [StructLayout(LayoutKind.Sequential)]
    struct XImage { public int Width, Height, XOffset, Format; public byte* Data; public int ByteOrder, BitmapUnit, BitmapBitOrder, BitmapPad, Depth, BytesPerLine, BitsPerPixel; }

    const string X = "libX11.so.6", Test = "libXtst.so.6";
    [LibraryImport(X)] private static partial int XInitThreads();
    [LibraryImport(X)] private static partial nint XSetErrorHandler(delegate* unmanaged<nint, nint, int> handler);
    [LibraryImport(X, StringMarshalling = StringMarshalling.Utf8)] private static partial nint XOpenDisplay(string? name);
    [LibraryImport(X)] private static partial int XCloseDisplay(nint x);
    [LibraryImport(X)] private static partial nint XDefaultRootWindow(nint x);
    [LibraryImport(X)] private static partial int XDefaultScreen(nint x);
    [LibraryImport(X)] private static partial int XDisplayWidth(nint x, int screen);
    [LibraryImport(X)] private static partial int XDisplayHeight(nint x, int screen);
    [LibraryImport(X)] private static partial int XSync(nint x, [MarshalAs(UnmanagedType.Bool)] bool discard);
    [LibraryImport(X)] private static partial int XFree(void* data);
    [LibraryImport(X)] private static partial XImage* XGetImage(nint x, nint window, int left, int top, uint width, uint height, nuint planes, int format);
    [LibraryImport(X)] private static partial int XDestroyImage(XImage* image);
    [LibraryImport(X, StringMarshalling = StringMarshalling.Utf8)] private static partial nint XInternAtom(nint x, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyExisting);
    [LibraryImport(X)] private static partial int XGetWindowProperty(nint x, nint window, nint property, nint offset, nint length, [MarshalAs(UnmanagedType.Bool)] bool delete, nint wanted, out nint type, out int format, out nuint count, out nuint left, out byte* data);
    [LibraryImport(X)] private static partial int XDisplayKeycodes(nint x, out int min, out int max);
    [LibraryImport(X)] private static partial byte XKeysymToKeycode(nint x, nuint symbol);
    [LibraryImport(X)] private static partial nuint* XGetKeyboardMapping(nint x, byte first, int count, out int symbolsPerKey);
    [LibraryImport(X)] private static partial int XChangeKeyboardMapping(nint x, int first, int symbolsPerKey, nuint* symbols, int count);
    [LibraryImport(X)] private static partial int XGrabKey(nint x, int code, uint modifiers, nint window, [MarshalAs(UnmanagedType.Bool)] bool ownerEvents, int pointerMode, int keyboardMode);
    [LibraryImport(X)] private static partial int XPending(nint x);
    [LibraryImport(X)] private static partial int XNextEvent(nint x, void* e);
    [LibraryImport(Test)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool XTestQueryExtension(nint x, out int e, out int error, out int major, out int minor);
    [LibraryImport(Test)] private static partial int XTestFakeMotionEvent(nint x, int screen, int left, int top, nuint delay);
    [LibraryImport(Test)] private static partial int XTestFakeButtonEvent(nint x, uint button, [MarshalAs(UnmanagedType.Bool)] bool down, nuint delay);
    [LibraryImport(Test)] private static partial int XTestFakeKeyEvent(nint x, uint code, [MarshalAs(UnmanagedType.Bool)] bool down, nuint delay);
}
