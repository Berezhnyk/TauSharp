using System.Diagnostics;
using TauSharp.Ai;

namespace TauSharp.Extensions.ComputerUse;

/// <summary>
/// One conversation's access to the desktop. The model works with a scaled-down copy of the display it looked at last,
/// because models are imprecise with the positions of large screens; this class converts them.
/// </summary>
sealed class Computer(Func<IDesktop> open) : IDisposable
{
    const int LongestSide = 1280, WideSide = 1568, WideHeight = 720;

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
    /// <summary>What positions refer to when the model has seen a picture of only a part of the display.</summary>
    public Area? View { get; set; }
    Area Seen => View ?? Display.Bounds;
    /// <summary>Size of the display, or of the seen part, as the model knows it.</summary>
    public (int Width, int Height) Size => SizeOf(Seen);

    static (int, int) SizeOf(Area area)
    {
        int longer = Math.Max(area.Width, area.Height), shorter = Math.Min(area.Width, area.Height);
        // Text on a very wide screen would be too small to read at the usual width.
        var factor = Math.Min(1, Math.Max((double)LongestSide / longer, Math.Min((double)WideSide / longer, (double)WideHeight / shorter)));
        return ((int)Math.Round(area.Width * factor), (int)Math.Round(area.Height * factor));
    }

    public void SelectDisplay(int number)
    {
        var displays = Desktop.GetDisplays();
        if (number < 1 || number > displays.Count) throw new ArgumentException(displays.Count == 1 ? "There is only display 1." : $"There are displays 1 to {displays.Count}.");
        (_display, _window, View) = (number - 1, 0, null);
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

    Task<IReadOnlyList<ControlInfo>>? _reading;

    /// <summary>The controls of the active window, or none when its program takes too long to tell.</summary>
    public async Task<IReadOnlyList<ControlInfo>> ControlsAsync(CancellationToken ct)
    {
        if (_reading is { IsCompleted: false }) return []; // A program that hangs. One waiting thread is enough.
        // The first time takes longer, because Windows and the program get ready for it. That can be more than two seconds.
        _reading = Task.Run(() =>
        {
            // The program is not ours, so its answers can fail in any way, for example because the window has just closed.
            for (var i = 1; ; i++)
                try { return WithoutFrames(Desktop.GetControls()); }
                // A menu that opens or closes meanwhile breaks the reading, and it works again a moment later.
                catch (Exception e) when (e is not OutOfMemoryException) { if (i == 4) return []; Thread.Sleep(150); }
        }, CancellationToken.None);
        try { return await _reading.WaitAsync(TimeSpan.FromSeconds(5), ct); } catch (TimeoutException) { return []; }
    }

    /// <summary>
    /// Leaves out what is there twice: an item of a list often holds one button with the same name. A target would then not be clear, and
    /// the list for the model twice as long. The state of the outer one, such as "selected", is kept.
    /// </summary>
    static IReadOnlyList<ControlInfo> WithoutFrames(IReadOnlyList<ControlInfo> controls)
    {
        var kept = new List<ControlInfo>();
        foreach (var control in controls.Distinct())
        {
            // The outer one comes first.
            var frame = control.Kind is "text" or ControlInfo.Area || control.Name.Length == 0 ? -1 : kept.FindLastIndex(k => k.Kind == "item" && k.Name == control.Name && Contains(k.Bounds, control.Bounds));
            if (frame < 0) { kept.Add(control); continue; }
            kept[frame] = control with { State = string.Join(", ", new[] { kept[frame].State, control.State }.SelectMany(s => s.Split(", ", StringSplitOptions.RemoveEmptyEntries)).Distinct()) };
        }
        return kept;

        static bool Contains(Area outer, Area inner) => inner.X >= outer.X && inner.Y >= outer.Y && inner.X + inner.Width <= outer.X + outer.Width && inner.Y + inner.Height <= outer.Y + outer.Height;
    }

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

    /// <summary>Brings the first window with this title to the front.</summary>
    public WindowInfo Activate(string title)
    {
        var before = _window;
        var window = SelectWindow(title) ?? throw new ArgumentException("activate needs a part of the window's title.");
        if (Desktop.Activate(window.Id)) return window;
        _window = before;
        throw new InvalidOperationException($"Windows did not bring \"{window.Title}\" to the front. Click it instead.");
    }

    /// <summary>Lets a window fill the screen: the first one with this title, or the one in front.</summary>
    public async Task<WindowInfo> MaximizeAsync(string? title, CancellationToken ct)
    {
        var window = title is { Length: > 0 } ? Activate(title) : Desktop.GetWindows().FirstOrDefault() ?? throw new InvalidOperationException("Windows cannot be told apart on this system.");
        Desktop.Maximize(window.Id);
        await Task.Delay(500, ct); // It grows, and then arranges its content.
        return window;
    }

    /// <summary>Sets a slider or number field to a value, and returns the one that it then has.</summary>
    /// <returns>What the control then shows, which can be on another scale, or else its value.</returns>
    public async Task<string> SetAsync(string target, double value, CancellationToken ct)
    {
        for (var i = 1; ; i++)
        {
            var sliders = (await ControlsAsync(ct)).Where(c => c.Kind is "slider" or "number field").ToList();
            var control = sliders.FirstOrDefault(c => c.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
            double? now = null;
            // The program is not ours, so it can fail in any way.
            if (control is not null) try { now = await Task.Run(() => Desktop.SetValue(control, value), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), ct); } catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException)) { }
            if (now is null && i < 5) { await Task.Delay(200, ct); continue; } // It can still slide into its place after the step before.
            if (control is null) throw new ArgumentException($"No slider or number field is named \"{target}\". {(sliders.Count == 0 ? "The system shows none in the active window." : $"There are: {string.Join("; ", sliders.Select(c => c.Name))}")}");
            if (now is null) throw new InvalidOperationException($"\"{control.Name}\" could not be set directly. Click it and use the arrow keys, home or end.");
            await Task.Delay(50, ct);
            var shown = (await ControlsAsync(ct)).FirstOrDefault(c => c.Kind == control.Kind && c.Name == control.Name)?.Value;
            return FormattableString.Invariant($"{now:0.##}") + (shown is null ? "" : $", which it shows as \"{shown}\"");
        }
    }

    /// <summary>Opens a program and waits for its window. Null when none has appeared.</summary>
    public async Task<WindowInfo?> OpenAsync(string what, CancellationToken ct)
    {
        var known = Desktop.GetWindows().Select(w => w.Id).ToHashSet();
        var front = Desktop.GetWindows().FirstOrDefault()?.Id;
        Desktop.Launch(what);
        for (var i = 0; i < 80; i++)
        {
            await Task.Delay(100, ct);
            var windows = Desktop.GetWindows();
            if (windows.Count == 0 && i > 15) return null; // Not known on this system
            // Some programs show their open window again instead of a new one.
            if ((windows.FirstOrDefault(w => !known.Contains(w.Id)) ?? (i > 15 && windows.FirstOrDefault() is { } first && first.Id != front ? first : null)) is not { } window) continue;
            await Task.Delay(700, ct); // It still builds up its content.
            Desktop.Activate(window.Id);
            _window = window.Id;
            return Window;
        }
        return null;
    }

    /// <summary>Shows the user what is watched or used, until <see cref="Release"/>.</summary>
    /// <param name="at">Where the mouse goes. The frame is then around the window there, if no other is watched.</param>
    /// <param name="use">Something happens in the front window, so the frame is around that one, if no other is watched.</param>
    public void Highlight((int X, int Y)? at = null, bool use = false)
    {
        var window = Window;
        if (window is null && (use || at is not null))
            window = Desktop.GetWindows().FirstOrDefault(w => at is not { } p || p.X >= w.Bounds.X && p.Y >= w.Bounds.Y && p.X < w.Bounds.X + w.Bounds.Width && p.Y < w.Bounds.Y + w.Bounds.Height);
        var what = window is null ? "screen" : "window";
        (_highlight ??= Desktop.CreateHighlight())?.Show(Display.Bounds, window, IsActive ? $"TauSharp is using this {what}{(_stopKey is null ? "" : "  ·  Ctrl+Alt+Esc stops")}" : $"TauSharp is looking at this {what}", IsActive);
    }

    /// <summary>Turns a part of the display, in the model's positions, into one of the desktop.</summary>
    public Area ToDesktop(Area part)
    {
        var (width, height) = Size;
        var bounds = Seen;
        int left = Math.Clamp(part.X, 0, width - 1), top = Math.Clamp(part.Y, 0, height - 1);
        int right = Math.Clamp(part.X + part.Width, left + 1, width), bottom = Math.Clamp(part.Y + part.Height, top + 1, height);
        int X(int x) => bounds.X + (int)((long)x * bounds.Width / width);
        int Y(int y) => bounds.Y + (int)((long)y * bounds.Height / height);
        return new(X(left), Y(top), X(right) - X(left), Y(bottom) - Y(top));
    }

    public (int X, int Y) ToDesktop(double x, double y)
    {
        var (width, height) = Size;
        if (x < 0 || y < 0 || x > width || y > height) throw new ArgumentException(FormattableString.Invariant($"{x}, {y} is outside of {(View is null ? "the screen" : "the last picture")}, which is {width} x {height}."));
        var bounds = Seen;
        // The middle of the area that the scaled pixel covers.
        return (bounds.X + Math.Min(bounds.Width - 1, (int)((x + 0.5) * bounds.Width / width)), bounds.Y + Math.Min(bounds.Height - 1, (int)((y + 0.5) * bounds.Height / height)));
    }

    /// <summary>A place in a captured area, in the model's positions.</summary>
    public (int X, int Y) FromCapture(Area captured, Place place)
    {
        var (width, height) = Size;
        var bounds = Seen;
        return ((int)((captured.X - bounds.X + place.X * captured.Width) * width / bounds.Width), (int)((captured.Y - bounds.Y + place.Y * captured.Height) * height / bounds.Height));
    }

    /// <summary>A place in a captured area as a pixel of the desktop.</summary>
    public static (int X, int Y) PixelOf(Area captured, Place place) =>
        (captured.X + Math.Clamp((int)(place.X * captured.Width), 0, captured.Width - 1), captured.Y + Math.Clamp((int)(place.Y * captured.Height), 0, captured.Height - 1));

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
        if (_highlight is not null && Desktop.Mouse is { } from)
        {
            var steps = Math.Clamp((int)(Distance(from, (x, y)) / 60), 1, 14);
            for (var i = 1; i < steps; i++)
            {
                var way = 1 - Math.Pow(1 - (double)i / steps, 3); // Slows down at the end
                Desktop.Move((int)(from.X + (x - from.X) * way), (int)(from.Y + (y - from.Y) * way));
                Pause(6, ct);
            }
        }
        Desktop.Move(x, y);
    }

    /// <summary>A pause shorter than the 15 ms or more that every timer of Windows takes, which would make up most of the time of a stroke.</summary>
    static void Pause(double milliseconds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < milliseconds) Thread.Yield();
    }

    static double Distance((int X, int Y) a, (int X, int Y) b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    public async Task ClickAsync(int x, int y, MouseButton button, int count, IReadOnlyList<int> held, CancellationToken ct)
    {
        await MoveAsync(x, y, ct);
        Pause(15, ct); // Many programs only react to a click where they saw the mouse arrive.
        await HoldAsync(held, async () =>
        {
            for (var i = 0; i < count; i++)
            {
                Desktop.Button(button, true);
                try { await Task.Delay(15, CancellationToken.None); } finally { Desktop.Button(button, false); }
                if (i < count - 1) await Task.Delay(60, CancellationToken.None);
            }
        });
    }

    /// <summary>Holds the left button from the first point to the last.</summary>
    /// <param name="careful">Waits at both ends, which programs need to notice that something is dragged and where it is dropped. Not for lines in a drawing.</param>
    /// <param name="stride">The longest way between two movements. Long straight lines need few of them.</param>
    public async Task DragAsync(IReadOnlyList<(int X, int Y)> points, IReadOnlyList<int> held, bool careful, CancellationToken ct, int stride = 25, double pause = 4)
    {
        // Programs see only the last of the movements that arrive while they are busy, so without any pause they would cut off corners.
        await MoveAsync(points[0].X, points[0].Y, ct);
        Pause(careful ? 30 : 15, ct);
        await HoldAsync(held, async () =>
        {
            Desktop.Button(MouseButton.Left, true);
            try
            {
                await Task.Delay(careful ? 60 : 10, ct);
                for (var p = 1; p < points.Count; p++)
                {
                    var (from, to) = (points[p - 1], points[p]);
                    var steps = Math.Max(careful ? 10 : 1, (int)Math.Ceiling(Distance(from, to) / stride));
                    for (var i = 1; i <= steps; i++) { Desktop.Move(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps); Pause(careful ? 8 : pause, ct); }
                }
                await Task.Delay(careful ? 60 : 10, ct);
            }
            finally { Desktop.Button(MouseButton.Left, false); }
        });
    }

    /// <summary>
    /// A soft curve through all points, so that a few of them are enough for the outline of an animal. The same point twice in a row
    /// stays a corner, such as the tip of an ear. A curve that ends where it begins has no corner there.
    /// </summary>
    public static List<(int X, int Y)> Curve(IReadOnlyList<(int X, int Y)> points)
    {
        var curve = new List<(int X, int Y)>();
        // A closed outline with a corner starts at the corner, so that all the rest of it is soft.
        if (points.Count > 3 && points[0] == points[^1] && Enumerable.Range(1, points.Count - 1).FirstOrDefault(i => points[i] == points[i - 1]) is > 0 and var corner)
            points = [.. points.Skip(corner), .. points.Skip(1).Take(corner - 1)];
        var parts = new List<List<(int X, int Y)>> { new() };
        foreach (var point in points)
        {
            if (parts[^1] is [.., var last] && last == point) { if (parts[^1].Count > 1) parts.Add([point]); }
            else parts[^1].Add(point);
        }
        if (parts.Count > 1 && parts[^1].Count == 1) parts.RemoveAt(parts.Count - 1);
        foreach (var part in parts)
        {
            var closed = parts.Count == 1 && part.Count > 3 && part[0] == part[^1];
            if (curve.Count == 0) curve.Add(part[0]);
            for (var i = 1; i < part.Count; i++)
            {
                var (b, c) = (part[i - 1], part[i]);
                // Beyond an open end, the curve goes on straight.
                (double X, double Y) a = i > 1 ? part[i - 2] : closed ? part[^2] : (2 * b.X - c.X, 2 * b.Y - c.Y), d = i < part.Count - 1 ? part[i + 1] : closed ? part[1] : (2 * c.X - b.X, 2 * c.Y - b.Y);
                // The centripetal Catmull-Rom spline: it makes no loops and does not swing out where points are close to each other.
                double t1 = Math.Sqrt(Math.Sqrt(Square(a, b))), t2 = t1 + Math.Sqrt(Math.Sqrt(Square(b, c))), t3 = t2 + Math.Sqrt(Math.Sqrt(Square(c, d)));
                const double spacing = 12;
                var steps = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(Square(b, c)) / spacing));
                for (var s = 1; s <= steps; s++)
                {
                    var t = t1 + (t2 - t1) * s / steps;
                    var (ab, bc, cd) = (Mix(a, b, t / t1), Mix(b, c, (t - t1) / (t2 - t1)), Mix(c, d, (t - t2) / (t3 - t2)));
                    var at = Mix(Mix(ab, bc, t / t2), Mix(bc, cd, (t - t1) / (t3 - t1)), (t - t1) / (t2 - t1));
                    curve.Add(((int)Math.Round(at.X), (int)Math.Round(at.Y)));
                }
            }
        }
        return curve;

        static double Square((double X, double Y) a, (double X, double Y) b) => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);
        static (double X, double Y) Mix((double X, double Y) a, (double X, double Y) b, double part) => (a.X + (b.X - a.X) * part, a.Y + (b.Y - a.Y) * part);
    }

    /// <summary>Colors the inside of a closed outline with the pen that is in use, as somebody does by hand. It covers what was there.</summary>
    public async Task ColorAsync(IReadOnlyList<(int X, int Y)> outline, IReadOnlyList<int> held, CancellationToken ct)
    {
        const int longest = 400;
        // How thick the pen is on the screen depends on its size and on the zoom of the program, so the outline shows it.
        const int margin = 40;
        var screen = Display.Bounds;
        int left = Math.Max(screen.X, outline.Min(p => p.X) - margin), top = Math.Max(screen.Y, outline.Min(p => p.Y) - margin);
        int right = Math.Min(screen.X + screen.Width, outline.Max(p => p.X) + margin), bottom = Math.Min(screen.Y + screen.Height, outline.Max(p => p.Y) + margin);
        var area = new Area(left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));
        var before = Desktop.Capture(area);
        await DragAsync(outline, held, careful: false, ct);
        await Task.Delay(100, ct); // The program draws it.
        var after = Desktop.Capture(area);
        var changed = 0;
        for (var i = 0; i < before.Bgrx.Length; i += 4) if (!before.Bgrx.AsSpan(i, 3).SequenceEqual(after.Bgrx.AsSpan(i, 3))) changed++;
        var length = outline.Zip(outline.Skip(1), (a, b) => Distance(a, b)).Sum();
        // Less when a part of the outline had this color already. Then the lines are closer together than they need to be.
        var spacing = Math.Clamp(changed / Math.Max(1, length) * 0.7, 2, 30);
        foreach (var line in Inside(outline, spacing)) await DragAsync(line, held, careful: false, ct, longest, pause: 3);
    }

    /// <summary>Lines from side to side through the inside of a closed outline, each as long as possible.</summary>
    public static List<List<(int X, int Y)>> Inside(IReadOnlyList<(int X, int Y)> outline, double spacing)
    {
        var lines = new List<List<(int X, int Y)>>();
        var open = new List<(double From, double To, List<(int X, int Y)> Line)>();
        double top = outline.Min(p => p.Y), bottom = outline.Max(p => p.Y);
        for (var row = top + spacing / 2; row < bottom; row += spacing)
        {
            var y = Math.Floor(row) + 0.5; // Never exactly on a point
            // Outlines of models can cross themselves. Everything that they go around is inside.
            var crossings = new List<(double X, int Turn)>();
            for (var i = 0; i < outline.Count; i++)
            {
                var (a, b) = (outline[i], outline[(i + 1) % outline.Count]);
                if (a.Y > y != b.Y > y) crossings.Add((a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y), b.Y > a.Y ? 1 : -1));
            }
            var pieces = new List<(double From, double To)>();
            var turns = 0; double start = 0;
            foreach (var (x, turn) in crossings.OrderBy(c => c.X))
            {
                if (turns == 0) start = x;
                turns += turn;
                if (turns == 0) pieces.Add((start, x));
            }
            var next = new List<(double From, double To, List<(int X, int Y)> Line)>();
            foreach (var piece in pieces)
            {
                static bool Touch(double from, double to, double otherFrom, double otherTo) => from <= otherTo && otherFrom <= to;
                var above = open.Where(o => Touch(o.From, o.To, piece.From, piece.To)).ToList();
                // Where the inside splits or joins, a new line begins. Otherwise it would cross the outside.
                var line = above is [var only] && pieces.Count(p => Touch(p.From, p.To, only.From, only.To)) == 1 ? only.Line : null;
                if (line is null) lines.Add(line = []);
                var (from, to) = (((int)Math.Round(piece.From), (int)y), ((int)Math.Round(piece.To), (int)y));
                if (line.Count > 0 && Math.Abs(line[^1].X - piece.To) < Math.Abs(line[^1].X - piece.From)) (from, to) = (to, from);
                line.AddRange([from, to]);
                next.Add((piece.From, piece.To, line));
            }
            open = next;
        }
        return lines;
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
