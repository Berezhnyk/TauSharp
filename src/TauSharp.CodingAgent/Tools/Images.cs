using TauSharp.Ai;
using SkiaSharp;

namespace TauSharp.CodingAgent;

/// <summary>Detects, converts and shrinks images for model input.</summary>
public static class Images
{
    /// <summary>MIME type by content, or null when the data is not a supported image.</summary>
    public static string? Detect(ReadOnlySpan<byte> d)
    {
        if (d.StartsWith("\x89PNG\r\n\x1a\n"u8) || d.Length > 8 && d[0] == 0x89 && d[1] == 'P' && d[2] == 'N' && d[3] == 'G') return "image/png";
        if (d.Length > 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) return "image/jpeg";
        if (d.StartsWith("GIF87a"u8) || d.StartsWith("GIF89a"u8)) return "image/gif";
        if (d.Length > 12 && d.StartsWith("RIFF"u8) && d[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        if (d.Length > 14 && d[0] == 'B' && d[1] == 'M' && BitConverter.ToUInt32(d[6..10]) == 0) return "image/bmp";
        return null;
    }

    /// <summary>Prepares an image within the model's limits. The note tells the model about scaling.</summary>
    public static (ImageContent? Image, string Note) Prepare(byte[] data, string mime, bool resize = true, int maxSide = 2000, int maxBase64 = 4_500_000)
    {
        var b64 = Convert.ToBase64String(data);
        try
        {
            using var codec = SKCodec.Create(new MemoryStream(data));
            if (codec is null) return (null, "[Image omitted: could not be decoded]");
            int w = codec.Info.Width, h = codec.Info.Height;
            var plain = mime != "image/bmp" && codec.EncodedOrigin == SKEncodedOrigin.TopLeft;
            if (!resize && plain || plain && w <= maxSide && h <= maxSide && b64.Length <= maxBase64) return (new(b64, mime), "");
            using var decoded = SKBitmap.Decode(codec);
            using var source = Upright(decoded, codec.EncodedOrigin);
            (w, h) = (source.Width, source.Height);
            var scale = resize ? Math.Min(1.0, (double)maxSide / Math.Max(w, h)) : 1.0;
            for (var attempt = 0; attempt < 8; attempt++, scale *= 0.75)
            {
                int nw = Math.Max(1, (int)Math.Round(w * scale)), nh = Math.Max(1, (int)Math.Round(h * scale));
                using var scaled = nw == w && nh == h ? source.Copy() : source.Resize(new SKImageInfo(nw, nh), new SKSamplingOptions(SKCubicResampler.Mitchell));
                using var img = SKImage.FromBitmap(scaled);
                foreach (var (format, q, type) in new[] { (SKEncodedImageFormat.Png, 100, "image/png"), (SKEncodedImageFormat.Jpeg, 80, "image/jpeg") })
                {
                    using var enc = img.Encode(format, q);
                    var s = Convert.ToBase64String(enc.ToArray());
                    if (s.Length > maxBase64) continue;
                    var note = nw == w ? "" : $"[Image: original {w}x{h}, displayed at {nw}x{nh}. Multiply coordinates by {(double)w / nw:0.00} to map to original image.]";
                    return (new(s, type), note);
                }
            }
            return (null, "[Image omitted: could not be resized below the inline image size limit]");
        }
        catch (Exception e) when (e is TypeInitializationException or DllNotFoundException or ArgumentException)
        {
            // Without the native library, images still work unresized.
            return b64.Length <= maxBase64 && mime != "image/bmp" ? (new(b64, mime), "") : (null, "[Image omitted: image processing is not available: " + e.Message + "]");
        }
    }

    static SKBitmap Upright(SKBitmap b, SKEncodedOrigin o)
    {
        if (o == SKEncodedOrigin.TopLeft) return b.Copy();
        var swap = o is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var r = new SKBitmap(swap ? b.Height : b.Width, swap ? b.Width : b.Height);
        using var c = new SKCanvas(r);
        var (w, h) = ((float)b.Width, (float)b.Height);
        c.SetMatrix(o switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1), SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1), SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1), SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            _ => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
        });
        c.DrawBitmap(b, 0, 0, SKSamplingOptions.Default);
        return r;
    }
}
