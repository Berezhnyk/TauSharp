using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

public readonly record struct CellSize(int Columns, int Rows);

/// <summary>An image ready to be written.</summary>
/// <param name="Lines">One line for each row the image covers.</param>
internal sealed record RenderedImage(IReadOnlyList<string> Lines, CellSize Size);

/// <summary>Writes images in the terminal's protocol, and reads such lines again to place, crop and hide them.</summary>
public static partial class TerminalImages
{
    internal const string KittyPrefix = "\x1b_G";
    private const string ITerm2Prefix = "\x1b]1337;File=";
    private const string SixelPrefix = "\x1bP0;1;0q";

    /// <summary>Size of a character cell in pixels. Updated when the terminal reports it.</summary>
    public static PixelSize CellPixels { get; set; } = new(9, 18);

    /// <summary>
    /// Converts an image (base64 and media type) to a base64 PNG, or returns null. Kitty and Sixel terminals need it for other formats.
    /// Runs while rendering, so results are cached.
    /// </summary>
    public static Func<string, string, string?>? Transcoder
    {
        get;
        set
        {
            field = value;
            s_png.Clear();
        }
    }

    private static readonly LinkedList<(string Source, string? Png)> s_png = [];

    internal static string? ToPng(string base64, string mimeType)
    {
        if (mimeType == "image/png") return base64;
        if (Transcoder is null) return null;
        lock (s_png)
        {
            for (var node = s_png.First; node is not null; node = node.Next)
            {
                if (!ReferenceEquals(node.Value.Source, base64) && node.Value.Source != base64) continue;
                s_png.Remove(node);
                s_png.AddLast(node);
                return node.Value.Png;
            }
            var png = Transcoder(base64, mimeType);
            s_png.AddLast((base64, png));
            if (s_png.Count > 32) s_png.RemoveFirst();
            return png;
        }
    }

    public static bool IsImageLine(string line) => line.Contains('\x1b')
        && (line.Contains(KittyPrefix, StringComparison.Ordinal) || line.Contains(ITerm2Prefix, StringComparison.Ordinal) || line.Contains(SixelPrefix, StringComparison.Ordinal));

    /// <summary>A random id. Different parts of the program can allocate ids without knowing of each other.</summary>
    public static int AllocateId() => Random.Shared.Next(1, int.MaxValue); // Konsole reads ids as signed 32-bit numbers

    public static string EncodeKitty(string base64Png, CellSize? size = null, int? id = null, bool moveCursor = true)
    {
        const int chunkSize = 4096;
        var parameters = "a=T,f=100,q=2" + (moveCursor ? "" : ",C=1")
            + (size is { } cells ? $",c={cells.Columns},r={cells.Rows}" : "") + (id is { } value ? $",i={value}" : "");
        if (base64Png.Length <= chunkSize) return $"{KittyPrefix}{parameters};{base64Png}\x1b\\";
        var result = new StringBuilder(base64Png.Length + base64Png.Length / chunkSize * 10 + 100);
        for (var i = 0; i < base64Png.Length; i += chunkSize)
        {
            var isLast = i + chunkSize >= base64Png.Length;
            result.Append(KittyPrefix);
            if (i == 0) result.Append(parameters).Append(',');
            result.Append(isLast ? "m=0;" : "m=1;").Append(base64Png, i, Math.Min(chunkSize, base64Png.Length - i)).Append("\x1b\\");
        }
        return result.ToString();
    }

    /// <summary>Deletes a Kitty image and its data.</summary>
    public static string DeleteKitty(int id) => $"{KittyPrefix}a=d,d=I,i={id},q=2\x1b\\";
    /// <summary>Deletes all visible Kitty images and their data.</summary>
    public static string DeleteAllKitty() => $"{KittyPrefix}a=d,d=A,q=2\x1b\\";
    /// <summary>Removes all Kitty images from the screen and keeps their data for the next placement.</summary>
    internal static string DeleteAllKittyPlacements() => $"{KittyPrefix}a=d,d=a,q=2\x1b\\";

    /// <param name="width">Cells, or a value such as <c>80%</c>, <c>200px</c> or <c>auto</c>.</param>
    public static string EncodeITerm2(string base64, string? width = null, string? height = null, string? name = null, bool preserveAspectRatio = true, bool inline = true)
    {
        var padding = base64.EndsWith("==", StringComparison.Ordinal) ? 2 : base64.EndsWith('=') ? 1 : 0;
        return $"{ITerm2Prefix}inline={(inline ? 1 : 0)};size={base64.Length / 4 * 3 - padding}"
            + (width is null ? "" : $";width={width}") + (height is null ? "" : $";height={height}")
            + (name is null ? "" : $";name={Convert.ToBase64String(Encoding.UTF8.GetBytes(name))}")
            + (preserveAspectRatio ? "" : ";preserveAspectRatio=0") + $":{base64}\a";
    }

    /// <summary>Cells an image covers when it is scaled to fit.</summary>
    /// <param name="closestShape">Prefers one cell less when that distorts the image less. For protocols that stretch the image to whole cells.</param>
    public static CellSize FitCells(PixelSize image, int maxColumns, int? maxRows = null, bool closestShape = false)
    {
        var cell = CellPixels;
        maxColumns = Math.Max(1, maxColumns);
        double width = Math.Max(1, image.Width), height = Math.Max(1, image.Height);
        var widthScale = maxColumns * cell.Width / width;
        var heightScale = maxRows is { } limit ? Math.Max(1, limit) * cell.Height / height : widthScale;
        var scale = Math.Min(widthScale, heightScale);
        var columns = Math.Clamp((int)Math.Ceiling(width * scale / cell.Width), 1, maxColumns);
        var rows = Math.Max(1, (int)Math.Ceiling(height * scale / cell.Height));
        if (maxRows is { } max) rows = Math.Min(Math.Max(1, max), rows);
        if (!closestShape) return new(columns, rows);
        if (widthScale <= heightScale) rows = LessDistorted(rows, columns * cell.Width * height / (width * cell.Height));
        else columns = LessDistorted(columns, rows * cell.Height * width / (height * cell.Width));
        return new(columns, rows);

        static int LessDistorted(int upper, double ideal) =>
            upper > 1 && Math.Max((upper - 1) / ideal, ideal / (upper - 1)) < Math.Max(upper / ideal, ideal / upper) ? upper - 1 : upper;
    }

    /// <summary>Renders an image as lines, or returns null when the terminal cannot show it.</summary>
    internal static RenderedImage? Render(string base64, string mimeType, PixelSize pixels, int maxColumns, int? maxRows, ref int? id)
    {
        var protocol = TerminalCapabilities.Current.Images;
        string? png = null;
        if (protocol is ImageProtocol.Kitty or ImageProtocol.Sixel)
        {
            png = ToPng(base64, mimeType);
            if (png is null) return null;
            // A conversion may have applied a rotation, so the PNG's own size counts.
            if (mimeType != "image/png") pixels = ImageFormats.GetSize(png, "image/png") ?? pixels;
        }
        switch (protocol)
        {
            case ImageProtocol.Kitty:
            {
                var size = FitCells(pixels, maxColumns, maxRows, closestShape: true);
                RegisterKitty(new(id ??= AllocateId(), size, pixels));
                var lines = new string[size.Rows];
                Array.Fill(lines, "");
                lines[0] = EncodeKitty(png!, size, id, moveCursor: false);
                return new(lines, size);
            }
            case ImageProtocol.ITerm2:
            {
                // The image ends at its last line: the rows above are cleared first, then the cursor moves up and draws.
                var size = FitCells(pixels, maxColumns, maxRows);
                var lines = new string[size.Rows];
                Array.Fill(lines, "");
                lines[^1] = (size.Rows > 1 ? $"\x1b[{size.Rows - 1}A" : "") + EncodeITerm2(base64, size.Columns.ToString(CultureInfo.InvariantCulture), "auto");
                return new(lines, size);
            }
            case ImageProtocol.Sixel:
            {
                var size = FitCells(pixels, maxColumns, maxRows);
                var bytes = new byte[png!.Length / 4 * 3 + 3];
                if (!Convert.TryFromBase64String(png, bytes, out var written) || PngDecoder.Decode(bytes.AsSpan(0, written)) is not { } image) return null;
                // Whole bands of six pixels inside the rows, so that the terminal never scrolls for the last band.
                var scale = Math.Min((double)size.Columns * CellPixels.Width / pixels.Width, (double)size.Rows * CellPixels.Height / pixels.Height);
                int width = Math.Max(1, (int)(pixels.Width * scale)), height = Math.Max(1, (int)(pixels.Height * scale));
                height = Math.Max(1, Math.Min(height, size.Rows * CellPixels.Height / 6 * 6));
                var lines = new string[size.Rows];
                Array.Fill(lines, "");
                // Terminals differ in where the cursor ends, so it is saved and restored.
                lines[^1] = "\x1b7" + (size.Rows > 1 ? $"\x1b[{size.Rows - 1}A" : "") + SixelEncoder.Encode(image, width, height) + "\x1b8";
                s_sixelColumns[SixelKey(lines[^1])] = size.Columns;
                return new(lines, size);
            }
            default:
                return null;
        }
    }

    // ---- Reading image lines ----

    internal sealed record KittyImage(int Id, CellSize Cells, PixelSize Pixels) { public int Generation { get; init; } }

    private static readonly Dictionary<int, KittyImage> s_kitty = [];
    private static int s_generation;

    /// <summary>Rows of the tallest image so far. No image line further above a row can reach into it.</summary>
    internal static int MaxKittyRows { get; private set; }

    internal static void RegisterKitty(KittyImage image)
    {
        lock (s_kitty)
        {
            MaxKittyRows = Math.Max(MaxKittyRows, image.Cells.Rows);
            if (s_kitty.Count > 1000) s_kitty.Remove(s_kitty.MinBy(entry => entry.Value.Generation).Key);
            s_kitty[image.Id] = image with { Generation = ++s_generation };
        }
    }

    /// <summary>The control data of the first Kitty command in a line, such as <c>a=T,c=10,r=5,i=7</c>.</summary>
    internal static string? KittyControls(string line)
    {
        var start = line.IndexOf(KittyPrefix, StringComparison.Ordinal);
        if (start < 0) return null;
        start += KittyPrefix.Length;
        var end = line.IndexOf(';', start);
        return end < 0 ? null : line[start..end];
    }

    internal static int? Control(string controls, char key)
    {
        foreach (var part in controls.AsSpan().Split(','))
        {
            var pair = controls.AsSpan(part);
            if (pair.Length > 2 && pair[0] == key && pair[1] == '=' && int.TryParse(pair[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0)
                return value;
        }
        return null;
    }

    private static KittyImage? Registered(string controls)
    {
        if (Control(controls, 'i') is not { } id) return null;
        lock (s_kitty) return s_kitty.GetValueOrDefault(id);
    }

    internal static KittyImage? GetKittyImage(string line) => KittyControls(line) is { } controls ? Registered(controls) : null;

    internal static int? KittyRows(string line) => KittyControls(line) is { } controls ? Control(controls, 'r') ?? Registered(controls)?.Cells.Rows : null;

    /// <summary>Cells that an image line draws over. Rows are relative to the line, the end column is exclusive.</summary>
    internal readonly record struct Extent(int FirstRow, int LastRow, int StartColumn, int EndColumn);

    // The width of a Sixel image is in pixels of the cell size at that time, so it is remembered instead of computed.
    private static readonly Dictionary<int, int> s_sixelColumns = [];
    private static int SixelKey(string line) => string.GetHashCode(line.AsSpan(0, Math.Min(line.Length, 256)), StringComparison.Ordinal) ^ line.Length;

    [GeneratedRegex(@"[;=]width=(\d+)[;:]")]
    private static partial Regex ITerm2Width { get; }

    internal static Extent? GetExtent(string line)
    {
        const int unknown = int.MaxValue / 2;
        if (!IsImageLine(line)) return null;
        var kitty = line.IndexOf(KittyPrefix, StringComparison.Ordinal);
        if (kitty >= 0)
        {
            var controls = KittyControls(line) ?? "";
            var start = AnsiText.VisibleWidth(line[..kitty]);
            return new(0, (KittyRows(line) ?? 1) - 1, start, start + (Control(controls, 'c') ?? Registered(controls)?.Cells.Columns ?? unknown));
        }
        var other = line.IndexOf(ITerm2Prefix, StringComparison.Ordinal);
        int? columns = null;
        if (other >= 0)
        {
            var header = line.AsSpan(other, Math.Min(line.Length - other, 512)).ToString();
            if (ITerm2Width.Match(header) is { Success: true } width) columns = int.Parse(width.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
        }
        else
        {
            other = line.IndexOf(SixelPrefix, StringComparison.Ordinal);
            columns = s_sixelColumns.TryGetValue(SixelKey(line), out var known) ? known : null;
        }
        var before = line[..other];
        var up = CursorUpAtEnd.Match(before);
        if (up.Success) before = before[..up.Index];
        var column = AnsiText.VisibleWidth(before.Replace("\x1b7", ""));
        return new(up.Success ? -int.Parse(up.Groups[1].ValueSpan, CultureInfo.InvariantCulture) : 0, 0, column, column + (columns ?? unknown));
    }

    [GeneratedRegex(@"\x1b\[(\d+)A$")]
    private static partial Regex CursorUpAtEnd { get; }

    [GeneratedRegex(@"\x1b_G[^\x1b]*\x1b\\|(?:\x1b\[\d+A)?\x1b\]1337;File=[^\x07]*\x07|\x1b7(?:\x1b\[\d+A)?\x1bP0;1;0q[^\x1b]*\x1b\\\x1b8")]
    private static partial Regex ImageSequences { get; }

    /// <summary>Removes images from a line and keeps its text.</summary>
    internal static string StripImages(string line) => ImageSequences.Replace(line, "");

    /// <summary>A command that shows an uploaded image again without sending its data.</summary>
    internal sealed record KittyPlacement(KittyImage Image, int TransmissionLength, int Rows, string Sequence, string ReplacementLine);

    private const string PlacementKeys = "ipxywhXYcrCUzPQHV";

    internal static KittyPlacement? GetKittyPlacement(string line)
    {
        if (KittyControls(line) is not { } controls || Registered(controls) is not { } image) return null;
        var start = line.IndexOf(KittyPrefix, StringComparison.Ordinal);
        var end = start;
        while (true) // Skip all chunks of the upload
        {
            var chunkControls = KittyControls(line[end..Math.Min(line.Length, end + 256)]);
            var terminator = line.IndexOf("\x1b\\", end, StringComparison.Ordinal);
            if (chunkControls is null || terminator < 0) return null;
            end = terminator + 2;
            if (Control(chunkControls, 'm') is null) break;
            if (string.CompareOrdinal(line, end, KittyPrefix, 0, KittyPrefix.Length) != 0) return null;
        }
        var kept = string.Join(',', controls.Split(',').Where(control => control.Length > 1 && control[1] == '=' && PlacementKeys.Contains(control[0])));
        var sequence = $"{KittyPrefix}a=p,q=2,{kept}\x1b\\";
        return new(image, end - start, Control(controls, 'r') ?? image.Cells.Rows, sequence, line[..start] + sequence + line[end..]);
    }

    /// <summary>Shows only some rows of a Kitty image, for one that is partly scrolled out of view.</summary>
    internal static string CropKitty(string line, int hiddenRows, int visibleRows)
    {
        if (KittyControls(line) is not { } controls || Registered(controls) is not { } image) return line;
        var total = image.Cells.Rows;
        if (hiddenRows < 0 || hiddenRows >= total || visibleRows <= 0) return line;
        var rows = Math.Min(visibleRows, total - hiddenRows);
        if (hiddenRows == 0 && rows == total) return line;
        var sourceY = (int)((long)image.Pixels.Height * hiddenRows / total);
        var sourceEnd = (int)Math.Ceiling((double)image.Pixels.Height * (hiddenRows + rows) / total);
        var sourceHeight = Math.Max(1, Math.Min(image.Pixels.Height, sourceEnd) - sourceY);
        var start = line.IndexOf(KittyPrefix, StringComparison.Ordinal) + KittyPrefix.Length;
        var kept = controls.Split(',').Where(control => !(control.Length > 1 && control[1] == '=' && control[0] is ('y' or 'h' or 'r')));
        return $"{line[..start]}{string.Join(',', kept)},y={sourceY},h={sourceHeight},r={rows}{line[(start + controls.Length)..]}";
    }

    /// <summary>The text shown when an image cannot be. A full path is shortened and linked to the file.</summary>
    public static string Fallback(string mimeType, PixelSize? pixels = null, string? fileName = null)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(fileName))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var display = home.Length > 0 && fileName.StartsWith(home, StringComparison.Ordinal) && (fileName.Length == home.Length || fileName[home.Length] is '/' or '\\')
                ? "~" + fileName[home.Length..] : fileName;
            parts.Add(TerminalCapabilities.Current.Hyperlinks && Path.IsPathFullyQualified(fileName)
                ? TerminalCapabilities.Hyperlink(display, new Uri(fileName).AbsoluteUri) : display);
        }
        parts.Add($"[{mimeType}]");
        if (pixels is { } size) parts.Add($"{size.Width}x{size.Height}");
        return $"[Image: {string.Join(' ', parts)}]";
    }
}
