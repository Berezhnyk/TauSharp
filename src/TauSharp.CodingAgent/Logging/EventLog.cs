using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using TauSharp.Ai;

namespace TauSharp.CodingAgent;

public enum LogLevel { Info, Warning, Error }

public enum LogKind
{
    /// <summary>A model request that failed.</summary>
    Request,
    /// <summary>A tool that failed.</summary>
    Tool,
    /// <summary>An answer or a tool that took long.</summary>
    Slow,
    /// <summary>A warning or an error that the user saw.</summary>
    Notice,
    /// <summary>An error that nobody planned for.</summary>
    Exception,
    /// <summary>An error that TauSharp worked around without telling anyone.</summary>
    Handled,
    /// <summary>Something about the program itself, such as its start.</summary>
    App,
}

/// <summary>One event. It has no text of the conversation and no credentials.</summary>
public sealed record LogEntry(DateTimeOffset At, LogLevel Level, LogKind Kind, string Message)
{
    /// <summary>What was going on, such as <c>bash: npm test</c>.</summary>
    public string? Action { get; init; }
    /// <summary><c>provider/model</c></summary>
    public string? Model { get; init; }
    public long? DurationMs { get; init; }
    public string? Folder { get; init; }
    public string? Session { get; init; }
    public string? Stack { get; init; }
    /// <summary>The program that wrote it, because the app and the terminal share the log.</summary>
    public string? Program { get; init; }
}

/// <summary>
/// TauSharp's own log: what failed, what took long and what was worked around. Each event is a line of JSON in <c>logs/</c>
/// of the agent directory, in two files of 3 MB at most. Credentials are taken out before a line is written, and a log that cannot
/// be written never gets in the way of the work.
/// </summary>
/// <param name="secrets">Values that must never be written, read again for each event.</param>
public sealed class EventLog(string directory, Func<IEnumerable<string>>? secrets = null)
{
    const long MaxBytes = 3_000_000;
    const int MaxMessage = 2_000, MaxStack = 8_000, MaxInput = 100_000;
    static readonly JsonSerializerOptions Line = new(Json.Options) { WriteIndented = false };
    static readonly string ProgramName = Path.GetFileNameWithoutExtension(Environment.ProcessPath) is { } name and not "tau" ? name : AppPaths.AppName;
    readonly Lock _gate = new();
    readonly HashSet<string> _once = [];
    /// <summary>An error passes several places on its way up, and the first one that logs it wins.</summary>
    readonly ConditionalWeakTable<Exception, object> _seen = [];
    bool _capturing;

    public string Directory => directory;
    public string File => Path.Combine(directory, "events.jsonl");
    string OldFile => Path.Combine(directory, "events.old.jsonl");
    /// <summary>What takes at least this long is logged as slow. Zero logs everything.</summary>
    public long SlowMs { get; init; } = 30_000;

    // ---- Writing ----

    public void Write(LogEntry entry)
    {
        try
        {
            var known = secrets?.Invoke().ToList();
            // Cut after cleaning, because half a key would no longer be recognized.
            string? Clean(string? text, int max) => text is null ? null : Cut(LogMask.Clean(Cut(text, MaxInput), known), max);
            entry = entry with
            {
                Message = Clean(entry.Message, MaxMessage)!, Action = Clean(entry.Action, 300), Stack = Clean(entry.Stack, MaxStack), Folder = Clean(entry.Folder, 500), Program = entry.Program ?? ProgramName,
            };
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, Line) + "\n");
            lock (_gate)
            {
                System.IO.Directory.CreateDirectory(directory);
                using var _ = LockFile();
                if (new FileInfo(File) is { Exists: true, Length: > MaxBytes }) System.IO.File.Move(File, OldFile, true);
                var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var file = new FileStream(File, options);
                file.Write(bytes);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException) { /* A full disk must not fail what is being logged. */ }
    }

    /// <summary>Other TauSharp processes write to the same file, and appending alone would let them overwrite each other's lines.</summary>
    FileStream LockFile()
    {
        for (var attempt = 0; ; attempt++)
            try { return new(Path.Combine(directory, "events.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { Thread.Sleep(5); }
    }

    public void Write(LogKind kind, LogLevel level, string message, string? action = null) => Write(new(DateTimeOffset.UtcNow, level, kind, message) { Action = action });

    /// <summary>For problems that every session start finds again: logs the same one once per run of the program.</summary>
    public void WriteOnce(LogEntry entry) { lock (_gate) if (!_once.Add($"{entry.Kind} {entry.Message}")) return; Write(entry); }

    /// <summary>Logs an error with its stack, unless it is in the log already.</summary>
    public void Write(LogKind kind, Exception error, string? action = null, LogLevel level = LogLevel.Error) =>
        Write(new(DateTimeOffset.UtcNow, level, kind, error.Message) { Action = action }, error);

    public void Write(LogEntry entry, Exception? error)
    {
        if (error is not null && !_seen.TryAdd(error, entry)) return;
        Write(error is null ? entry : entry with { Stack = error.ToString() });
    }

    /// <summary>An error that TauSharp works around.</summary>
    public void Handled(string action, Exception error) => Write(LogKind.Handled, error, action, LogLevel.Warning);

    /// <summary>Records what ends the program and what is lost in background tasks. The program still ends as it would without this.</summary>
    public void CaptureCrashes()
    {
        lock (_gate) { if (_capturing) return; _capturing = true; }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception x) Write(LogKind.Exception, x, "TauSharp stopped"); };
        TaskScheduler.UnobservedTaskException += (_, e) => Handled("In the background", e.Exception.InnerExceptions.Count == 1 ? e.Exception.InnerException! : e.Exception);
    }

    // ---- Reading ----

    /// <summary>Every event on disk, oldest first.</summary>
    /// <exception cref="IOException">The files cannot be read.</exception>
    public IReadOnlyList<LogEntry> Read()
    {
        var all = new List<LogEntry>();
        foreach (var path in new[] { OldFile, File })
        {
            if (!System.IO.File.Exists(path)) continue;
            foreach (var line in AtomicFile.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                try { if (JsonSerializer.Deserialize<LogEntry>(line, Line) is { Message: not null } e) all.Add(e); }
                catch (JsonException) { /* A line cut short by a crash, or one of a newer version. */ }
        }
        return all;
    }

    /// <summary>Hides the known credentials once more, for text that leaves the computer.</summary>
    internal string Hide(string text) => secrets is null ? text : LogMask.Hide(text, secrets());
    internal string Clean(string text) => LogMask.Clean(text, secrets?.Invoke());

    internal static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
