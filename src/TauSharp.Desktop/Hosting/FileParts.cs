using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;
using TauSharp.Desktop.ViewModels;
using TauSharp.Remote;

namespace TauSharp.Desktop.Hosting;

/// <summary>Reads the pieces of files that a phone asks for. Safe to call on any thread.</summary>
internal static class FileParts
{
    /// <summary>As wide as the screen of most phones, in its own pixels.</summary>
    private const int SmallWidth = 960;

    public static FilePart Read(ResultFile? file, GetFile wanted)
    {
        FilePart No(string problem) => new(wanted.File, 0, 0, "", [], wanted.Small, problem);
        const string gone = "This file no longer exists on the computer.";
        if (file is null) return No(gone);
        try
        {
            var path = file.Locate();
            // The agent may still write to it.
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var stamp = $"{File.GetLastWriteTimeUtc(path).Ticks:x}-{s.Length:x}";
            if (wanted.Small) return Shrink(s) is { } small ? new(wanted.File, 0, small.Length, stamp, small, true) : No("");
            var from = wanted.Stamp == stamp && wanted.From >= 0 && wanted.From <= s.Length ? wanted.From : 0;
            s.Position = from;
            var data = new byte[Math.Min(FilePart.Length, s.Length - from)];
            var n = s.ReadAtLeast(data, data.Length, false);
            return new(wanted.File, from, s.Length, stamp, n == data.Length ? data : data[..n]);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return No(gone); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return No("The computer can't read this file. Another program may be using it."); }
    }

    private static byte[]? Shrink(Stream s)
    {
        try
        {
            // An icon stays as small as it is.
            using var codec = SKCodec.Create(new SKManagedStream(s, false));
            if (codec is null) return null;
            var width = Math.Min(SmallWidth, codec.Info.Width);
            s.Position = 0;
            using var small = Bitmap.DecodeToWidth(s, width);
            using var data = new MemoryStream();
            // JPEG is much smaller, but it would make what is transparent black.
            small.Save(data, small.AlphaFormat == AlphaFormat.Opaque ? new JpegBitmapEncoderOptions { Quality = 80 } : PngBitmapEncoderOptions.Default);
            return data.ToArray();
        }
        catch (Exception) { /* A format that Skia cannot read has a card without a picture. */ return null; }
    }
}
