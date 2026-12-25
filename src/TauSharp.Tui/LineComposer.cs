using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <summary>Markers that components put into their lines, and the work of combining lines on the screen.</summary>
public static partial class LineComposer
{
    /// <summary>
    /// A focused component writes this where the cursor is. The renderer moves the real cursor there, which input methods need to place
    /// their windows.
    /// </summary>
    public const string CursorMarker = "\x1b_pi:c\a";
    private const string FakeCursorStart = "\x1b_pi:fc\a", FakeCursorEnd = "\x1b_pi:/fc\a";

    /// <summary>Ends every text line, so that no style or link reaches the next one.</summary>
    internal const string Reset = "\x1b[0m\x1b]8;;\a";

    /// <summary>Draws text as a cursor: in reverse video, or plainly when the terminal's own cursor shows there.</summary>
    public static string FakeCursor(string text) => FakeCursorStart + text + FakeCursorEnd;

    // Cutting a line right after the cursor drops the end marker.
    [GeneratedRegex(@"(\x1b_pi:c\x07)\x1b_pi:fc\x07(.*?)(?:\x1b_pi:/fc\x07|$)", RegexOptions.Singleline)]
    private static partial Regex FocusedFakeCursor { get; }

    internal static string ResolveFakeCursors(string line, bool hardwareCursor)
    {
        if (!line.Contains(FakeCursorStart, StringComparison.Ordinal)) return line;
        if (hardwareCursor) line = FocusedFakeCursor.Replace(line, "$1$2");
        return line.Replace(FakeCursorStart, "\x1b[7m").Replace(FakeCursorEnd, "\x1b[27m");
    }

    /// <summary>Marks a line as the start of a prompt. Fullscreen mode jumps between them.</summary>
    public const string PromptStart = "\x1b]133;A\a";

    [GeneratedRegex(@"^(?:\x1b\]133;[ABC](?:\x07|\x1b\\))+")]
    private static partial Regex ZoneMarkers { get; }

    /// <summary>Removes prompt markers. The terminal would take them for its shell's.</summary>
    internal static string StripZoneMarkers(string line) => line.StartsWith("\x1b]133;", StringComparison.Ordinal) ? ZoneMarkers.Replace(line, "") : line;
    internal static bool IsPromptStart(string line) => line.StartsWith("\x1b]133;A\a", StringComparison.Ordinal) || line.StartsWith("\x1b]133;A\x1b\\", StringComparison.Ordinal);

    /// <summary>Makes a text line ready for the terminal, except for the <see cref="Reset"/> at its end.</summary>
    internal static string Prepare(string line, int width)
    {
        if (line.Contains(CursorMarker, StringComparison.Ordinal)) line = line.Replace(CursorMarker, "");
        line = AnsiText.NormalizeOutput(line);
        // A line that wraps would shift everything below it. Components should cut their lines, but one that does not must not break the screen.
        return AnsiText.VisibleWidth(line) > width ? AnsiText.Slice(line, 0, width, strict: true) : line;
    }

    /// <summary>Draws one line over another at a column.</summary>
    internal static string Composite(string line, string overlay, int column, int overlayWidth, int totalWidth)
    {
        if (TerminalImages.IsImageLine(line)) return line;
        var afterStart = column + overlayWidth;
        var below = AnsiText.ExtractSegments(line, column, afterStart, totalWidth - afterStart, strictAfter: true);
        var above = AnsiText.SliceWithWidth(overlay, 0, overlayWidth, strict: true);
        var afterWidth = Math.Max(0, totalWidth - Math.Max(column, below.BeforeWidth) - overlayWidth);
        var result = below.Before + Spaces(column - below.BeforeWidth) + Reset + above.Text + Spaces(overlayWidth - above.Width) + Reset
            + below.After + Spaces(afterWidth - below.AfterWidth);
        return AnsiText.VisibleWidth(result) <= totalWidth ? result : AnsiText.Slice(result, 0, totalWidth, strict: true);
    }

    private static string Spaces(int count) => count > 0 ? new(' ', count) : "";

    /// <summary>
    /// Removes the images that an overlay touches, because terminals draw images above text. They come back when the overlay is gone.
    /// </summary>
    internal static void HideImagesUnder(string[] lines, OverlayBounds overlay, int viewportStart)
    {
        if (overlay.Height == 0) return;
        for (var i = Math.Max(0, viewportStart - TerminalImages.MaxKittyRows); i < lines.Length; i++)
        {
            if (TerminalImages.GetExtent(lines[i]) is not { } extent) continue;
            if (i + extent.FirstRow - viewportStart < overlay.Row + overlay.Height && i + extent.LastRow - viewportStart >= overlay.Row
                && extent.StartColumn < overlay.Column + overlay.Width && extent.EndColumn > overlay.Column)
                lines[i] = TerminalImages.StripImages(lines[i]);
        }
    }
}
