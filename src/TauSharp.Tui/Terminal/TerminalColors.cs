using System.Globalization;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

public enum TerminalColorScheme { Dark, Light }

/// <summary>Colors that the terminal reports for its theme. Colors it did not report are null.</summary>
/// <param name="Palette">Colors 0 to 15, only when the terminal reported all of them.</param>
public sealed record TerminalColors(RgbColor? Foreground, RgbColor? Background, IReadOnlyList<RgbColor>? Palette);

internal static partial class TerminalColorReplies
{
    public const int Foreground = -1, Background = -2;

    [GeneratedRegex(@"^\x1b\](?:(1[01])|4;(\d{1,3}));([^\x07\x1b]*)(?:\x07|\x1b\\)$")]
    private static partial Regex ColorReply { get; }

    [GeneratedRegex(@"^(?:\x1b\[\?997;([12])n)+$")]
    private static partial Regex SchemeReport { get; }

    /// <summary>Reads a reply to OSC 10, 11 or 4. The color is null when it cannot be read.</summary>
    public static (int Target, RgbColor? Color)? Parse(string data)
    {
        if (!data.StartsWith("\x1b]", StringComparison.Ordinal)) return null;
        var match = ColorReply.Match(data);
        if (!match.Success) return null;
        var target = match.Groups[1].Value switch { "10" => Foreground, "11" => Background, _ => int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture) };
        return (target, ParseColor(match.Groups[3].Value.Trim()));
    }

    private static RgbColor? ParseColor(string value)
    {
        string[] channels;
        if (value.StartsWith('#'))
        {
            var length = (value.Length - 1) / 3;
            if (value.Length is not (7 or 13)) return null;
            channels = [value.Substring(1, length), value.Substring(1 + length, length), value.Substring(1 + 2 * length, length)];
        }
        else
        {
            var colon = value.IndexOf(':');
            if (colon >= 0 && value[..colon].ToLowerInvariant() is not ("rgb" or "rgba")) return null;
            channels = value[(colon + 1)..].Split('/');
            if (channels.Length < 3) return null;
        }
        Span<double> parsed = stackalloc double[3];
        for (var i = 0; i < 3; i++)
        {
            if (channels[i].Length is 0 or > 8 || !ulong.TryParse(channels[i], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var channel)) return null;
            parsed[i] = Math.Round(channel * 255.0 / ((1UL << (4 * channels[i].Length)) - 1), MidpointRounding.AwayFromZero);
        }
        return new(parsed[0], parsed[1], parsed[2]);
    }

    public static TerminalColorScheme? ParseScheme(string data)
    {
        if (!data.StartsWith("\x1b[?997;", StringComparison.Ordinal)) return null;
        var match = SchemeReport.Match(data);
        return !match.Success ? null : match.Groups[1].ValueSpan is "2" ? TerminalColorScheme.Light : TerminalColorScheme.Dark;
    }
}
