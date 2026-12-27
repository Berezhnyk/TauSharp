using System.Text.RegularExpressions;
using TauSharp.CodingAgent;

namespace TauSharp.Desktop.Hosting;

public enum FileKind { Picture, Drawing, Video, Sound, Pdf, Word, Sheet, Slides, Table, Markdown, WebPage, Text, Code, Other }

/// <summary>Tells which files the app can show, and finds them in what the agent writes.</summary>
public static partial class ResultFiles
{
    private static readonly Dictionary<string, FileKind> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = FileKind.Picture, [".jpg"] = FileKind.Picture, [".jpeg"] = FileKind.Picture, [".gif"] = FileKind.Picture, [".webp"] = FileKind.Picture, [".bmp"] = FileKind.Picture, [".ico"] = FileKind.Picture,
        [".svg"] = FileKind.Drawing,
        [".mp4"] = FileKind.Video, [".m4v"] = FileKind.Video, [".webm"] = FileKind.Video, [".mov"] = FileKind.Video, [".mkv"] = FileKind.Video, [".ogv"] = FileKind.Video, [".avi"] = FileKind.Video,
        [".mp3"] = FileKind.Sound, [".wav"] = FileKind.Sound, [".ogg"] = FileKind.Sound, [".m4a"] = FileKind.Sound, [".flac"] = FileKind.Sound, [".opus"] = FileKind.Sound, [".aac"] = FileKind.Sound,
        [".pdf"] = FileKind.Pdf, [".docx"] = FileKind.Word, [".xlsx"] = FileKind.Sheet, [".xlsm"] = FileKind.Sheet, [".pptx"] = FileKind.Slides,
        [".csv"] = FileKind.Table, [".tsv"] = FileKind.Table, [".md"] = FileKind.Markdown, [".markdown"] = FileKind.Markdown, [".html"] = FileKind.WebPage, [".htm"] = FileKind.WebPage, [".txt"] = FileKind.Text,
        // Old and open office formats, which only their own programs show.
        [".doc"] = FileKind.Other, [".xls"] = FileKind.Other, [".ppt"] = FileKind.Other, [".odt"] = FileKind.Other, [".ods"] = FileKind.Other, [".odp"] = FileKind.Other, [".rtf"] = FileKind.Other, [".epub"] = FileKind.Other,
    };

    public static FileKind KindOf(string path) => Kinds.GetValueOrDefault(Path.GetExtension(path), FileKind.Code);

    /// <summary>Whether a file is a result in itself. Source code is not, because the side panel lists what changed there.</summary>
    public static bool IsResult(string path) => KindOf(path) != FileKind.Code;

    /// <summary>Pictures, videos and finished documents. Nobody writes these in passing, unlike notes and text files.</summary>
    public static bool IsFinished(string path) => KindOf(path) is not (FileKind.Code or FileKind.Text or FileKind.Markdown or FileKind.WebPage or FileKind.Table);

    /// <summary>Opening one of these in its program shows it. Code is left out, because opening a script can run it.</summary>
    public static bool CanLaunch(string path) => KindOf(path) != FileKind.Code;

    public static string Describe(FileKind kind, string path) => kind switch
    {
        FileKind.Picture => "Image", FileKind.Drawing => "SVG image", FileKind.Video => "Video", FileKind.Sound => "Audio", FileKind.Pdf => "PDF", FileKind.Word => "Word document", FileKind.Sheet => "Excel workbook",
        FileKind.Slides => "PowerPoint slides", FileKind.Table => "Table", FileKind.Markdown => "Markdown", FileKind.WebPage => "Web page", FileKind.Text => "Text",
        _ => Path.GetExtension(path) is { Length: > 1 } e ? e[1..].ToUpperInvariant() + " file" : "File",
    };

    public static string IconOf(FileKind kind) => kind switch
    {
        FileKind.Picture or FileKind.Drawing => "image", FileKind.Video or FileKind.Sound => "play", FileKind.WebPage => "globe", FileKind.Code or FileKind.Other => "file", _ => "file-text",
    };

    public static string Size(long bytes) => bytes < 1000 ? $"{bytes} bytes" : bytes < 1_000_000 ? $"{bytes / 1e3:0} KB" : bytes < 1_000_000_000 ? $"{bytes / 1e6:0.0} MB" : $"{bytes / 1e9:0.0} GB";

    /// <summary>Everything in a text that looks like the path of a file that is a result, in the order of the text.</summary>
    public static IReadOnlyList<string> Mentioned(string text) =>
        [.. PathPattern().Matches(text.Length > 200_000 ? text[^200_000..] : text)
            .Select(m => m.Groups.Values.Skip(1).First(g => g.Success).Value.Trim())
            .Select(p => p.StartsWith("file://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(p, UriKind.Absolute, out var uri) ? uri.LocalPath : p)
            .Where(p => !p.Contains("://") && IsResult(p)).Distinct()];

    // A link target, something in quotes or backticks (which may have spaces), or a word that ends like a file name.
    [GeneratedRegex("""\]\(<?([^()<>\r\n]+\.\w{2,8})>?\)|`([^`\r\n]+\.\w{2,8})`|"([^"\r\n]+\.\w{2,8})"|'([^'\r\n]+\.\w{2,8})'|((?:[A-Za-z]:)?[^\s`"'()\[\]<>|*?,;:=]+\.\w{2,8})(?!\w)""")]
    private static partial Regex PathPattern();

    /// <summary>The path in the target of a link, without a line number or heading at its end.</summary>
    public static string PathOf(string link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) && link.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? uri.LocalPath : Regex.Replace(link, @"(#[^/\\]*|(:\d+)+)$", "");

    /// <summary>The full path of an existing file, or null.</summary>
    public static string? Find(string path, string cwd)
    {
        // Looking at a network path signs in to that computer, and the text may come from anywhere.
        if (IsRemote(path)) return null;
        try
        {
            var full = Path.GetFullPath(ToolPaths.ResolveExisting(path, cwd));
            if (File.Exists(full)) return full;
            return path.Contains('%') && Uri.UnescapeDataString(path) is var plain && plain != path ? Find(plain, cwd) : null;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    internal static bool IsRemote(string path) => path.TrimStart('@', ' ') is [('\\' or '/'), ('\\' or '/'), ..];

    /// <summary>A folder of this run of the app, for pictures that exist only in a conversation and for pages that play a video.</summary>
    public static string Scratch => ScratchFolder.Value;
    private static readonly Lazy<string> ScratchFolder = new(() => Directory.CreateTempSubdirectory("tausharp-files-").FullName);
}
