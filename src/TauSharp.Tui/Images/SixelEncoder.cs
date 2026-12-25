using System.Text;

namespace TauSharp.Tui;

/// <summary>Writes pixels as Sixel graphics, which Windows Terminal, xterm, foot, mlterm and others show.</summary>
public static class SixelEncoder
{
    private const int MaxColors = 256;

    /// <summary>Scales an image and encodes it. Transparent pixels stay as they are on the screen.</summary>
    public static string Encode(PixelImage image, int width, int height)
    {
        var scaled = Scale(image, width, height);
        var (indexes, palette) = Quantize(scaled);
        // P2 = 1 leaves pixels that are not drawn unchanged. The raster attributes give the exact size.
        var output = new StringBuilder($"\x1bP0;1;0q\"1;1;{width};{height}");
        for (var i = 0; i < palette.Count; i++)
        {
            var (r, g, b) = palette[i];
            output.Append($"#{i};2;{(r * 100 + 127) / 255};{(g * 100 + 127) / 255};{(b * 100 + 127) / 255}");
        }

        var columns = new byte[palette.Count][];
        for (var top = 0; top < height; top += 6)
        {
            var used = new List<int>();
            for (var y = top; y < Math.Min(top + 6, height); y++)
            {
                for (var x = 0; x < width; x++)
                {
                    int color = indexes[y * width + x];
                    if (color < 0) continue;
                    if (!used.Contains(color))
                    {
                        used.Add(color);
                        (columns[color] ??= new byte[width]).AsSpan().Clear();
                    }
                    columns[color][x] |= (byte)(1 << (y - top));
                }
            }
            for (var i = 0; i < used.Count; i++)
            {
                if (i > 0) output.Append('$');
                output.Append('#').Append(used[i]);
                AppendRuns(output, columns[used[i]]);
            }
            if (top + 6 < height) output.Append('-');
        }
        return output.Append("\x1b\\").ToString();
    }

    private static void AppendRuns(StringBuilder output, ReadOnlySpan<byte> bits)
    {
        bits = bits.TrimEnd((byte)0);
        while (!bits.IsEmpty)
        {
            var run = bits.IndexOfAnyExcept(bits[0]);
            if (run < 0) run = bits.Length;
            var character = (char)(bits[0] + 63);
            if (run > 3) output.Append('!').Append(run).Append(character);
            else output.Append(character, run);
            bits = bits[run..];
        }
    }

    /// <summary>Averages the source pixels of each target pixel, weighted by their opacity.</summary>
    private static byte[] Scale(PixelImage image, int width, int height)
    {
        if (image.Width == width && image.Height == height) return image.Rgba;
        var result = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            int y0 = (int)((long)y * image.Height / height), y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * image.Height / height));
            for (var x = 0; x < width; x++)
            {
                int x0 = (int)((long)x * image.Width / width), x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * image.Width / width));
                long r = 0, g = 0, b = 0, a = 0;
                for (var sy = y0; sy < y1; sy++)
                {
                    var row = image.Rgba.AsSpan((sy * image.Width + x0) * 4, (x1 - x0) * 4);
                    for (var i = 0; i < row.Length; i += 4)
                    {
                        int alpha = row[i + 3];
                        r += row[i] * alpha; g += row[i + 1] * alpha; b += row[i + 2] * alpha; a += alpha;
                    }
                }
                if (a == 0) continue;
                var target = result.AsSpan((y * width + x) * 4, 4);
                target[0] = (byte)(r / a); target[1] = (byte)(g / a); target[2] = (byte)(b / a);
                target[3] = (byte)(a / ((y1 - y0) * (x1 - x0)));
            }
        }
        return result;
    }

    /// <summary>Reduces colors by median cut over a 15-bit histogram. Transparent pixels get index -1.</summary>
    private static (short[] Indexes, List<(int R, int G, int B)> Palette) Quantize(byte[] rgba)
    {
        var histogram = new (long R, long G, long B, int Count)[1 << 15];
        static int Bucket(ReadOnlySpan<byte> pixel) => pixel[0] >> 3 << 10 | pixel[1] >> 3 << 5 | pixel[2] >> 3;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i + 3] < 128) continue;
            ref var entry = ref histogram[Bucket(rgba.AsSpan(i, 3))];
            entry.R += rgba[i]; entry.G += rgba[i + 1]; entry.B += rgba[i + 2]; entry.Count++;
        }
        var all = Enumerable.Range(0, histogram.Length).Where(i => histogram[i].Count > 0).ToArray();
        var lookup = new short[histogram.Length];
        var palette = new List<(int, int, int)>();
        if (all.Length > 0)
        {
            static int Channel(int bucket, int shift) => bucket >> shift & 31;
            static (int Range, int Shift) Widest(ArraySegment<int> box)
            {
                var best = (Range: -1, Shift: 0);
                foreach (var shift in (ReadOnlySpan<int>)[10, 5, 0])
                {
                    int min = 31, max = 0;
                    foreach (var bucket in box) { var c = Channel(bucket, shift); min = Math.Min(min, c); max = Math.Max(max, c); }
                    if (max - min > best.Range) best = (max - min, shift);
                }
                return best;
            }
            // The box to split next is the one with most pixels times color range.
            var boxes = new PriorityQueue<(ArraySegment<int> Buckets, int Shift), long>();
            var finished = new List<ArraySegment<int>>();
            void Add(ArraySegment<int> box)
            {
                var (range, shift) = Widest(box);
                if (range <= 0) finished.Add(box);
                else boxes.Enqueue((box, shift), -(range * box.Sum(bucket => (long)histogram[bucket].Count)));
            }
            Add(all);
            while (boxes.Count + finished.Count < MaxColors && boxes.TryDequeue(out var box, out _))
            {
                var buckets = box.Buckets;
                buckets.AsSpan().Sort((a, b) => Channel(a, box.Shift).CompareTo(Channel(b, box.Shift)));
                var half = buckets.Sum(bucket => (long)histogram[bucket].Count) / 2;
                var cut = 0;
                for (long seen = 0; cut < buckets.Count - 1 && seen < half; cut++) seen += histogram[buckets[cut]].Count;
                cut = Math.Clamp(cut, 1, buckets.Count - 1);
                Add(buckets[..cut]);
                Add(buckets[cut..]);
            }
            finished.AddRange(boxes.UnorderedItems.Select(item => item.Element.Buckets));
            foreach (var box in finished)
            {
                long r = 0, g = 0, b = 0, count = 0;
                foreach (var bucket in box)
                {
                    var entry = histogram[bucket];
                    r += entry.R; g += entry.G; b += entry.B; count += entry.Count;
                    lookup[bucket] = (short)palette.Count;
                }
                palette.Add(((int)(r / count), (int)(g / count), (int)(b / count)));
            }
        }
        var indexes = new short[rgba.Length / 4];
        for (var i = 0; i < indexes.Length; i++)
            indexes[i] = rgba[i * 4 + 3] < 128 ? (short)-1 : lookup[Bucket(rgba.AsSpan(i * 4, 3))];
        return (indexes, palette);
    }
}
