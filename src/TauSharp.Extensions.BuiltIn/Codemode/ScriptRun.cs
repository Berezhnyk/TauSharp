using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Extensions.BuiltIn.Discovery;

namespace TauSharp.Extensions.BuiltIn.Codemode;

/// <summary>A call the script made, as shown in the tool's row.</summary>
sealed class CallRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Compact JSON of the arguments, truncated.</summary>
    public string Args { get; set; } = "";
    /// <summary><c>running</c>, <c>ok</c>, <c>error</c> or <c>cancelled</c>.</summary>
    public string Status { get; set; } = "running";
    public double? DurationMs { get; set; }
    public string? Error { get; set; }
    /// <summary>Cost in USD of a <c>models</c> call that reported usage.</summary>
    public double? Cost { get; set; }
}

sealed class CodemodeDetails
{
    public List<CallRow> Calls { get; set; } = [];
    /// <summary>File with the full output, when the output was truncated.</summary>
    public string? FullOutputPath { get; set; }
}

/// <summary>
/// Runs the script of one <c>codemode</c> call. A tool with an output schema resolves to its structured content, also for error results
/// that carry one; any other tool resolves to its text. Other failures reject with the tool's error text.
/// </summary>
sealed class ScriptRun(IExtensionApi tau, ToolInvocation call, IExtensionContext context)
{
    const int ArgsPreviewChars = 200, ErrorPreviewChars = 500, DefaultMaxOutputTokens = 10_000, CharsPerToken = 4, MissingToolList = 10;
    /// <summary>How long a script waits for a free worker, and a call or lookup for a pending namespace.</summary>
    static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);

    readonly Lock _lock = new();
    readonly CodemodeDetails _details = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly IReadOnlyList<PendingNamespace> _pending = tau.GetPendingNamespaces();
    Dictionary<string, ToolDefinition> _tools = [];
    bool _ended;

    // ---- Rows ----

    internal void Update(Action change)
    {
        // Partial results are published under the lock, so a late one cannot overtake a newer one or follow the final result.
        lock (_lock)
        {
            if (_ended) return;
            change();
            call.OnUpdate(new ToolResult { Details = Json.ToNode(_details) });
        }
    }

    internal CallRow StartRow(string id, string name, string args)
    {
        var row = new CallRow { Id = id, Name = name, Args = Js.Truncate(args, ArgsPreviewChars) };
        Update(() => _details.Calls.Add(row));
        return row;
    }

    internal void EndRow(CallRow row, Stopwatch time, string? error, bool cancelled = false, double? cost = null) => Update(() =>
    {
        row.DurationMs = time.Elapsed.TotalMilliseconds;
        row.Status = error is null ? "ok" : cancelled ? "cancelled" : "error";
        row.Error = error is null ? null : Js.Truncate(error, ErrorPreviewChars);
        row.Cost = cost;
    });

    // ---- Tool calls ----

    IEnumerable<ToolDefinition> Callable() => tau.GetAllTools().Where(CodemodeExtension.IsCallable).Select(t => t.Definition);
    IReadOnlyList<ToolDefinition> ToolsUnder(string ns) => Callable().Where(t => t.Name.StartsWith(ns + "__", StringComparison.Ordinal)).ToList();

    Task<string?> CallTool(string name, string? args, CancellationToken ct)
    {
        var row = StartRow($"{call.CallId}/?", name, args ?? "");
        return Task.Run(() => RunTool(row, _tools[name], args, ct), CancellationToken.None);
    }

    Task<string?> CallPending(string name, string? args, CancellationToken ct)
    {
        var row = StartRow($"{call.CallId}/?", name, args ?? "");
        var ns = Names.PendingNamespaceOf(name, _pending.Select(p => p.Namespace.Name))!;
        var entry = _pending.First(p => p.Namespace.Name == ns);
        return Task.Run(async () =>
        {
            var time = Stopwatch.StartNew();
            ToolDefinition tool;
            try
            {
                await WaitFor([entry], ct);
                tool = Names.FindNamed(ToolsUnder(ns), t => t.Name, name) ?? throw new InvalidOperationException(Unavailable(name, entry));
            }
            catch (Exception e) { EndRow(row, time, e.Message, ct.IsCancellationRequested); throw; }
            return await RunTool(row, tool, args, ct);
        }, CancellationToken.None);
    }

    async Task<string?> RunTool(CallRow row, ToolDefinition tool, string? args, CancellationToken ct)
    {
        var time = Stopwatch.StartNew();
        ToolResult result;
        try
        {
            var parsed = args is null ? [] : Js.Parse(args) as JsonObject ?? throw new ArgumentException($"Tool \"{tool.Name}\" takes one object with its arguments");
            result = await tau.CallToolAsync(tool.Name, parsed, call, ct);
        }
        catch (Exception e) { EndRow(row, time, e.Message, ct.IsCancellationRequested); throw; }
        var text = result.Content.PlainText();
        var error = result.IsError ? text.Length > 0 ? text : $"Tool \"{tool.Name}\" failed" : null;
        Update(() => row.Name = tool.Name);
        EndRow(row, time, error, ct.IsCancellationRequested);
        if (tool.OutputSchema is not null && result.StructuredContent is { } value) return Js.Stringify(value);
        return error is null ? Js.Quote(text) : throw new InvalidOperationException(error);
    }

    string Unavailable(string name, PendingNamespace entry)
    {
        var ns = entry.Namespace.Name;
        string why;
        if (!entry.Ready.IsCompleted) why = $"{ns} is still connecting after a minute";
        else if (!entry.Ready.IsCompletedSuccessfully) why = $"{ns} failed to connect: {entry.Ready.Exception?.InnerException?.Message ?? "cancelled"}";
        else
        {
            var tools = ToolsUnder(ns);
            why = tools.Count == 0 ? $"{ns} has no tools"
                : $"{ns} has no such tool. Its tools: {string.Join(", ", tools.Take(MissingToolList).Select(t => t.Name))}{(tools.Count > MissingToolList ? ", ..." : "")}";
        }
        return $"Tool \"{name}\" is not available: {why}";
    }

    /// <summary>Waits until the namespaces stopped being pending, a minute at most.</summary>
    static async Task WaitFor(IEnumerable<PendingNamespace> entries, CancellationToken ct)
    {
        var all = Task.WhenAll(entries.Select(e => e.Ready));
        if (all.IsCompleted) return;
        using var cancelDelay = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAny(all, Task.Delay(MaxWait, cancelDelay.Token));
        await cancelDelay.CancelAsync();
        ct.ThrowIfCancellationRequested();
    }

    // ---- Discovery ----

    IEnumerable<SandboxFunction> DiscoveryGlobals()
    {
        // Built on first use and again after a pending namespace settled, so scripts that look nothing up do not pay for it.
        (Catalog Catalog, int Settled)? cached = null;
        Catalog Current()
        {
            lock (_lock)
            {
                var settled = _pending.Count(p => p.Ready.IsCompleted);
                if (cached is { } c && c.Settled == settled) return c.Catalog;
                var tools = _tools.Values.Concat(_pending.SelectMany(p => ToolsUnder(p.Namespace.Name))).DistinctBy(t => t.Name).ToList();
                var namespaces = new Dictionary<string, CatalogNamespace>();
                foreach (var t in tools) if (t.Namespace is { } n) namespaces.TryAdd(n.Name, CodemodeExtension.ToCatalog(n));
                foreach (var p in _pending.Where(p => !p.Ready.IsCompleted))
                    namespaces[p.Namespace.Name] = (namespaces.GetValueOrDefault(p.Namespace.Name) ?? CodemodeExtension.ToCatalog(p.Namespace)) with { Pending = true };
                var catalog = new Catalog(tools.Select(CodemodeExtension.Declare).ToList(), [.. namespaces.Values]);
                cached = (catalog, settled);
                return catalog;
            }
        }
        return Catalog.Globals.Select(name => new SandboxFunction(name, "", (json, ct) => Task.Run(async () =>
        {
            var args = Js.Parse(json ?? "[]")!.AsArray();
            var named = Current().Named(name, args).Where(n => n.Pending).Select(n => n.Name).ToHashSet();
            await WaitFor(_pending.Where(p => named.Contains(p.Namespace.Name)), ct);
            return Current().Discover(name, args);
        }, CancellationToken.None), Spread: true));
    }

    // ---- Store ----

    /// <summary>The values of <c>load()</c>: the store entries on the current branch, applied from the root.</summary>
    static Dictionary<string, string> ReadStore(ISessionView session)
    {
        var store = new Dictionary<string, string>();
        foreach (var entry in session.GetBranch())
        {
            if (entry["type"].Str() != "custom" || entry["customType"].Str() != CodemodeExtension.StoreEntryType) continue;
            if (entry["data"].Get("set") is not JsonObject set || entry["data"].Get("delete") is not JsonArray deleted) continue;
            foreach (var key in deleted) if (key.Str() is { } k) store.Remove(k);
            foreach (var (key, value) in set) store[key] = Js.Stringify(value);
        }
        return store;
    }

    void SaveStore(IReadOnlyList<(string Key, string? Json)> writes)
    {
        if (writes.Count == 0) return;
        var set = new JsonObject();
        var deleted = new JsonArray();
        foreach (var (key, json) in writes) if (json is null) deleted.Add(key); else set[key] = Js.Parse(json);
        tau.AppendEntry(CodemodeExtension.StoreEntryType, new JsonObject { ["set"] = set, ["delete"] = deleted });
    }

    // ---- Run ----

    public async Task<ToolResult> ExecuteAsync(CancellationToken ct)
    {
        var source = ScriptSource.Parse(call.Arguments["code"].Str() ?? "");
        // Shows the script as running before its first call.
        Update(() => { });
        _tools = Callable().DistinctBy(t => t.Name).ToDictionary(t => t.Name);

        // The wait for a worker counts toward the script's deadline.
        TimeSpan? deadline = source.TimeoutMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null;
        var waited = Stopwatch.StartNew();
        string? refused = null;
        try
        {
            if (!await WorkerSlots.ReserveAsync(deadline < MaxWait ? deadline.Value : MaxWait, ct))
                refused = deadline <= MaxWait ? $"Script timed out: Execution timed out after {source.TimeoutMs} ms while waiting for a free codemode worker"
                    : $"No codemode worker became free within {MaxWait.TotalSeconds:0} seconds. All {WorkerSlots.Max} workers, shared by every session in this process, are held by other scripts. Retry after they finish.";
        }
        catch (OperationCanceledException) { refused = "Script aborted: Execution aborted"; }
        if (refused is not null) return Complete([new TextContent($"Script error:\n{refused}\n\nThe script did not start.")], false);

        // From here the sandbox releases the slot, when the script's thread has really ended.
        var models = new ScriptModels(this, call.CallId, context.Models);
        var result = await Sandbox.RunAsync(new SandboxRequest
        {
            Code = source.Code,
            Tools = _tools.Values.Select(t => new SandboxFunction(t.Name, Declarations.Sample(CodemodeExtension.Declare(t)), (args, token) => CallTool(t.Name, args, token))).ToList(),
            Globals = [.. DiscoveryGlobals(), .. models.Globals()],
            Store = ReadStore(context.Session),
            PendingNamespaces = _pending.Select(p => p.Namespace.Name).ToList(),
            ExecutePending = CallPending,
            Timeout = deadline,
            Elapsed = waited.Elapsed,
            OnExit = WorkerSlots.Release,
        }, ct);
        // Calls still running were cut off by the end of the script.
        lock (_lock)
        {
            _ended = true;
            foreach (var row in _details.Calls) if (row.Status == "running") row.Status = "cancelled";
        }

        var output = result.Output.ToList();
        if (result.Error is null)
        {
            SaveStore(result.Writes);
            if (result.Value is not null) output.Add(new(OutputKind.Text, Js.Parse(result.Value) is var v && v.Str() is { } s ? s : result.Value));
        }
        var items = Layout(output);
        if (result.Error is { } error) items.Add(new TextContent($"Script error:\n{DescribeError(error)}"));
        if (models.GeneratedImages is > 0 and var n && !items.Any(i => i is ImageContent))
            items.Add(new TextContent($"Note: models.generateImages() returned {n} image{(n == 1 ? "" : "s")} that the script did not show. Show each image block of result.output with image(block)."));
        // Paths are added after truncation, which moves images behind the text, so each stays next to its image and is never cut.
        items = Truncate(JoinText(items), source.MaxOutputTokens ?? DefaultMaxOutputTokens);
        return Complete(JoinText(SaveImages(items)), result.Error is null, models.Usage);
    }

    ToolResult Complete(List<ContentBlock> output, bool ok, Usage? usage = null)
    {
        lock (_lock) _ended = true;
        var header = $"{(ok ? "Script completed" : "Script failed")}\nWall time {_clock.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} seconds\nOutput:\n";
        return new() { Content = [new TextContent(header), .. output], Details = Json.ToNode(_details), Usage = usage, IsError = !ok };
    }

    string DescribeError(ScriptError e)
    {
        var head = e.Kind switch
        {
            ScriptErrorKind.Script => e.Stack ?? $"{e.Name ?? "Error"}: {e.Message}",
            ScriptErrorKind.Timeout => $"Script timed out: {e.Message}",
            ScriptErrorKind.Aborted => $"Script aborted: {e.Message}",
            _ => $"Script sandbox failed: {e.Message}",
        };
        var calls = _details.Calls.Count == 0 ? "No tool calls were made."
            : $"Tool calls made before the failure (they are not undone): {string.Join(", ", _details.Calls.Select(c => $"{c.Name} ({c.Status})"))}";
        return $"{head}\n\n{calls}";
    }

    // ---- Output ----

    /// <summary>Numbers text items when there are several, because providers join adjacent text blocks. Console lines follow in one block.</summary>
    static List<ContentBlock> Layout(IReadOnlyList<OutputItem> output)
    {
        var total = output.Count(o => o.Kind == OutputKind.Text);
        var items = new List<ContentBlock>();
        var index = 0;
        foreach (var o in output)
            if (o.Kind == OutputKind.Image) items.Add(new ImageContent(o.Data, o.MimeType!));
            else if (o.Kind == OutputKind.Text) items.Add(new TextContent(total > 1 ? $"==> text {++index}/{total} <==\n{o.Data}" : o.Data));
        var console = output.Where(o => o.Kind == OutputKind.Console).Select(o => o.Data).ToList();
        if (console.Count > 0) items.Add(new TextContent($"<console_output>\n{string.Join("\n", console)}\n</console_output>"));
        return items;
    }

    /// <summary>Joins adjacent text items, each starting on its own line.</summary>
    static List<ContentBlock> JoinText(List<ContentBlock> items)
    {
        var joined = new List<ContentBlock>();
        StringBuilder? text = null;
        void Flush() { if (text is not null) joined.Add(new TextContent(text.ToString())); text = null; }
        foreach (var item in items)
        {
            if (item is not TextContent t) { Flush(); joined.Add(item); continue; }
            text ??= new();
            if (text.Length > 0 && text[^1] != '\n') text.Append('\n');
            text.Append(t.Text);
        }
        Flush();
        return joined;
    }

    /// <summary>Applies the token budget: too much text keeps its start and end, and the whole goes to a file.</summary>
    List<ContentBlock> Truncate(List<ContentBlock> items, long maxTokens)
    {
        var combined = items.PlainText();
        var budget = maxTokens * CharsPerToken;
        if (combined.Length <= budget) return items;
        var head = (int)(budget / 2);
        var tail = (int)budget - head;
        static int Tokens(int chars) => (chars + CharsPerToken - 1) / CharsPerToken;
        var text = $"Warning: truncated output (original token count: {Tokens(combined.Length)})\nTotal output lines: {combined.AsSpan().Count('\n') + 1}\n\n"
            + $"{Js.Head(combined, head)}…{Tokens(combined.Length - (int)budget)} tokens truncated…{Js.Tail(combined, tail)}";
        try
        {
            _details.FullOutputPath = WriteFile(".txt", Encoding.UTF8.GetBytes(combined));
            text += $"\n\n[Full output: {_details.FullOutputPath} (read with offset/limit)]";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { text += $"\n\n[Could not save the full output: {e.Message}]"; }
        return [new TextContent(text), .. items.Where(i => i is ImageContent)];
    }

    /// <summary>Saves each image to a file and names it in front of the image, because the model cannot reach its bytes otherwise.</summary>
    static List<ContentBlock> SaveImages(List<ContentBlock> items)
    {
        var labels = new Dictionary<string, string>();
        var result = new List<ContentBlock>();
        foreach (var item in items)
        {
            if (item is ImageContent image)
            {
                if (!labels.TryGetValue(image.Data, out var label)) labels[image.Data] = label = Save(image);
                result.Add(new TextContent(label));
            }
            result.Add(item);
        }
        return result;

        static string Save(ImageContent image)
        {
            var bytes = Convert.FromBase64String(image.Data);
            var kind = $"{image.MimeType}, {Size(bytes.Length)}";
            var extension = image.MimeType switch { "image/png" => ".png", "image/jpeg" => ".jpg", "image/gif" => ".gif", _ => ".webp" };
            // A failed write must not discard the result of a script whose calls already ran.
            try { return $"[Image saved to {WriteFile(extension, bytes)} ({kind})]"; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"[Image ({kind}) could not be saved: {e.Message}]"; }
        }
        static string Size(int bytes) => bytes < 1024 ? $"{bytes}B"
            : bytes < 1 << 20 ? (bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture) + "KB" : (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture) + "MB";
    }

    /// <summary>Writes a new temporary file that only the user can read.</summary>
    static string WriteFile(string extension, byte[] data)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tausharp-codemode-{Guid.NewGuid():N}{extension}");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
        file.Write(data);
        return path;
    }
}
