namespace TauSharp.Extensions.ComputerUse.Tests;

/// <summary>Records what happens to it. The screen is blue with a red square of 100 pixels.</summary>
sealed class FakeDesktop(params DisplayInfo[] displays) : IDesktop
{
    public static readonly (int X, int Y) Square = (1500, 300);
    public List<string> Log { get; } = [];
    public Action? Stop;
    public bool Disposed;
    public List<WindowInfo> Windows { get; } = [];
    public string Shown = "";

    public IReadOnlyList<DisplayInfo> GetDisplays() => displays.Length > 0 ? displays : [new(new(0, 0, 2560, 1440), true)];
    public Frame Capture(Area area)
    {
        lock (Log) Log.Add($"capture {area.X},{area.Y} {area.Width}x{area.Height}");
        var pixels = new byte[area.Width * area.Height * 4];
        for (var y = 0; y < area.Height; y++)
            for (var x = 0; x < area.Width; x++)
                pixels[(y * area.Width + x) * 4 + (x + area.X - Square.X is >= 0 and < 100 && y + area.Y - Square.Y is >= 0 and < 100 ? 2 : 0)] = 255;
        return new(area.Width, area.Height, pixels);
    }
    public string? ActiveWindow { get; set; } = "Editor";
    public IReadOnlyList<WindowInfo> GetWindows() => Windows;
    public List<ControlInfo> Controls { get; } = [];
    public IReadOnlyList<ControlInfo> GetControls() => Controls;
    /// <summary>Sliders go from 1 to 100.</summary>
    public double? SetValue(ControlInfo control, double value)
    {
        value = Math.Clamp(value, 1, 100);
        Controls[Controls.IndexOf(control)] = control with { Value = $"{value} pixel" };
        return value;
    }
    public void Maximize(nint window) => Add($"maximize {Windows.First(w => w.Id == window).Title}");
    public bool Activate(nint window) { var w = Windows.First(w => w.Id == window); Windows.Remove(w); Windows.Insert(0, w); Add($"activate {w.Title}"); return true; }
    public void Launch(string what) { Add($"open {what}"); Windows.Insert(0, new(99, what, new(1400, 200, 400, 300))); }
    public (int X, int Y)? Mouse => null;
    public IHighlight? CreateHighlight() => new Marker(this);
    sealed class Marker(FakeDesktop owner) : IHighlight
    {
        public void Show(Area display, WindowInfo? window, string label, bool mouse) => owner.Shown = $"{window?.Title ?? "display"}, {(mouse ? "mouse" : "no mouse")}: {label}";
        public void Hide() => owner.Shown = "";
        public void Dispose() => Hide();
    }
    public void Move(int x, int y) => Add($"move {x},{y}");
    public void Button(MouseButton button, bool down) => Add($"{button} {(down ? "down" : "up")}");
    public void Scroll(int right, int down) => Add($"scroll {right},{down}");
    public IReadOnlyList<int> ResolveKeys(KeyCombination keys) => [.. keys.Modifiers.Select(m => (int)m[0]), .. keys.Key is { } k ? new[] { (int)k[0] } : []];
    public void Key(int code, bool down) => Add($"{(char)code} {(down ? "down" : "up")}");
    public void Type(string text) => Add("type " + text);
    public IDisposable? WatchStopKey(Action stop) { Stop = stop; return new Watch(this); }
    public void Dispose() => Disposed = true;
    void Add(string entry) { lock (Log) Log.Add(entry); }
    sealed class Watch(FakeDesktop owner) : IDisposable { public void Dispose() => owner.Stop = null; }
}

static class Pictures
{
    /// <summary>The box around the red area, as a vision model would state it, from 0 to 1000.</summary>
    public static string FindRed(IReadOnlyList<Message> request)
    {
        var image = request.OfType<UserMessage>().Last().Content.OfType<ImageContent>().Single();
        using var bitmap = SkiaSharp.SKBitmap.Decode(Convert.FromBase64String(image.Data));
        int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1;
        for (var y = 0; y < bitmap.Height; y++)
            for (int x = 0, run = 0; x < bitmap.Width; x++)
            {
                run = bitmap.GetPixel(x, y) is { Red: > 180, Green: < 60, Blue: < 60 } ? run + 1 : 0;
                // Shorter runs are red spots elsewhere on a real desktop, such as icons.
                if (run >= bitmap.Width / 40) (left, top, right, bottom) = (Math.Min(left, x - run + 1), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
            }
        return right < 0 ? """{"found": false}""" : $$"""{"bbox_2d": [{{left * 1000 / bitmap.Width}}, {{top * 1000 / bitmap.Height}}, {{right * 1000 / bitmap.Width}}, {{bottom * 1000 / bitmap.Height}}], "label": "red area"}""";
    }

    public static (int, int) SizeOf(IReadOnlyList<Message> request)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(Convert.FromBase64String(request.OfType<UserMessage>().Last().Content.OfType<ImageContent>().Single().Data));
        return (bitmap.Width, bitmap.Height);
    }

    public static FauxApi ReplyWithRed(this FauxApi api) => api.Reply((request, _) => FauxApi.Message(new TextContent(FindRed(request))));
}
