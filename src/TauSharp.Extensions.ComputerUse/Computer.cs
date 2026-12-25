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
        _display = number - 1;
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
        IDisposable? key;
        lock (Gate) { if (_owner != this) return; _owner = null; (key, _stopKey) = (_stopKey, null); }
        key?.Dispose();
    }

    public async Task ClickAsync(int x, int y, MouseButton button, int count, IReadOnlyList<int> held, CancellationToken ct)
    {
        Desktop.Move(x, y);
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
        Desktop.Move(from.X, from.Y);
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

    public void Dispose() { Release(); if (_desktop.IsValueCreated) _desktop.Value.Dispose(); }
}
