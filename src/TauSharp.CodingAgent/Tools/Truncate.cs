using System.Text;

namespace TauSharp.CodingAgent;

/// <param name="By"><c>lines</c>, <c>bytes</c> or null.</param>
public sealed record Truncation(string Content, string? By, int TotalLines, long TotalBytes, int OutputLines, bool PartialLine = false, bool FirstLineTooLong = false)
{
    public bool Truncated => By is not null;
}

/// <summary>Limits tool output to 2000 lines or 50 KB, whichever comes first.</summary>
public static class Truncate
{
    public const int MaxLines = 2000, MaxBytes = 50 * 1024, MaxGrepLine = 500;

    static List<string> Lines(string s)
    {
        if (s.Length == 0) return [];
        var l = s.Split('\n').ToList();
        if (l[^1].Length == 0) l.RemoveAt(l.Count - 1);
        return l;
    }

    public static string Size(long b) => b < 1024 ? $"{b}B" : b < 1024 * 1024 ? $"{b / 1024.0:0.0}KB" : $"{b / 1048576.0:0.0}MB";

    /// <summary>Keeps the beginning, in whole lines.</summary>
    public static Truncation Head(string text, int maxLines = MaxLines, int maxBytes = MaxBytes)
    {
        long total = Encoding.UTF8.GetByteCount(text);
        var lines = Lines(text);
        if (lines.Count <= maxLines && total <= maxBytes) return new(text, null, lines.Count, total, lines.Count);
        if (Encoding.UTF8.GetByteCount(lines[0]) > maxBytes) return new("", "bytes", lines.Count, total, 0, FirstLineTooLong: true);
        var n = 0; var bytes = 0; var by = "lines";
        for (; n < lines.Count && n < maxLines; n++)
        {
            var b = Encoding.UTF8.GetByteCount(lines[n]) + (n > 0 ? 1 : 0);
            if (bytes + b > maxBytes) { by = "bytes"; break; }
            bytes += b;
        }
        return new(string.Join('\n', lines.Take(n)), by, lines.Count, total, n);
    }

    /// <summary>Keeps the end. Only a single over-long last line is cut inside the line.</summary>
    public static Truncation Tail(string text, int maxLines = MaxLines, int maxBytes = MaxBytes)
    {
        long total = Encoding.UTF8.GetByteCount(text);
        var lines = Lines(text);
        if (lines.Count <= maxLines && total <= maxBytes) return new(text, null, lines.Count, total, lines.Count);
        var kept = new List<string>(); var bytes = 0; var by = "lines"; var partial = false;
        for (var i = lines.Count - 1; i >= 0 && kept.Count < maxLines; i--)
        {
            var b = Encoding.UTF8.GetByteCount(lines[i]) + (kept.Count > 0 ? 1 : 0);
            if (bytes + b > maxBytes)
            {
                by = "bytes";
                var room = maxBytes - bytes - (kept.Count > 0 ? 1 : 0);
                if (kept.Count == 0 || !string.IsNullOrWhiteSpace(lines[i]) && kept.All(string.IsNullOrWhiteSpace) && room > 0) { kept.Add(TailBytes(lines[i], room)); partial = true; }
                break;
            }
            kept.Add(lines[i]); bytes += b;
        }
        kept.Reverse();
        return new(string.Join('\n', kept), by, lines.Count, total, kept.Count, partial);
    }

    static string TailBytes(string s, int max)
    {
        var b = Encoding.UTF8.GetBytes(s);
        if (b.Length <= max) return s;
        var i = b.Length - max;
        while (i < b.Length && (b[i] & 0xC0) == 0x80) i++;
        return Encoding.UTF8.GetString(b, i, b.Length - i);
    }

    public static string Line(string s, int max = MaxGrepLine)
    {
        if (s.Length <= max) return s;
        if (char.IsHighSurrogate(s[max - 1])) max--;
        return s[..max] + "... [truncated]";
    }
}
