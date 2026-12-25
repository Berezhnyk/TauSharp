using System.Buffers.Binary;
using System.IO.Compression;

namespace TauSharp.Tui;

/// <summary>Pixels in RGBA order, 8 bits for each channel.</summary>
public sealed record PixelImage(int Width, int Height, byte[] Rgba);

/// <summary>A small PNG reader for terminals that need pixels instead of image files. Knows all color types, bit depths and interlacing.</summary>
internal static class PngDecoder
{
    private const long MaxPixels = 64L * 1024 * 1024;

    public static PixelImage? Decode(ReadOnlySpan<byte> data)
    {
        try { return DecodeCore(data); }
        catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException or IndexOutOfRangeException) { return null; }
    }

    private static PixelImage? DecodeCore(ReadOnlySpan<byte> data)
    {
        if (data.Length < 33 || !data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])) return null;
        int width = 0, height = 0, depth = 0, colorType = 0, interlace = 0;
        byte[] palette = [], transparency = [];
        using var compressed = new MemoryStream();
        for (var i = 8; i + 12 <= data.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(data[i..]);
            if (length < 0 || i + 12 + (long)length > data.Length) break;
            var type = data.Slice(i + 4, 4);
            var body = data.Slice(i + 8, length);
            if (type.SequenceEqual("IHDR"u8))
            {
                width = BinaryPrimitives.ReadInt32BigEndian(body);
                height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                (depth, colorType, interlace) = (body[8], body[9], body[12]);
            }
            else if (type.SequenceEqual("PLTE"u8)) palette = body.ToArray();
            else if (type.SequenceEqual("tRNS"u8)) transparency = body.ToArray();
            else if (type.SequenceEqual("IDAT"u8)) compressed.Write(body);
            else if (type.SequenceEqual("IEND"u8)) break;
            i += 12 + length;
        }
        var channels = colorType switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels || channels == 0 || depth is not (1 or 2 or 4 or 8 or 16)) return null;

        compressed.Position = 0;
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        var rgba = new byte[width * height * 4];
        var bitsPerPixel = channels * depth;
        var step = Math.Max(1, bitsPerPixel / 8);

        // Interlaced images are seven smaller images. A plain image is one pass over everything.
        ReadOnlySpan<(int X, int Y, int Dx, int Dy)> passes = interlace == 0
            ? [(0, 0, 1, 1)]
            : [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];
        foreach (var pass in passes)
        {
            int passWidth = (width - pass.X + pass.Dx - 1) / pass.Dx, passHeight = (height - pass.Y + pass.Dy - 1) / pass.Dy;
            if (passWidth <= 0 || passHeight <= 0) continue;
            var stride = (passWidth * bitsPerPixel + 7) / 8;
            byte[] row = new byte[stride], previous = new byte[stride];
            for (var y = 0; y < passHeight; y++)
            {
                var filter = zlib.ReadByte();
                if (filter < 0) return new(width, height, rgba); // Cut off: show what is there
                zlib.ReadExactly(row);
                Unfilter(filter, row, previous, step);
                for (var x = 0; x < passWidth; x++)
                    WritePixel(rgba.AsSpan(((pass.Y + y * pass.Dy) * width + pass.X + x * pass.Dx) * 4, 4), row, x, depth, colorType, palette, transparency);
                (row, previous) = (previous, row);
            }
        }
        return new(width, height, rgba);
    }

    private static void Unfilter(int filter, byte[] row, byte[] previous, int step)
    {
        for (var i = 0; i < row.Length; i++)
        {
            int left = i >= step ? row[i - step] : 0, up = previous[i], corner = i >= step ? previous[i - step] : 0;
            row[i] += filter switch
            {
                0 => 0,
                1 => (byte)left,
                2 => (byte)up,
                3 => (byte)((left + up) / 2),
                4 => Paeth(left, up, corner),
                _ => throw new InvalidDataException("Unknown PNG filter"),
            };
        }
    }

    private static byte Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
    }

    private static void WritePixel(Span<byte> target, byte[] row, int x, int depth, int colorType, byte[] palette, byte[] transparency)
    {
        int Sample(int index) => depth switch
        {
            8 => row[index],
            16 => row[index * 2] << 8 | row[index * 2 + 1],
            _ => row[index * depth / 8] >> (8 - depth - index * depth % 8) & (1 << depth) - 1,
        };
        byte Scale(int value) => depth switch { 8 => (byte)value, 16 => (byte)(value >> 8), _ => (byte)(value * 255 / ((1 << depth) - 1)) };
        bool IsTransparent(params ReadOnlySpan<int> samples)
        {
            if (transparency.Length < samples.Length * 2) return false;
            for (var i = 0; i < samples.Length; i++)
                if (samples[i] != (transparency[i * 2] << 8 | transparency[i * 2 + 1])) return false;
            return true;
        }
        switch (colorType)
        {
            case 0 or 4:
                var gray = Sample(colorType == 4 ? x * 2 : x);
                target[0] = target[1] = target[2] = Scale(gray);
                target[3] = colorType == 4 ? Scale(Sample(x * 2 + 1)) : IsTransparent(gray) ? (byte)0 : (byte)255;
                break;
            case 3:
                var index = Sample(x);
                if (index * 3 + 2 < palette.Length) palette.AsSpan(index * 3, 3).CopyTo(target);
                target[3] = index < transparency.Length ? transparency[index] : (byte)255;
                break;
            default:
                var channels = colorType == 6 ? 4 : 3;
                int r = Sample(x * channels), g = Sample(x * channels + 1), b = Sample(x * channels + 2);
                (target[0], target[1], target[2]) = (Scale(r), Scale(g), Scale(b));
                target[3] = colorType == 6 ? Scale(Sample(x * 4 + 3)) : IsTransparent(r, g, b) ? (byte)0 : (byte)255;
                break;
        }
    }
}
