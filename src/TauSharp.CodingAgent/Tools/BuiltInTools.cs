using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>Host settings that the built-in tools read on every call, so a settings reload applies at once.</summary>
public sealed class ToolOptions
{
    public string? ShellPath { get; set; }
    /// <summary>The current thinking level, for commands that ask for it.</summary>
    public Func<string>? ReasoningLevel { get; set; }
    public string? CommandPrefix { get; set; }
    public bool ResizeImages { get; set; } = true;
}

/// <summary>read, bash, powershell, edit, write, grep, find and ls.</summary>
public static class BuiltInTools
{
    public static readonly string[] Names = ["read", "bash", "powershell", "edit", "write", "grep", "find", "ls"];
    public static readonly string[] Defaults = ["read", "bash", "edit", "write"];

    static JsonNode Strict => new JsonObject { ["type"] = "json_schema", ["strict"] = "prefer" };
    static string Need(JsonObject a, string name) => a.Get(name).Str() ?? throw new ArgumentException($"Missing argument: {name}");

    public static IEnumerable<ToolDefinition> Create(ToolOptions o) =>
        [Read(o), Shell(o, "bash"), Shell(o, "powershell"), Edit(), Write(), Grep(), Find(), Ls()];

    static ToolDefinition Read(ToolOptions o) => new()
    {
        Name = "read", Label = "read", Annotations = new(ReadOnly: true),
        Description = $"Read the contents of a file. Supports text files and images (jpg, png, gif, webp, bmp). Images are sent as attachments. For text files, output is truncated to {Truncate.MaxLines} lines or {Truncate.MaxBytes / 1024}KB (whichever is hit first). Use offset/limit for large files. When you need the full file, continue with offset until complete.",
        PromptSnippet = "Read file contents", PromptGuidelines = ["Use read to examine files instead of cat or sed."], ConstrainedSampling = Strict,
        Parameters = S.Object(("path", S.String("Path to the file to read (relative or absolute)"), true), ("offset", S.Number("Line number to start reading from (1-indexed)"), false), ("limit", S.Number("Maximum number of lines to read"), false)),
        OutputSchema = new JsonObject { ["anyOf"] = new JsonArray(S.String(), S.Object(("type", S.Enum(null, "image"), true), ("data", S.String(), true), ("mimeType", S.String(), true), ("note", S.String(), true))) },
        Execute = async (call, ctx, ct) =>
        {
            var shown = Need(call.Arguments, "path");
            var path = ToolPaths.ResolveExisting(shown, ctx.Cwd);
            if (Directory.Exists(path)) throw new IOException($"EISDIR: {shown} is a directory. Use ls or the shell to list it.");
            if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {path}");
            var head = new byte[32];
            await using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) head = head[..await s.ReadAtLeastAsync(head, head.Length, false, ct)];
            if (Images.Detect(head) is { } mime)
            {
                var limits = ctx.Model?.InputLimits.Get("images").Get("resize");
                var side = Math.Min(limits.Get("maxWidth").Int() ?? 2000, limits.Get("maxHeight").Int() ?? 2000);
                var (img, note) = Images.Prepare(await File.ReadAllBytesAsync(path, ct), mime, o.ResizeImages, side, limits.Get("maxBytes").Int() ?? 4_500_000);
                var text = $"Read image file [{img?.MimeType ?? mime}]" + (note.Length > 0 ? "\n" + note : "");
                return img is null ? ToolResult.Text(text) : new ToolResult
                {
                    Content = [new TextContent(text), img],
                    Details = ctx.Model?.SupportsImages == false ? new JsonObject { ["imageUnsupportedByModel"] = ctx.Model.Id } : null,
                    StructuredContent = new JsonObject { ["type"] = "image", ["data"] = img.Data, ["mimeType"] = img.MimeType, ["note"] = text },
                };
            }
            var offset = Math.Max(1, call.Arguments.Get("offset").Int() ?? 1);
            var limit = call.Arguments.Get("limit").Int();
            // Keep only what can be shown; count the rest.
            var sb = new StringBuilder(); int total = 0, taken = 0; long size = 0; var firstTooLong = 0L;
            using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false), false))
            {
                var buf = new char[32768]; int n; var line = new StringBuilder(); var ended = true;
                void Finish()
                {
                    total++;
                    if (total >= offset && (limit is null || total < offset + (long)limit))
                    {
                        if (taken == 0) firstTooLong = Encoding.UTF8.GetByteCount(line.ToString());
                        if (taken <= Truncate.MaxLines && size <= Truncate.MaxBytes) { if (taken > 0) sb.Append('\n'); sb.Append(line); }
                        size += line.Length + 1; taken++;
                    }
                    line.Clear();
                }
                while ((n = await reader.ReadAsync(buf, ct)) > 0)
                    for (var i = 0; i < n; i++) if (buf[i] == '\n') { Finish(); ended = true; } else { if (line.Length < 4 * Truncate.MaxBytes || total + 1 < offset) line.Append(buf[i]); ended = false; }
                if (!ended || total == 0) Finish(); else total++; // a trailing newline counts as an empty last line, as in editors
            }
            if (offset > total) throw new ArgumentException($"Offset {offset} is beyond end of file ({total} lines total)");
            var t = Truncate.Head(sb.ToString());
            string result;
            if (t.FirstLineTooLong) result = $"[Line {offset} is {Truncate.Size(firstTooLong)}, exceeds {Truncate.Size(Truncate.MaxBytes)} limit. Use bash: sed -n '{offset}p' '{shown}' | head -c {Truncate.MaxBytes}]";
            else if (t.Truncated)
            {
                var end = offset + t.OutputLines - 1;
                result = $"{t.Content}\n\n[Showing lines {offset}-{end} of {total}{(t.By == "bytes" ? $" ({Truncate.Size(Truncate.MaxBytes)} limit)" : "")}. Use offset={end + 1} to continue.]";
            }
            else if (limit is not null && offset - 1 + taken < total) result = $"{t.Content}\n\n[{total - (offset - 1 + taken)} more lines in file. Use offset={offset + taken} to continue.]";
            else result = sb.ToString();
            return new() { Content = [new TextContent(result)], StructuredContent = result, Details = t.Truncated ? new JsonObject { ["truncation"] = Info(t) } : null };
        },
    };

    static JsonObject Info(Truncation t) => new() { ["truncated"] = true, ["truncatedBy"] = t.By, ["totalLines"] = t.TotalLines, ["totalBytes"] = t.TotalBytes, ["outputLines"] = t.OutputLines };

    static ToolDefinition Shell(ToolOptions o, string name)
    {
        var bash = name == "bash";
        return new()
        {
            Name = name, Label = name, ConstrainedSampling = Strict, ActiveByDefault = bash,
            Description = $"Execute a {(bash ? "bash" : "PowerShell")} command in the current working directory. Returns stdout and stderr. Output is truncated to last {Truncate.MaxLines} lines or {Truncate.MaxBytes / 1024}KB (whichever is hit first). If truncated, full output is saved to a temp file. Optionally provide a timeout in seconds.",
            PromptSnippet = bash ? "Execute bash commands (ls, grep, find, etc.)" : "Execute PowerShell commands",
            PromptGuidelines = ["You can inspect TAUSHARP_* environment variables for current model and session details."],
            Parameters = S.Object(("command", S.String("Shell command to execute"), true), ("timeout", S.Number("Timeout in seconds (optional, no default timeout)"), false)),
            OutputSchema = S.Object(("output", S.String("Combined stdout and stderr, possibly truncated"), true), ("truncated", S.Boolean(), true), ("full_output_path", S.String("Full output, when truncated"), false), ("exit_code", S.Number(), true), ("wall_time_seconds", S.Number(), true)),
            Execute = async (call, ctx, ct) =>
            {
                var command = Need(call.Arguments, "command");
                var seconds = call.Arguments.Get("timeout").Num();
                if (seconds is <= 0 or > 2_147_483) throw new ArgumentException("Invalid timeout: must be a positive number of seconds below 2147483");
                var shell = bash ? ShellRunner.Bash(o.ShellPath) : ShellRunner.PowerShell();
                if (bash && o.CommandPrefix is { Length: > 0 } prefix) command = prefix + "\n" + command;
                if (!bash) command = ShellRunner.PowerShellCommand(command, shell);
                var env = new Dictionary<string, string?>
                {
                    ["TAUSHARP_SESSION_ID"] = ctx.Session.SessionId, ["TAUSHARP_SESSION_FILE"] = ctx.Session.SessionFile, ["TAUSHARP_PROVIDER"] = ctx.Model?.Provider, ["TAUSHARP_MODEL"] = ctx.Model?.Id, ["TAUSHARP_REASONING_LEVEL"] = o.ReasoningLevel?.Invoke(),
                };
                if (!bash) env["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
                var output = new OutputBuffer("tausharp-" + name);
                var sw = Stopwatch.StartNew(); long last = 0;
                JsonNode? Details(Truncation t) => t.Truncated ? new JsonObject { ["truncation"] = Info(t), ["fullOutputPath"] = output.File } : null;
                var dirty = false; var gate = new Lock();
                using var ticker = new Timer(_ => Update(), null, 100, 100);
                void Update()
                {
                    lock (gate) { if (!dirty || sw.ElapsedMilliseconds - last < 100) return; dirty = false; last = sw.ElapsedMilliseconds; }
                    var (t, text) = output.Snapshot("");
                    call.OnUpdate?.Invoke(ToolResult.Text(text, Details(t)));
                }
                string With(string status) { output.Close(); var (_, text) = output.Snapshot(""); return text.Length > 0 ? $"{text}\n\n{status}" : status; }
                int code;
                try { code = await ShellRunner.RunAsync(shell, command, ctx.Cwd, d => { output.Append(d); lock (gate) dirty = true; }, seconds is { } s ? TimeSpan.FromSeconds(s) : null, env, ct); }
                catch (OperationCanceledException) { return ToolResult.Error(With("Command aborted")); }
                catch (ShellTimeoutException e) { return ToolResult.Error(With(e.Message + (e.ExitCode is { } x ? $". The shell exited with code {x}, but background processes it started kept writing output until the timeout." : ""))); }
                finally { ticker.Change(Timeout.Infinite, Timeout.Infinite); lock (gate) dirty = false; }
                output.Close();
                var (tr, shown) = output.Snapshot();
                var (full, cut) = output.Full(1024 * 1024);
                var structured = new JsonObject { ["output"] = full, ["truncated"] = cut, ["exit_code"] = code, ["wall_time_seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1) };
                if (cut && output.File is not null) structured["full_output_path"] = output.File;
                return new() { Content = [new TextContent(code == 0 ? shown : $"{shown}\n\nCommand exited with code {code}")], Details = Details(tr), StructuredContent = structured, IsError = code != 0 };
            },
        };
    }

    static ToolDefinition Edit() => new()
    {
        Name = "edit", Label = "edit", ConstrainedSampling = Strict,
        Description = "Edit a single file using exact text replacement. Every edits[].oldText must match a unique, non-overlapping region of the original file. If two changes affect the same block or nearby lines, merge them into one edit instead of emitting overlapping edits. Do not include large unchanged regions just to connect distant changes.",
        PromptSnippet = "Make precise file edits with exact text replacement, including multiple disjoint edits in one call",
        PromptGuidelines = ["Use edit for targeted changes. Batch changes to one file in a single call.", "Each edits[].oldText must exactly and uniquely match the original file. Keep matches short and non-overlapping; merge nearby changes without including large unchanged regions."],
        Parameters = S.Object(("path", S.String("Path to the file to edit (relative or absolute)"), true),
            ("edits", S.Array(S.Object(("oldText", S.String("Exact text for one targeted replacement. It must be unique in the original file and must not overlap with any other edits[].oldText in the same call."), true), ("newText", S.String("Replacement text for this targeted edit."), true)),
                "One or more targeted replacements. Each edit is matched against the original file, not incrementally. Do not include overlapping or nested edits. If two changes touch the same block or nearby lines, merge them into one edit instead."), true)),
        PrepareArguments = a =>
        {
            // Some models send the edits as a JSON string, as one object, or with top-level oldText/newText.
            if (a["edits"].Str() is { } json) try { a["edits"] = JsonNode.Parse(json); } catch (JsonException) { }
            if (a["edits"] is JsonObject one) a["edits"] = new JsonArray(one.DeepClone());
            if (a["oldText"].Str() is { } o && a["newText"].Str() is { } n)
            {
                if (a["edits"] is not JsonArray) a["edits"] = new JsonArray();
                ((JsonArray)a["edits"]!).Add(new JsonObject { ["oldText"] = o, ["newText"] = n });
                a.Remove("oldText"); a.Remove("newText");
            }
            return a;
        },
        Execute = async (call, ctx, ct) =>
        {
            var shown = Need(call.Arguments, "path");
            var edits = (call.Arguments["edits"] as JsonArray ?? []).Select(e => new TextEdit(e.Get("oldText").Str() ?? "", e.Get("newText").Str() ?? "")).ToList();
            if (edits.Count == 0) throw new ArgumentException("Edit tool input is invalid. edits must contain at least one replacement.");
            var path = ToolPaths.ResolveExisting(shown, ctx.Cwd);
            return await ToolPaths.MutateAsync(path, async () =>
            {
                if (!File.Exists(path)) throw new FileNotFoundException($"Could not edit file: {shown}. File not found.");
                var raw = await File.ReadAllBytesAsync(path, ct);
                var bom = raw.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]);
                var (before, after, written) = EditEngine.Apply(Encoding.UTF8.GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0)), edits, shown);
                ct.ThrowIfCancellationRequested();
                await File.WriteAllTextAsync(path, written, new UTF8Encoding(bom), CancellationToken.None);
                var (diff, first) = Diff.Display(before, after);
                return ToolResult.Text($"Successfully replaced {edits.Count} block(s) in {shown}.", new JsonObject { ["diff"] = diff, ["patch"] = Diff.Unified(shown, before, after), ["firstChangedLine"] = first });
            }, ct);
        },
    };

    static ToolDefinition Write() => new()
    {
        Name = "write", Label = "write", ConstrainedSampling = Strict,
        Description = "Write content to a file. Creates the file if it doesn't exist, overwrites if it does. Automatically creates parent directories.",
        PromptSnippet = "Create or overwrite files", PromptGuidelines = ["Use write only for new files or complete rewrites."],
        Parameters = S.Object(("path", S.String("Path to the file to write (relative or absolute)"), true), ("content", S.String("Content to write to the file"), true)),
        Execute = async (call, ctx, ct) =>
        {
            var shown = Need(call.Arguments, "path"); var content = Need(call.Arguments, "content");
            var path = ToolPaths.Resolve(shown, ctx.Cwd);
            return await ToolPaths.MutateAsync(path, async () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), CancellationToken.None);
                return ToolResult.Text($"Successfully wrote {Encoding.UTF8.GetByteCount(content)} bytes to {shown}");
            }, ct);
        },
    };

    static ToolResult Listing(List<string> lines, List<string> notices, JsonObject details, string empty)
    {
        if (lines.Count == 0) return ToolResult.Text(empty);
        var t = Truncate.Head(string.Join('\n', lines), int.MaxValue);
        if (t.Truncated) { notices.Add($"{Truncate.Size(Truncate.MaxBytes)} limit reached"); details["truncation"] = Info(t); }
        return ToolResult.Text(t.Content + (notices.Count > 0 ? $"\n\n[{string.Join(". ", notices)}]" : ""), details.Count > 0 ? details : null);
    }

    static ToolDefinition Grep() => new()
    {
        Name = "grep", Label = "grep", ActiveByDefault = false, Annotations = new(ReadOnly: true),
        Description = $"Search file contents for a pattern. Returns matching lines with file paths and line numbers. Respects .gitignore. Output is truncated to 100 matches or {Truncate.MaxBytes / 1024}KB (whichever is hit first). Long lines are truncated to {Truncate.MaxGrepLine} chars.",
        PromptSnippet = "Search file contents for patterns (respects .gitignore)",
        Parameters = S.Object(("pattern", S.String("Search pattern (regex or literal string)"), true), ("path", S.String("Directory or file to search (default: current directory)"), false),
            ("glob", S.String("Filter files by glob pattern relative to path, e.g. 'src/**/*.ts'. Without '/', e.g. '*.ts', it matches file names at any depth"), false),
            ("ignoreCase", S.Boolean("Case-insensitive search (default: false)"), false), ("literal", S.Boolean("Treat pattern as literal string instead of regex (default: false)"), false),
            ("context", S.Number("Number of lines to show before and after each match (default: 0)"), false), ("limit", S.Number("Maximum number of matches to return (default: 100)"), false)),
        Execute = (call, ctx, ct) => Task.Run(() =>
        {
            var a = call.Arguments;
            var root = ToolPaths.ResolveExisting(a.Get("path").Str() ?? ".", ctx.Cwd);
            var isDir = Directory.Exists(root);
            if (!isDir && !File.Exists(root)) throw new FileNotFoundException($"Path not found: {root}");
            var pattern = Need(a, "pattern");
            // The non-backtracking engine runs in linear time but lacks lookarounds and backreferences.
            var opts = RegexOptions.CultureInvariant | (a.Get("ignoreCase").Bool() == true ? RegexOptions.IgnoreCase : 0);
            if (a.Get("literal").Bool() == true) pattern = Regex.Escape(pattern);
            Regex rx;
            try { rx = new(pattern, opts | RegexOptions.NonBacktracking); }
            catch (NotSupportedException) { rx = new(pattern, opts, TimeSpan.FromSeconds(5)); }
            var limit = Math.Max(1, a.Get("limit").Int() ?? 100);
            var context = Math.Max(0, a.Get("context").Int() ?? 0);
            var globText = a.Get("glob").Str(); var negate = globText?.StartsWith('!') == true;
            var glob = globText is null ? null : new Glob(negate ? globText[1..] : globText, false);
            var lines = new List<string>(); var matches = 0; long bytes = 0; bool cut = false, more = false;
            foreach (var rel in isDir ? FileWalker.Walk(root, false, ct) : [Path.GetFileName(root)])
            {
                if (more) break;
                if (isDir && glob is not null && glob.IsMatch(rel) == negate) continue;
                string[] text;
                try
                {
                    var file = isDir ? Path.Combine(root, rel) : root;
                    if (new FileInfo(file).Length > 64 * 1024 * 1024) continue;
                    var data = File.ReadAllBytes(file);
                    if (data.AsSpan(0, Math.Min(data.Length, 8192)).Contains((byte)0)) continue; // binary
                    text = Encoding.UTF8.GetString(data).Split('\n');
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if (text.Length > 1 && text[^1].Length == 0) text = text[..^1];
                var printed = -1;
                for (var i = 0; i < text.Length; i++)
                {
                    if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                    if (!rx.IsMatch(text[i].TrimEnd('\r'))) continue;
                    if (matches == limit) { more = true; break; }
                    matches++;
                    for (var j = Math.Max(printed + 1, i - context); j <= Math.Min(text.Length - 1, i + context); j++)
                    {
                        var hit = rx.IsMatch(text[j].TrimEnd('\r')) && j <= i;
                        if (j > i && rx.IsMatch(text[j].TrimEnd('\r'))) break; // printed as its own match
                        var l = Truncate.Line(text[j].TrimEnd('\r')); cut |= l.Length != text[j].TrimEnd('\r').Length;
                        var o = hit ? $"{rel}:{j + 1}: {l}" : $"{rel}-{j + 1}- {l}";
                        bytes += o.Length + 1;
                        if (bytes < 4 * Truncate.MaxBytes) lines.Add(o);
                        printed = j;
                    }
                }
            }
            var notes = new List<string>(); var details = new JsonObject();
            if (more) { notes.Add($"{limit} matches limit reached. Use limit={limit * 2L} for more, or refine pattern"); details["matchLimitReached"] = limit; }
            if (cut) { notes.Add($"Some lines truncated to {Truncate.MaxGrepLine} chars. Use read tool to see full lines"); details["linesTruncated"] = true; }
            return Listing(lines, notes, details, "No matches found");
        }, ct),
    };

    static ToolDefinition Find() => new()
    {
        Name = "find", Label = "find", ActiveByDefault = false, Annotations = new(ReadOnly: true),
        Description = $"Search for files by glob pattern. Returns matching file paths relative to the search directory. Respects .gitignore. Output is truncated to 1000 results or {Truncate.MaxBytes / 1024}KB (whichever is hit first).",
        PromptSnippet = "Find files by glob pattern (respects .gitignore)",
        Parameters = S.Object(("pattern", S.String("Glob pattern relative to the search directory, e.g. 'src/**/*.ts'. Without '/', e.g. '*.ts', it matches file names at any depth"), true),
            ("path", S.String("Directory to search in (default: current directory)"), false), ("limit", S.Number("Maximum number of results (default: 1000)"), false)),
        Execute = (call, ctx, ct) => Task.Run(() =>
        {
            var root = ToolPaths.ResolveExisting(call.Arguments.Get("path").Str() ?? ".", ctx.Cwd);
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Path not found: {root}");
            var limit = Math.Max(1, call.Arguments.Get("limit").Int() ?? 1000);
            var glob = new Glob(Need(call.Arguments, "pattern"));
            var found = FileWalker.Walk(root, true, ct).Where(p => glob.IsMatch(p.TrimEnd('/'))).Take(limit + 1).ToList();
            var notes = new List<string>(); var details = new JsonObject();
            if (found.Count > limit) { found.RemoveAt(limit); notes.Add($"{limit} results limit reached. Use limit={limit * 2L} for more, or refine pattern"); details["resultLimitReached"] = limit; }
            return Listing(found, notes, details, "No files found matching pattern");
        }, ct),
    };

    static ToolDefinition Ls() => new()
    {
        Name = "ls", Label = "ls", ActiveByDefault = false, Annotations = new(ReadOnly: true),
        Description = $"List directory contents. Returns entries sorted alphabetically, with '/' suffix for directories. Includes dotfiles. Output is truncated to 500 entries or {Truncate.MaxBytes / 1024}KB (whichever is hit first).",
        PromptSnippet = "List directory contents",
        Parameters = S.Object(("path", S.String("Directory to list (default: current directory)"), false), ("limit", S.Number("Maximum number of entries to return (default: 500)"), false)),
        Execute = (call, ctx, ct) =>
        {
            var dir = ToolPaths.ResolveExisting(call.Arguments.Get("path").Str() ?? ".", ctx.Cwd);
            if (File.Exists(dir)) throw new IOException($"Not a directory: {dir}");
            if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"Path not found: {dir}");
            var limit = Math.Max(1, call.Arguments.Get("limit").Int() ?? 500);
            var all = new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Select(e => e.Name + (Directory.Exists(e.FullName) ? "/" : "")).ToList();
            var notes = new List<string>(); var details = new JsonObject();
            if (all.Count > limit) { all = all[..limit]; notes.Add($"{limit} entries limit reached. Use limit={limit * 2L} for more"); details["entryLimitReached"] = limit; }
            return Task.FromResult(Listing(all, notes, details, "(empty directory)"));
        },
    };
}
