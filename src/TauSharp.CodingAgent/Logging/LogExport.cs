using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace TauSharp.CodingAgent;

/// <summary>Writes the whole log as one text file to read or to send to someone.</summary>
public static class LogExport
{
    const int ServerLogBytes = 100_000, SlowestCount = 10;

    public static string FileName(DateTimeOffset now) => $"tausharp-logs-{now:yyyy-MM-dd-HH-mm}.txt";

    public static string Name(LogKind kind) => kind switch
    {
        LogKind.Request => "Model error", LogKind.Tool => "Tool error", LogKind.Slow => "Slow", LogKind.Notice => "Notice", LogKind.Exception => "Exception", LogKind.Handled => "Handled", _ => "App",
    };

    public static string Duration(long ms) => ms < 1000 ? $"{ms} ms" : ms < 120_000 ? string.Create(CultureInfo.InvariantCulture, $"{ms / 1000.0:0.0} s") : $"{Math.Round(ms / 60_000.0)} min";

    public static string Text(AgentServices services, EventLog log, DateTimeOffset now)
    {
        var entries = log.Read();
        var o = new StringBuilder();
        o.Append($"TauSharp logs, exported {Time(now)} (times are UTC)\n\n");
        o.Append($"TauSharp {AppPaths.Version}, {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}, {RuntimeInformation.FrameworkDescription}\n");
        o.Append($"Connected providers: {(services.Models.Available.Select(m => m.Provider).Distinct().Order().ToList() is { Count: > 0 } p ? string.Join(", ", p) : "none")}\n");
        o.Append($"Events: {entries.Count}{(entries.Count > 0 ? $" since {Time(entries[0].At)}" : "")}{string.Concat(entries.GroupBy(e => e.Kind).OrderBy(g => g.Key).Select(g => $", {g.Count()} {Name(g.Key)}"))}\n");
        o.Append($"Slow means {Duration(log.SlowMs)} or more (logs.slowMs in settings.json).\n");
        o.Append("Your messages and the model's answers are not in here, and keys, tokens and passwords are left out. Folder and file names, commands and error messages are, so check the file before you share it.\n");

        var slowest = entries.Where(e => e is { Kind: LogKind.Slow, DurationMs: not null }).GroupBy(e => e.Action ?? e.Message).Select(g => (What: g.Key, Count: g.Count(), Max: g.Max(e => e.DurationMs!.Value), Average: (long)g.Average(e => e.DurationMs!.Value)))
            .OrderByDescending(s => s.Max).Take(SlowestCount).ToList();
        if (slowest.Count > 0) o.Append("\n== Slowest ==\n\n");
        foreach (var s in slowest) o.Append($"{s.Count} x, slowest {Duration(s.Max)}, average {Duration(s.Average)}: {s.What}\n");

        o.Append("\n== Events, oldest first ==\n\n");
        if (entries.Count == 0) o.Append("Nothing logged yet.\n");
        foreach (var e in entries) o.Append(Entry(e));

        if (ServerLog(services, log) is { } servers) o.Append("\n== End of mcp.log, what MCP servers reported ==\n\n").Append(servers);
        // A key that was saved after its event was written is only known now.
        return log.Hide(o.ToString());
    }

    /// <summary>One event as text. Everything after the first line is indented.</summary>
    public static string Entry(LogEntry e)
    {
        var lines = new List<string> { $"{Time(e.At)} {e.Level.ToString().ToUpperInvariant()} [{Name(e.Kind)}] {e.Message}" };
        var facts = string.Join(", ", new[] { e.DurationMs is { } ms ? Duration(ms) : null, e.Action, e.Model, e.Folder is { } f ? "in " + f : null, e.Session is { } s ? "session " + s : null, e.Program }.Where(x => !string.IsNullOrEmpty(x)));
        if (facts.Length > 0) lines.Add(facts);
        if (e.Stack is not null) lines.Add(e.Stack);
        return string.Join('\n', lines).ReplaceLineEndings("\n    ") + "\n";
    }

    static string Time(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    static string? ServerLog(AgentServices services, EventLog log)
    {
        try
        {
            var path = Path.Combine(services.AgentDir, "mcp.log");
            if (!File.Exists(path)) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var cut = file.Length > ServerLogBytes;
            if (cut) file.Seek(-ServerLogBytes, SeekOrigin.End);
            var text = new StreamReader(file).ReadToEnd();
            // Start with a whole line.
            if (cut) text = text[(text.IndexOf('\n') + 1)..];
            return log.Clean(text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"It could not be read: {e.Message}\n"; }
    }
}
