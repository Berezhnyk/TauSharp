using TauSharp.Ai;

namespace TauSharp.Extensions.ComputerUse;

/// <summary>
/// One conversation's access to the desktop. The model works with a scaled-down copy of the display it looked at last,
/// because models are imprecise with the positions of large screens; this class converts them.
/// </summary>
sealed class Computer(Func<IDesktop> open) : IDisposable
{
    const int LongestSide = 1280;

    // Two conversations that move the same mouse would get in each other's way, so one has it until its run ends.
    static readonly Lock Gate = new();
    static Computer? _owner;

    readonly Lazy<IDesktop> _desktop = new(open);
    int _display;
    IDisposable? _stopKey;
    IHighlight? _highlight;
    nint _window;

    public IDesktop Desktop => _desktop.Value;
    /// <summary>The display that positions refer to.</summary>
    public DisplayInfo Display { get { var displays = Desktop.GetDisplays(); return displays[_display < displays.Count ? _display : 0]; } }
    /// <summary>Size of the display as the model knows it.</summary>
    public (int Width, int Height) Size => SizeOf(Display.Bounds);

    static (int, int) SizeOf(Area area)
    {
        var factor = Math.Min(1, (double)LongestSide / Math.Max(area.Width, area.Height));
        return ((int)Math.Round(area.Width * factor), (int)Math.Round(area.Height * factor));
    }

    public void SelectDisplay(int number)
    {
        var displays = Desktop.GetDisplays();
        if (number < 1 || number > displays.Count) throw new ArgumentException(displays.Count == 1 ? "There is only display 1." : $"There are displays 1 to {displays.Count}.");
        (_display, _window) = (number - 1, 0);
    }

    /// <summary>Watches one window from now on. An empty title goes back to the display.</summary>
    public WindowInfo? SelectWindow(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) { _window = 0; return null; }
        var windows = Desktop.GetWindows();
        if (windows.Count == 0) throw new InvalidOperationException("Windows cannot be told apart on this system. Look at the whole screen.");
        var window = windows.FirstOrDefault(w => w.Title.Equals(title, StringComparison.OrdinalIgnoreCase)) ?? windows.FirstOrDefault(w => w.Title.Contains(title, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No window has \"{title}\" in its title. There are: {string.Join("; ", windows.Take(12).Select(w => w.Title))}");
        int x = window.Bounds.X + window.Bounds.Width / 2, y = window.Bounds.Y + window.Bounds.Height / 2;
        var displays = Desktop.GetDisplays().ToList();
        _display = Math.Max(0, displays.FindIndex(d => x >= d.Bounds.X && x < d.Bounds.X + d.Bounds.Width && y >= d.Bounds.Y && y < d.Bounds.Y + d.Bounds.Height));
        _window = window.Id;
        return window;
    }

    /// <summary>The watched window, or null while the whole display is watched or when the window is gone.</summary>
    public WindowInfo? Window => _window == 0 ? null : Desktop.GetWindows().FirstOrDefault(w => w.Id == _window);

    /// <summary>The part of the desktop that is watched.</summary>
    public Area Watched
    {
        get
        {
            var display = Display.Bounds;
            if (Window?.Bounds is not { } w) return display;
            int left = Math.Max(w.X, display.X), top = Math.Max(w.Y, display.Y), right = Math.Min(w.X + w.Width, display.X + display.Width), bottom = Math.Min(w.Y + w.Height, display.Y + display.Height);
            return right - left < 16 || bottom - top < 16 ? display : new(left, top, right - left, bottom - top);
        }
    }

    /// <summary>Shows the user what is watched, until <see cref="Release"/>.</summary>
    public void Highlight()
    {
        var window = Window;
        var what = window is null ? "screen" : "window";
        (_highlight ??= Desktop.CreateHighlight())?.Show(Display.Bounds, window, IsActive ? $"TauSharp is using this {what}{(_stopKey is null ? "" : "  ·  Ctrl+Alt+Esc stops")}" : $"TauSharp is looking at this {what}", IsActive);
    }

    /// <summary>Turns a part of the display, in the model's positions, into one of the desktop.</summary>
    public Area ToDesktop(Area part)
    {
        var (width, height) = Size;
        var bounds = Display.Bounds;
        int left = Math.Clamp(part.X, 0, width - 1), top = Math.Clamp(part.Y, 0, height - 1);
        int right = Math.Clamp(part.X + part.Width, left + 1, width), bottom = Math.Clamp(part.Y + part.Height, top + 1, height);
        int X(int x) => bounds.X + (int)((long)x * bounds.Width / width);
        int Y(int y) => bounds.Y + (int)((long)y * bounds.Height / height);
        return new(X(left), Y(top), X(right) - X(left), Y(bottom) - Y(top));
    }

    public (int X, int Y) ToDesktop(double x, double y)
    {
        var (width, height) = Size;
        if (x < 0 || y < 0 || x > width || y > height) throw new ArgumentException(FormattableString.Invariant($"{x}, {y} is outside of the screen, which is {width} x {height}."));
        var bounds = Display.Bounds;
        // The middle of the area that the scaled pixel covers.
        return (bounds.X + Math.Min(bounds.Width - 1, (int)((x + 0.5) * bounds.Width / width)), bounds.Y + Math.Min(bounds.Height - 1, (int)((y + 0.5) * bounds.Height / height)));
    }

    /// <summary>A place in a captured area, in the model's positions.</summary>
    public (int X, int Y) FromCapture(Area captured, Place place)
    {
        var (width, height) = Size;
        var bounds = Display.Bounds;
        return (Math.Clamp((int)((captured.X - bounds.X + place.X * captured.Width) * width / bounds.Width), 0, width - 1), Math.Clamp((int)((captured.Y - bounds.Y + place.Y * captured.Height) * height / bounds.Height), 0, height - 1));
    }

    /// <summary>A picture for a model that uses the positions itself, no larger than the model's screen.</summary>
    public static Frame Shrink(Frame frame) { var (width, height) = SizeOf(new(0, 0, frame.Width, frame.Height)); return frame.Resize(width, height); }

    /// <summary>Reserves mouse and keyboard until <see cref="Release"/>.</summary>
    /// <returns>False when the stop key could not be reserved, because another program uses it.</returns>
    public bool Acquire(Action stop)
    {
        lock (Gate)
        {
            if (_owner is not null && _owner != this) throw new InvalidOperationException("Another conversation is using the mouse and keyboard. Try again when it has finished.");
            if (_owner is null) { _stopKey = Desktop.WatchStopKey(stop); _owner = this; }
            return _stopKey is not null;
        }
    }

    public bool IsActive { get { lock (Gate) return _owner == this; } }

    public void Release()
    {
        _highlight?.Hide();
        IDisposable? key;
        lock (Gate) { if (_owner != this) return; _owner = null; (key, _stopKey) = (_stopKey, null); }
        key?.Dispose();
    }

    /// <summary>Lets the mouse glide, so that the user can follow it.</summary>
    public async Task MoveAsync(int x, int y, CancellationToken ct)
    {
        const int steps = 14;
        if (_highlight is not null && Desktop.Mouse is { } from)
            for (var i = 1; i < steps; i++)
            {
                var way = 1 - Math.Pow(1 - (double)i / steps, 3); // Slows down at the end
                Desktop.Move((int)(from.X + (x - from.X) * way), (int)(from.Y + (y - from.Y) * way));
                await Task.Delay(12, ct);
            }
        Desktop.Move(x, y);
    }

    public async Task ClickAsync(int x, int y, MouseButton button, int count, IReadOnlyList<int> held, CancellationToken ct)
    {
        await MoveAsync(x, y, ct);
        await Task.Delay(50, ct); // Many programs only react to a click where they saw the mouse arrive.
        await HoldAsync(held, async () =>
        {
            for (var i = 0; i < count; i++)
            {
                Desktop.Button(button, true);
                try { await Task.Delay(30, CancellationToken.None); } finally { Desktop.Button(button, false); }
                if (i < count - 1) await Task.Delay(60, CancellationToken.None);
            }
        });
    }

    public async Task DragAsync((int X, int Y) from, (int X, int Y) to, IReadOnlyList<int> held, CancellationToken ct)
    {
        await MoveAsync(from.X, from.Y, ct);
        await Task.Delay(50, ct);
        await HoldAsync(held, async () =>
        {
            Desktop.Button(MouseButton.Left, true);
            try
            {
                await Task.Delay(100, ct);
                const int steps = 20;
                for (var i = 1; i <= steps; i++) { Desktop.Move(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps); await Task.Delay(15, ct); }
                await Task.Delay(100, ct);
            }
            finally { Desktop.Button(MouseButton.Left, false); }
        });
    }

    public Task PressAsync(IReadOnlyList<int> keys) => HoldAsync(keys, () => Task.Delay(30));

    /// <summary>Whatever happens, no key stays down.</summary>
    async Task HoldAsync(IReadOnlyList<int> keys, Func<Task> action)
    {
        var down = new Stack<int>();
        try
        {
            foreach (var key in keys) { Desktop.Key(key, true); down.Push(key); await Task.Delay(10, CancellationToken.None); }
            await action();
        }
        finally { while (down.TryPop(out var key)) Desktop.Key(key, false); }
    }

    public async Task TypeAsync(string text, CancellationToken ct)
    {
        const int part = 20;
        text = text.ReplaceLineEndings("\n");
        for (var i = 0; i < text.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var length = Math.Min(part, text.Length - i);
            if (char.IsHighSurrogate(text[i + length - 1]) && i + length < text.Length) length++;
            Desktop.Type(text.Substring(i, length));
            i += length;
            await Task.Delay(15, ct); // Leaves programs time to keep up.
        }
    }

    public void Dispose() { Release(); _highlight?.Dispose(); if (_desktop.IsValueCreated) _desktop.Value.Dispose(); }
}
