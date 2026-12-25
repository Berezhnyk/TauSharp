using System.Globalization;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <summary>An sRGB color. Channels go from 0 to 255 and can be fractional.</summary>
public readonly record struct RgbColor(double R, double G, double B);

public enum TerminalColorMode { Indexed256, TrueColor }
public enum ColorMixSpace { Oklch, Srgb }

/// <summary>A color: an entry of the terminal's palette, an sRGB color or an OKLCH color. All can be converted to sRGB.</summary>
public abstract partial record Color
{
    private Color() { }

    public sealed record Indexed(int Index) : Color;
    public sealed record Rgb(RgbColor Value) : Color;
    /// <param name="Lightness">0 to 1.</param>
    /// <param name="Hue">Degrees.</param>
    public sealed record Oklch(double Lightness, double Chroma, double Hue) : Color;

    public static Color FromIndex(int index) =>
        index is >= 0 and <= 255 ? new Indexed(index) : throw new ArgumentOutOfRangeException(nameof(index), index, "An ANSI color index must be from 0 to 255.");

    public static Color FromRgb(double r, double g, double b)
    {
        foreach (var channel in (ReadOnlySpan<double>)[r, g, b])
            if (channel is not (>= 0 and <= 255)) throw new ArgumentOutOfRangeException(nameof(r), channel, "Color channels must be from 0 to 255.");
        return new Rgb(new(r, g, b));
    }

    public static Color FromOklch(double lightness, double chroma, double hue)
    {
        if (lightness is not (>= 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(lightness), lightness, "Lightness must be from 0 to 1.");
        if (chroma is not (>= 0 and < double.PositiveInfinity)) throw new ArgumentOutOfRangeException(nameof(chroma), chroma, "Chroma must not be negative.");
        if (!double.IsFinite(hue)) throw new ArgumentOutOfRangeException(nameof(hue), hue, "Hue must be finite.");
        return new Oklch(lightness, chroma, NormalizeHue(hue));
    }

    /// <summary>An OKHSL color. Its saturation is relative to what sRGB can show, so equal values look equally colorful for all hues.</summary>
    public static Color FromOkhsl(double hue, double saturation, double lightness)
    {
        if (!double.IsFinite(hue)) throw new ArgumentOutOfRangeException(nameof(hue), hue, "Hue must be finite.");
        if (saturation is not (>= 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(saturation), saturation, "Saturation must be from 0 to 1.");
        if (lightness is not (>= 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(lightness), lightness, "Lightness must be from 0 to 1.");
        return new Rgb(Oklab.FromOkhsl(hue, saturation, lightness));
    }

    internal static double NormalizeHue(double hue) => (hue % 360 + 360) % 360;

    private const string NumberPattern = @"[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d+)?";

    [GeneratedRegex(@"^oklch\(\s*(" + NumberPattern + @")(%)?\s+(" + NumberPattern + @")\s+(" + NumberPattern + @")(?:deg)?\s*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OklchPattern { get; }

    [GeneratedRegex(@"^okhsl\(\s*(" + NumberPattern + @")(?:deg)?\s+(" + NumberPattern + @")(%)?\s+(" + NumberPattern + @")(%)?\s*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OkhslPattern { get; }

    /// <summary>Reads <c>#rgb</c>, <c>#rrggbb</c>, <c>oklch(70% 0.1 200)</c>, <c>okhsl(200 80% 60%)</c> or a palette index.</summary>
    public static Color Parse(string value)
    {
        static double Number(Group group) => double.Parse(group.ValueSpan, CultureInfo.InvariantCulture);
        value = value.Trim();
        if (value.StartsWith('#') && value.Length is 4 or 7 && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0)
        {
            var digits = value.Length == 7 ? value[1..] : string.Concat(value.Skip(1).Select(digit => $"{digit}{digit}"));
            return FromRgb(Convert.ToInt32(digits[..2], 16), Convert.ToInt32(digits[2..4], 16), Convert.ToInt32(digits[4..], 16));
        }
        if (OklchPattern.Match(value) is { Success: true } oklch)
            return FromOklch(Number(oklch.Groups[1]) / (oklch.Groups[2].Success ? 100 : 1), Number(oklch.Groups[3]), Number(oklch.Groups[4]));
        if (OkhslPattern.Match(value) is { Success: true } okhsl)
            return FromOkhsl(Number(okhsl.Groups[1]), Number(okhsl.Groups[2]) / (okhsl.Groups[3].Success ? 100 : 1), Number(okhsl.Groups[4]) / (okhsl.Groups[5].Success ? 100 : 1));
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)) return FromIndex(index);
        throw new FormatException($"Invalid color value: {value}");
    }

    private static readonly int[] CubeValues = [0, 95, 135, 175, 215, 255];

    public RgbColor ToRgb() => this switch
    {
        Rgb rgb => rgb.Value,
        Oklch oklch => OklchToRgb(oklch),
        Indexed { Index: < 16 } indexed => BasicColor(indexed.Index),
        Indexed { Index: < 232 } indexed => new(CubeValues[(indexed.Index - 16) / 36], CubeValues[(indexed.Index - 16) % 36 / 6], CubeValues[(indexed.Index - 16) % 6]),
        Indexed indexed => new(8 + (indexed.Index - 232) * 10, 8 + (indexed.Index - 232) * 10, 8 + (indexed.Index - 232) * 10),
        _ => default,
    };

    private static RgbColor BasicColor(int index)
    {
        if (index == 7) return new(192, 192, 192);
        if (index == 8) return new(128, 128, 128);
        var on = index > 8 ? 255 : 128;
        return new((index & 1) != 0 ? on : 0, (index & 2) != 0 ? on : 0, (index & 4) != 0 ? on : 0);
    }

    private static RgbColor OklchToRgb(Oklch color)
    {
        var (sin, cos) = Math.SinCos(color.Hue * Math.PI / 180);
        Oklab.Vector At(double chroma) => Oklab.ToLinearSrgb(new(color.Lightness, chroma * cos, chroma * sin));
        static bool Fits(Oklab.Vector c) => Math.Min(c.X, Math.Min(c.Y, c.Z)) >= -1e-7 && c.Max <= 1 + 1e-7;

        var linear = At(color.Chroma);
        if (Fits(linear)) return Oklab.ToRgb(linear);
        // Lower the chroma until the color fits. Without chroma it always does.
        linear = At(0);
        double low = 0, high = color.Chroma;
        for (var i = 0; i < 20; i++)
        {
            var chroma = (low + high) / 2;
            var candidate = At(chroma);
            if (Fits(candidate)) { low = chroma; linear = candidate; }
            else high = chroma;
        }
        return Oklab.ToRgb(linear);
    }

    public Oklch ToOklch()
    {
        if (this is Oklch oklch) return oklch;
        var (l, a, b) = Oklab.FromRgb(ToRgb());
        return new(l, double.Hypot(a, b), NormalizeHue(Math.Atan2(b, a) * 180 / Math.PI));
    }

    public (double Hue, double Saturation, double Lightness) ToOkhsl() => Oklab.ToOkhsl(ToRgb());

    public string ToHex()
    {
        var (r, g, b) = ToRgb();
        return $"#{Channel(r):x2}{Channel(g):x2}{Channel(b):x2}";
    }

    private static int Channel(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);

    /// <summary>Mixes two colors. An amount of 0 is the first color and 1 the second.</summary>
    public static Color Mix(Color first, Color second, double amount, ColorMixSpace space = ColorMixSpace.Oklch)
    {
        if (amount is not (>= 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(amount), amount, "The amount must be from 0 to 1.");
        if (space == ColorMixSpace.Srgb)
        {
            RgbColor from = first.ToRgb(), to = second.ToRgb();
            return FromRgb(double.Lerp(from.R, to.R, amount), double.Lerp(from.G, to.G, amount), double.Lerp(from.B, to.B, amount));
        }
        Oklch a = first.ToOklch(), b = second.ToOklch();
        // Grays have no hue of their own.
        var firstHue = a.Chroma < 1e-7 ? b.Hue : a.Hue;
        var secondHue = b.Chroma < 1e-7 ? firstHue : b.Hue;
        var delta = (secondHue - firstHue + 540) % 360 - 180;
        return FromOklch(a.Lightness + (b.Lightness - a.Lightness) * amount, a.Chroma + (b.Chroma - a.Chroma) * amount, firstHue + delta * amount);
    }

    private static int ToIndex(RgbColor color)
    {
        static int Closest(double target)
        {
            var best = 0;
            for (var i = 1; i < CubeValues.Length; i++)
                if (Math.Abs(target - CubeValues[i]) < Math.Abs(target - CubeValues[best])) best = i;
            return best;
        }
        double Distance(double r, double g, double b) =>
            (color.R - r) * (color.R - r) * 0.299 + (color.G - g) * (color.G - g) * 0.587 + (color.B - b) * (color.B - b) * 0.114;

        int red = Closest(color.R), green = Closest(color.G), blue = Closest(color.B);
        var spread = Math.Max(color.R, Math.Max(color.G, color.B)) - Math.Min(color.R, Math.Min(color.G, color.B));
        var luma = Channel(0.299 * color.R + 0.587 * color.G + 0.114 * color.B);
        var step = Math.Clamp((int)Math.Ceiling((luma - 8) / 10.0 - 0.5), 0, 23);
        var gray = 8 + step * 10;
        if (spread < 10 && Distance(gray, gray, gray) < Distance(CubeValues[red], CubeValues[green], CubeValues[blue])) return 232 + step;
        return 16 + 36 * red + 6 * green + blue;
    }

    private string ToAnsi(TerminalColorMode mode, int code)
    {
        if (this is Indexed indexed) return $"\x1b[{code};5;{indexed.Index}m";
        var rgb = ToRgb();
        return mode == TerminalColorMode.TrueColor
            ? $"\x1b[{code};2;{Channel(rgb.R)};{Channel(rgb.G)};{Channel(rgb.B)}m"
            : $"\x1b[{code};5;{ToIndex(rgb)}m";
    }

    /// <summary>The escape sequence that sets this as text color.</summary>
    public string ToForeground(TerminalColorMode mode) => ToAnsi(mode, 38);
    /// <summary>The escape sequence that sets this as background color.</summary>
    public string ToBackground(TerminalColorMode mode) => ToAnsi(mode, 48);
}

/// <summary>Colors and attributes for a piece of text.</summary>
public sealed record TextStyle
{
    public Color? Foreground { get; init; }
    public Color? Background { get; init; }
    public bool Bold { get; init; }
    public bool Dim { get; init; }
    public bool Italic { get; init; }
    public bool Underline { get; init; }
    public bool Inverse { get; init; }
    public bool Strikethrough { get; init; }

    public string Apply(string text, TerminalColorMode mode) => Apply(text, Foreground?.ToForeground(mode), Background?.ToBackground(mode));

    /// <summary>Applies the attributes with precomputed color sequences, such as those of a theme.</summary>
    public string Apply(string text, string? foregroundSequence, string? backgroundSequence)
    {
        string prefix = "", suffix = "";
        void Add(string? open, string close)
        {
            if (string.IsNullOrEmpty(open)) return;
            prefix += open;
            suffix = close + suffix;
        }
        Add(foregroundSequence, "\x1b[39m");
        Add(backgroundSequence, "\x1b[49m");
        Add((Bold ? "\x1b[1m" : "") + (Dim ? "\x1b[2m" : ""), "\x1b[22m");
        Add(Italic ? "\x1b[3m" : null, "\x1b[23m");
        Add(Underline ? "\x1b[4m" : null, "\x1b[24m");
        Add(Inverse ? "\x1b[7m" : null, "\x1b[27m");
        Add(Strikethrough ? "\x1b[9m" : null, "\x1b[29m");
        return prefix + text + suffix;
    }
}
