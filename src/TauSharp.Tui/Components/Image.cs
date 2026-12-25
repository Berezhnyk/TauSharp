namespace TauSharp.Tui;

public sealed record ImageOptions
{
    public int MaxWidthCells { get; init; } = 60;
    public int? MaxHeightCells { get; init; }
    /// <summary>Shown when the terminal cannot show the image.</summary>
    public string? FileName { get; init; }
    /// <summary>A Kitty image id, to replace an image that is already shown.</summary>
    public int? ImageId { get; init; }
}

/// <summary>An image in the terminal's graphics protocol, or its name and size where there is none.</summary>
public sealed class Image(string base64, string mimeType, Func<string, string> fallbackColor, ImageOptions? options = null, PixelSize? size = null) : IComponent
{
    private readonly ImageOptions _options = options ?? new();
    private readonly PixelSize _size = size ?? ImageFormats.GetSize(base64, mimeType) ?? new(800, 600);
    private int? _id = options?.ImageId;
    private IReadOnlyList<string>? _lines;
    private int _width;

    /// <summary>The Kitty image id, once the image was shown that way.</summary>
    public int? ImageId => _id;

    public void Invalidate() => _lines = null;

    public IReadOnlyList<string> Render(int width)
    {
        if (_lines is not null && _width == width) return _lines;
        _width = width;
        var columns = Math.Max(1, Math.Min(width - 2, _options.MaxWidthCells));
        // As high as a square of that width, unless told otherwise.
        var cell = TerminalImages.CellPixels;
        var rows = _options.MaxHeightCells ?? Math.Max(1, (int)Math.Ceiling((double)columns * cell.Width / cell.Height));
        return _lines = TerminalImages.Render(base64, mimeType, _size, columns, rows, ref _id)?.Lines
            ?? [AnsiText.Truncate(fallbackColor(TerminalImages.Fallback(mimeType, _size, _options.FileName)), width)];
    }
}
