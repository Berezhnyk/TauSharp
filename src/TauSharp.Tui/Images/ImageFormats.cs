using System.Buffers.Binary;

namespace TauSharp.Tui;

public readonly record struct PixelSize(int Width, int Height);

/// <summary>Reads image sizes from file headers.</summary>
public static class ImageFormats
{
    public static PixelSize? GetSize(string base64, string mimeType)
    {
        // Headers are at the start, except in JPEG, where metadata can come first.
        var isJpeg = mimeType is "image/jpeg" or "image/jpg";
        var length = isJpeg ? base64.Length : Math.Min(base64.Length, 64);
        var bytes = new byte[length / 4 * 3 + 3];
        if (!Convert.TryFromBase64Chars(base64.AsSpan(0, length / 4 * 4), bytes, out var written)) return null;
        return GetSize(bytes.AsSpan(0, written), mimeType);
    }

    public static PixelSize? GetSize(ReadOnlySpan<byte> data, string mimeType)
    {
        var size = mimeType switch
        {
            "image/png" => Png(data),
            "image/jpeg" or "image/jpg" => Jpeg(data),
            "image/gif" => Gif(data),
            "image/webp" => Webp(data),
            _ => null,
        };
        return size is { Width: > 0, Height: > 0 } ? size : null;
    }

    private static PixelSize? Png(ReadOnlySpan<byte> data) =>
        data.Length >= 24 && data[0] == 0x89 && data[1..4].SequenceEqual("PNG"u8)
            ? new(BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..])) : null;

    private static PixelSize? Jpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2 || data[0] != 0xff || data[1] != 0xd8) return null;
        for (var i = 2; i < data.Length - 9;)
        {
            if (data[i] != 0xff) { i++; continue; }
            var marker = data[i + 1];
            if (marker == 0xff) { i++; continue; }
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
                return new(BinaryPrimitives.ReadUInt16BigEndian(data[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]));
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
            if (length < 2) return null;
            i += 2 + length;
        }
        return null;
    }

    private static PixelSize? Gif(ReadOnlySpan<byte> data) =>
        data.Length >= 10 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8))
            ? new(BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..])) : null;

    private static PixelSize? Webp(ReadOnlySpan<byte> data)
    {
        if (data.Length < 30 || !data.StartsWith("RIFF"u8) || !data[8..12].SequenceEqual("WEBP"u8)) return null;
        var chunk = data[12..16];
        if (chunk.SequenceEqual("VP8 "u8))
            return new(BinaryPrimitives.ReadUInt16LittleEndian(data[26..]) & 0x3fff, BinaryPrimitives.ReadUInt16LittleEndian(data[28..]) & 0x3fff);
        if (chunk.SequenceEqual("VP8L"u8))
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[21..]);
            return new((int)(bits & 0x3fff) + 1, (int)(bits >> 14 & 0x3fff) + 1);
        }
        if (chunk.SequenceEqual("VP8X"u8))
            return new((data[24] | data[25] << 8 | data[26] << 16) + 1, (data[27] | data[28] << 8 | data[29] << 16) + 1);
        return null;
    }
}
