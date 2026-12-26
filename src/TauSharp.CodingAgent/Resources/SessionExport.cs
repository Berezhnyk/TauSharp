namespace TauSharp.CodingAgent;

public enum ExportFormat { WebPage, Markdown, SessionFile }

/// <summary>Turns a whole session into one file: a web page, Markdown, or the session file itself, which <c>/import</c> reads.</summary>
public static class SessionExport
{
    /// <summary>The format that a file name asks for, or null when its extension is none of them.</summary>
    public static ExportFormat? FormatOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => ExportFormat.WebPage, ".md" or ".markdown" => ExportFormat.Markdown, ".jsonl" => ExportFormat.SessionFile, _ => null,
    };

    /// <summary>A name for the file without its extension, which every system accepts.</summary>
    public static string FileName(string title)
    {
        // What Windows forbids, on every system, because files move between them.
        var name = string.Concat(title.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? ' ' : c));
        name = string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (name.Length > 80) name = name[..(char.IsHighSurrogate(name[79]) ? 79 : 80)];
        return name.Trim(' ', '.') is { Length: > 0 } n ? n : "Conversation";
    }

    public static string Render(AgentSession s, ExportFormat format)
    {
        Check(s.Store);
        return format == ExportFormat.WebPage ? HtmlExport.Render(s) : Render(s.Store, format);
    }

    public static string Render(SessionStore store, ExportFormat format)
    {
        Check(store);
        return format switch
        {
            ExportFormat.Markdown => MarkdownExport.Render(store),
            ExportFormat.SessionFile => string.Concat(store.Entries.Select(e => e.CopyRaw()).Prepend(store.HeaderRecord).Select(o => o.ToJsonString(Ai.Json.Options) + "\n")),
            _ => HtmlExport.Render(store, Theme.Dark, null, null),
        };
    }

    /// <summary>Writes the format that the extension of <paramref name="output"/> asks for, and a web page without one.</summary>
    /// <returns>The full path of the file.</returns>
    public static string Write(AgentSession s, string? output = null, ExportFormat? format = null) => Save(Render(s, format ?? Format(output)), output, s.Store, s.Cwd);
    public static string Write(SessionStore store, string? output, string cwd) => Save(Render(store, Format(output)), output, store, cwd);

    static ExportFormat Format(string? output) => output is null ? ExportFormat.WebPage : FormatOf(output) ?? ExportFormat.WebPage;

    static void Check(SessionStore store)
    {
        if (!store.Entries.Any(e => e.Message is not (null or Ai.SystemMessage))) throw new InvalidOperationException("Nothing to export yet. Start a conversation first.");
    }

    static string Save(string text, string? output, SessionStore store, string cwd)
    {
        var name = store.SessionFile is { } f ? Path.GetFileNameWithoutExtension(f) : store.SessionId;
        var path = AppPaths.Expand(output ?? $"{AppPaths.AppName}-session-{name}.html", cwd);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }
}
