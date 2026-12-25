using System.Buffers.Binary;
using System.IO.Compression;

namespace TauSharp.Extensions.ComputerUse;

/// <summary>A picture in memory: 4 bytes per pixel in the order blue, green, red, unused, without gaps between rows.</summary>
public sealed record Frame(int Width, int Height, byte[] Bgrx)
{
    public Frame Crop(Area part)
    {
        if (part.X < 0 || part.Y < 0 || part.X + part.Width > Width || part.Y + part.Height > Height) throw new ArgumentOutOfRangeException(nameof(part));
        var result = new byte[part.Width * part.Height * 4];
        for (var y = 0; y < part.Height; y++) Bgrx.AsSpan(((part.Y + y) * Width + part.X) * 4, part.Width * 4).CopyTo(result.AsSpan(y * part.Width * 4));
        return new(part.Width, part.Height, result);
    }

    /// <summary>Scales down by averaging, which keeps small text readable. A larger size enlarges by repeating pixels.</summary>
    public Frame Resize(int width, int height)
    {
        if (width == Width && height == Height) return this;
        var columns = Spans(Width, width);
        var rows = Spans(Height, height);
        var result = new byte[width * height * 4];
        Parallel.For(0, height, y =>
        {
            var (y0, y1) = rows[y];
            for (var x = 0; x < width; x++)
            {
                var (x0, x1) = columns[x];
                double b = 0, g = 0, r = 0, total = 0;
                for (var sy = (int)y0; sy < y1; sy++)
                {
                    var wy = Math.Min(sy + 1, y1) - Math.Max(sy, y0);
                    for (var sx = (int)x0; sx < x1; sx++)
                    {
                        var w = wy * (Math.Min(sx + 1, x1) - Math.Max(sx, x0));
                        var i = (sy * Width + sx) * 4;
                        b += w * Bgrx[i]; g += w * Bgrx[i + 1]; r += w * Bgrx[i + 2]; total += w;
                    }
                }
                var o = (y * width + x) * 4;
                result[o] = (byte)(b / total + 0.5); result[o + 1] = (byte)(g / total + 0.5); result[o + 2] = (byte)(r / total + 0.5);
            }
        });
        return new(width, height, result);

        // The part of the source that each target pixel covers.
        static (double, double)[] Spans(int from, int to) => [.. Enumerable.Range(0, to).Select(i => ((double)i * from / to, Math.Min(from, (double)(i + 1) * from / to)))];
    }

    public byte[] ToPng()
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), Height);
        header[8] = 8; header[9] = 2; // 8 bits, RGB
        Chunk("IHDR"u8, header);
        using var data = new MemoryStream();
        using (var zlib = new ZLibStream(data, CompressionLevel.Optimal, true))
        {
            var row = new byte[1 + Width * 3];
            var filtered = new byte[row.Length];
            var previous = new byte[row.Length];
            filtered[0] = 2; // "Up": each row stores its difference from the one above, which suits screenshots.
            for (var y = 0; y < Height; y++)
            {
                for (int x = 0, i = y * Width * 4, o = 1; x < Width; x++, i += 4) { row[o++] = Bgrx[i + 2]; row[o++] = Bgrx[i + 1]; row[o++] = Bgrx[i]; }
                for (var o = 1; o < row.Length; o++) filtered[o] = (byte)(row[o] - previous[o]);
                zlib.Write(filtered);
                (row, previous) = (previous, row);
            }
        }
        Chunk("IDAT"u8, data.ToArray());
        Chunk("IEND"u8, []);
        return output.ToArray();

        void Chunk(ReadOnlySpan<byte> type, byte[] body)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, body.Length);
            output.Write(number); output.Write(type); output.Write(body);
            BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(uint.MaxValue, type), body));
            output.Write(number);
        }
    }

    static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(n => { var c = (uint)n; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320 ^ (c >> 1) : c >> 1; return c; })];
    static uint Crc(uint crc, ReadOnlySpan<byte> data) { foreach (var b in data) crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8); return crc; }
}
