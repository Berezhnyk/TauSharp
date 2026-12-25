using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.Extensions.BuiltIn.Discovery;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Interop;
using Jint.Runtime.Modules;

namespace TauSharp.Extensions.BuiltIn.Codemode;

/// <summary>
/// A function a script can call. Arguments and results are JSON text, and null means <c>undefined</c>. Calls start one after another
/// in the order the script makes them, so <paramref name="Execute"/> must return its task promptly. An exception rejects the
/// script's promise with its message.
/// </summary>
/// <param name="Spread">Globals only: pass all call arguments as an array instead of the first one.</param>
sealed record SandboxFunction(string Name, string Description, Func<string?, CancellationToken, Task<string?>> Execute, bool Spread = false);

enum OutputKind { Text, Console, Image }
/// <param name="Data">Text, or base64 image data.</param>
sealed record OutputItem(OutputKind Kind, string Data, string? MimeType = null);

enum ScriptErrorKind { /** <summary>The script threw or does not parse.</summary> */ Script, Timeout, Aborted, /** <summary>The engine failed.</summary> */ Sandbox }
sealed record ScriptError(ScriptErrorKind Kind, string Message, string? Name = null, string? Stack = null);

/// <param name="Value">JSON of the returned value; null for none.</param>
/// <param name="Writes">Keys the script stored, with their JSON or null for deleted keys. Only successful scripts report writes.</param>
sealed record ScriptResult(ScriptError? Error, IReadOnlyList<OutputItem> Output, string? Value, IReadOnlyList<(string Key, string? Json)> Writes);

sealed record SandboxRequest
{
    public required string Code { get; init; }
    public IReadOnlyList<SandboxFunction> Tools { get; init; } = [];
    public IReadOnlyList<SandboxFunction> Globals { get; init; } = [];
    /// <summary>JSON values the script reads with <c>load()</c>.</summary>
    public IReadOnlyDictionary<string, string> Store { get; init; } = new Dictionary<string, string>();
    /// <summary>Namespaces whose tools may arrive while the script runs. Calls to them go to <see cref="ExecutePending"/>.</summary>
    public IReadOnlyList<string> PendingNamespaces { get; init; } = [];
    public Func<string, string?, CancellationToken, Task<string?>>? ExecutePending { get; init; }
    public TimeSpan? Timeout { get; init; }
    /// <summary>The part of <see cref="Timeout"/> that passed before the start, for example while waiting for a worker.</summary>
    public TimeSpan Elapsed { get; init; }
    public long MemoryLimitBytes { get; init; } = 512L << 20;
    /// <summary>Called once when the script's thread has really ended, which can be after the result is there.</summary>
    public Action? OnExit { get; init; }
}

/// <summary>
/// Runs one script in its own JavaScript engine on its own thread. The script reaches the host only through the functions it is
/// given: the engine has no access to .NET types, files, network or timers. The first of completion, failure, deadline and
/// cancellation decides the result; the thread is then asked to stop.
/// </summary>
sealed class Sandbox
{
    // Deep enough for JSON of Js.MaxDepth and for a few thousand nested script calls.
    const int StackBytes = 64 << 20;
    const string ScriptName = "codemode.js";

    static readonly Lazy<Prepared<Acornima.Ast.Script>> Prelude = new(() =>
    {
        using var s = typeof(Sandbox).Assembly.GetManifestResourceStream("codemode-prelude.js")!;
        return Engine.PrepareScript(new StreamReader(s).ReadToEnd(), "codemode-prelude.js");
    });

    // Built-ins that recurse in native code, or allocate without running script code, cannot be interrupted. These wrappers bound
    // them before they start. They run before the prelude, which freezes them.
    static readonly Lazy<Prepared<Acornima.Ast.Script>> Guards = new(() => Engine.PrepareScript("""
        (function (measure, maxChars, encode, decode) {
            "use strict";
            for (const [name, run] of [["btoa", encode], ["atob", decode]]) {
                const convert = { [name](text) {
                    const result = run(String(text));
                    if (result === undefined) throw new TypeError(name === "btoa" ? "String contains an invalid character" : "The string is not valid base64");
                    return result;
                } }[name];
                Object.defineProperty(globalThis, name, { value: convert, writable: true, enumerable: false, configurable: true });
            }
            const check = (value) => {
                const problem = measure(value);
                if (problem !== undefined) throw new RangeError(problem);
            };
            const define = (object, name, make) => {
                const original = object[name];
                Object.defineProperty(object, name, { value: { [name]: make(original) }[name], writable: true, enumerable: false, configurable: true });
            };
            const call = Function.prototype.call;
            const apply = (fn, self, ...args) => call.call(fn, self, ...args);
            define(JSON, "stringify", (original) => function (value, replacer, space) { check(value); return original(value, replacer, space); });
            for (const name of ["join", "toString", "toLocaleString"]) {
                define(Array.prototype, name, (original) => function (...args) { check(this); return apply(original, this, ...args); });
            }
            define(Array.prototype, "flat", (original) => function (depth = 1) { check(this); return apply(original, this, depth); });
            define(String.prototype, "repeat", (original) => function (count) {
                if (String(this).length * count > maxChars) throw new RangeError("Invalid string length");
                return apply(original, this, count);
            });
            for (const name of ["padStart", "padEnd"]) {
                define(String.prototype, name, (original) => function (length, fill) {
                    if (length > maxChars) throw new RangeError("Invalid string length");
                    return fill === undefined ? apply(original, this, length) : apply(original, this, length, fill);
                });
            }
        })
        """, "codemode-prelude.js"));

    sealed class StoppedException : Exception;
    sealed class OutOfMemory : Exception;

    /// <summary>
    /// Polled by the engine while script code runs. Ends the script when asked, or when it holds more memory than allowed.
    /// </summary>
    /// <remarks>
    /// .NET only measures the heap of the whole process, which other sessions share. So the script is blamed for heap growth only as
    /// far as allocations of other threads cannot explain it. That never blames a script for others' memory, but can miss a script
    /// while others allocate a lot. As a last resort, a script that allocated more than its limit ends when the process fills half of
    /// the available memory.
    /// </remarks>
    sealed class Watchdog : Constraint
    {
        readonly Sandbox _owner;
        readonly long _limit, _startAllocated, _startHeap;
        /// <summary>What the script holds at least, as of the last measurement.</summary>
        long _held;
        long _heap, _others, _checkAt;
        int _polls;

        /// <summary>Must be created on the script's thread.</summary>
        public Watchdog(Sandbox owner, long limit)
        {
            (_owner, _limit) = (owner, limit);
            _startAllocated = GC.GetAllocatedBytesForCurrentThread();
            _checkAt = _startAllocated + limit;
            _others = OtherThreads();
            _startHeap = _heap = GC.GetTotalMemory(false);
        }

        static long OtherThreads() => GC.GetTotalAllocatedBytes(precise: true) - GC.GetAllocatedBytesForCurrentThread();

        public override void Reset() { }
        public override void Check()
        {
            if (_owner._stop) throw new StoppedException();
            if ((++_polls & 15) != 0) return;
            // A script that allocated less than its limit cannot hold more.
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            if (allocated < _checkAt) return;
            _checkAt = allocated + _limit / 8;
            if (GC.GetTotalMemory(false) - _startHeap > _limit) Measure();
        }

        void Measure()
        {
            // Allocations of others during the measurement count for both the window that ends and the one that starts.
            var before = OtherThreads();
            GC.Collect();
            var heap = GC.GetTotalMemory(false);
            _held = Math.Max(0, _held + (heap - _heap) - (OtherThreads() - _others));
            (_heap, _others) = (heap, before);
            if (_held > _limit || heap - _startHeap > _limit && heap > GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2) throw new OutOfMemory();
        }
    }

    /// <summary>Makes <c>import()</c> reject instead of ending the script.</summary>
    sealed class NoModules : IModuleLoader
    {
        public ResolvedSpecifier Resolve(string? referencingModuleLocation, ModuleRequest request) => new(request, request.Specifier, null, SpecifierType.Bare);
        // Only a JavaScript error rejects; other exceptions would end the script.
        public Jint.Runtime.Modules.Module LoadModule(Engine engine, ResolvedSpecifier resolved) =>
            throw new JavaScriptException(engine.Intrinsics.TypeError, $"Cannot import \"{resolved.Key}\": modules are not available in scripts");
    }

    readonly SandboxRequest _request;
    readonly Dictionary<string, SandboxFunction> _tools, _globals;
    readonly TaskCompletionSource<ScriptResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenSource _calls = new();
    readonly BlockingCollection<(int Id, bool Ok, string? Payload)> _replies = [];
    readonly System.Threading.Channels.Channel<Action> _starts = System.Threading.Channels.Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    readonly Lock _lock = new();
    readonly List<OutputItem> _output = [];
    volatile bool _stop;
    bool _finished;

    Sandbox(SandboxRequest request)
    {
        _request = request;
        _tools = request.Tools.ToDictionary(t => t.Name);
        _globals = request.Globals.ToDictionary(t => t.Name);
    }

    /// <summary>Never throws for script failures. <paramref name="request"/>'s code is an async function body.</summary>
    public static async Task<ScriptResult> RunAsync(SandboxRequest request, CancellationToken ct)
    {
        var sandbox = new Sandbox(request);
        try { sandbox.Start(); }
        catch { request.OnExit?.Invoke(); throw; }
        await using var abort = ct.Register(() => sandbox.Finish(new(ScriptErrorKind.Aborted, "Execution aborted")));
        using var timer = request.Timeout is { } limit
            ? new Timer(_ => sandbox.Finish(new(ScriptErrorKind.Timeout, $"Execution timed out after {limit.TotalMilliseconds:0} ms")), null, limit - request.Elapsed is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero, System.Threading.Timeout.InfiniteTimeSpan) : null;
        return await sandbox._result.Task.ConfigureAwait(false);
    }

    void Start()
    {
        new Thread(Run, StackBytes) { IsBackground = true, Name = "codemode" }.Start();
        _ = Task.Run(async () => { await foreach (var start in _starts.Reader.ReadAllAsync().ConfigureAwait(false)) start(); });
    }

    void Finish(ScriptError? error, string? value = null, IReadOnlyList<(string, string?)>? writes = null)
    {
        lock (_lock)
        {
            if (_finished) return;
            _finished = _stop = true;
        }
        _starts.Writer.TryComplete();
        _replies.CompleteAdding();
        _result.TrySetResult(new(error, _output, value, error is null ? writes ?? [] : []));
        // Outside the caller's stack: cancellation callbacks of tools must not run on the script's thread.
        _ = Task.Run(_calls.Cancel);
    }

    // ---- Engine thread ----

    void Run()
    {
        try { RunScript(); }
        catch (StoppedException) { }
        catch (Exception e) when (e is OutOfMemory or OutOfMemoryException or InsufficientExecutionStackException) { Finish(new(ScriptErrorKind.Script, "out of memory", "InternalError", "InternalError: out of memory")); }
        // Limits of the engine that the script cannot catch: array size and nesting of the source.
        catch (JintException e) { Finish(new(ScriptErrorKind.Script, e.Message, "RangeError", $"RangeError: {e.Message}")); }
        catch (Exception e) { Finish(new(ScriptErrorKind.Sandbox, e.Message)); }
        finally { _request.OnExit?.Invoke(); }
        Finish(new(ScriptErrorKind.Sandbox, "The script ended without a result"));
    }

    void RunScript()
    {
        // The prefix shares the first line with the script, so reported line numbers match the script as written.
        var source = $"(async () => {{{_request.Code}\n}})";
        var engine = new Engine(o =>
        {
            o.Constraint(new Watchdog(this, _request.MemoryLimitBytes));
            o.Constraints.StackOverflowGuard = true;
            o.Constraints.MaxArraySize = 16_000_000;
            o.Constraints.RegexTimeout = TimeSpan.FromSeconds(5);
            o.Json.MaxParseDepth = Js.MaxDepth;
            o.EnableModules(new NoModules());
            var native = o.Host.FunctionToStringHandler;
            o.Host.FunctionToStringHandler = (function, node) => node.Location.SourceFile == ScriptName ? source[node.Start..node.End] : native(function, node);
        });
        engine.Invoke(engine.Evaluate(Guards.Value), new ClrFunction(engine, "measure", (_, a) => DepthGuard.Problem(a.At(0)) is { } problem ? problem : JsValue.Undefined), DepthGuard.MaxChars,
            new ClrFunction(engine, "encode", (_, a) => a.At(0).AsString() is var text && text.All(c => c <= 0xFF) ? Convert.ToBase64String(Encoding.Latin1.GetBytes(text)) : JsValue.Undefined),
            new ClrFunction(engine, "decode", (_, a) => Decode(a.At(0).AsString()) is { } text ? text : JsValue.Undefined));
        var tools = new JsonArray(_request.Tools.Select(t => (JsonNode)new JsonObject { ["name"] = t.Name, ["jsName"] = Names.ToIdentifier(t.Name), ["description"] = t.Description }).ToArray());
        var globals = new JsonArray(_request.Globals.Select(g => (JsonNode)new JsonObject { ["name"] = g.Name, ["spread"] = g.Spread }).ToArray());
        var store = new JsonObject(_request.Store.Select(s => KeyValuePair.Create(s.Key, (JsonNode?)s.Value)));
        var pending = new JsonArray(_request.PendingNamespaces.Select(n => (JsonNode)n!).ToArray());
        var api = engine.Invoke(engine.Evaluate(Prelude.Value), new ClrFunction(engine, "bridge", (_, a) => { Bridge(a); return JsValue.Undefined; }),
            Js.Stringify(tools), Js.Stringify(globals), Js.Stringify(store), Js.Stringify(pending)).AsObject();
        JsValue settle = api.Get("settle"), stalled = api.Get("stalled");

        JsValue script;
        try { script = engine.Evaluate(source, ScriptName); }
        catch (JavaScriptException e) { Finish(new(ScriptErrorKind.Script, e.Message, "SyntaxError", $"SyntaxError: {e.Message}")); return; }
        Invoke(engine, api, api.Get("run"), script);
        Invoke(engine, api, stalled);

        foreach (var (id, ok, payload) in _replies.GetConsumingEnumerable())
        {
            Invoke(engine, api, settle, id, ok, payload is null ? JsValue.Undefined : payload);
            Invoke(engine, api, stalled);
        }
    }

    /// <summary>Base64 with whitespace and missing padding allowed, as in browsers.</summary>
    static string? Decode(string text)
    {
        text = string.Concat(text.Where(c => c is not (' ' or '\t' or '\n' or '\f' or '\r')));
        if (text.Length % 4 is 2 or 3) text = text.PadRight((text.Length + 3) / 4 * 4, '=');
        try { return Encoding.Latin1.GetString(Convert.FromBase64String(text)); } catch (FormatException) { return null; }
    }

    static void Invoke(Engine engine, ObjectInstance api, JsValue function, params object[] args)
    {
        engine.Invoke(function, api, args);
        engine.Advanced.ProcessTasks();
    }

    /// <summary>Called by the prelude with primitives only.</summary>
    void Bridge(JsValue[] a)
    {
        static string? Text(JsValue v) => v.IsUndefined() ? null : v.AsString();
        switch (a.At(0).AsString())
        {
            case "output":
                var kind = a.At(1).AsString() switch { "image" => OutputKind.Image, "console" => OutputKind.Console, _ => OutputKind.Text };
                lock (_lock) if (!_finished) _output.Add(new(kind, a.At(2).AsString(), Text(a.At(3))));
                break;
            case "done" when a.At(1).AsBoolean():
                var writes = Js.Parse(a.At(3).AsString())!.AsArray().Select(w => (w![0].Str()!, w.AsArray().Count > 1 ? w[1].Str() : null)).ToList();
                Finish(null, Text(a.At(2)), writes);
                break;
            case "done":
                var error = Js.Parse(a.At(2).AsString());
                Finish(new(ScriptErrorKind.Script, error.Get("message").Str() ?? "", error.Get("name").Str(), error.Get("stack").Str()));
                break;
            case var target:
                int id = (int)a.At(1).AsNumber();
                string name = a.At(2).AsString();
                var args = Text(a.At(3));
                _starts.Writer.TryWrite(() => _ = CallAsync(target == "call", id, name, args));
                break;
        }
    }

    // ---- Host side of a call ----

    async Task CallAsync(bool tool, int id, string name, string? args)
    {
        (int, bool, string?) reply;
        try
        {
            string? value;
            if ((tool ? _tools : _globals).GetValueOrDefault(name) is { } function) value = await function.Execute(args, _calls.Token).ConfigureAwait(false);
            else if (tool && _request.ExecutePending is { } late && Names.PendingNamespaceOf(name, _request.PendingNamespaces) is not null) value = await late(name, args, _calls.Token).ConfigureAwait(false);
            else throw new InvalidOperationException($"Unknown {(tool ? "tool" : "global")} \"{name}\"");
            reply = (id, true, value);
        }
        catch (Exception e) { reply = (id, false, e.Message); }
        try { _replies.Add(reply); }
        catch (InvalidOperationException) { /* the script has ended */ }
    }
}

/// <summary>
/// Measures a value before native code walks it. Nesting that would overflow the stack, and shared references that would expand to
/// more text than <see cref="MaxChars"/>, are refused.
/// </summary>
static class DepthGuard
{
    public const int MaxChars = 64 << 20;

    sealed class Frame(ObjectInstance value, List<JsValue> children) { public ObjectInstance Value => value; public List<JsValue> Children => children; public int Next; public int Height; public double Size = 2; }

    public static string? Problem(JsValue root)
    {
        if (root is not ObjectInstance o) return null;
        // Null while a value is on the current path: a cycle, which the built-ins detect themselves.
        var done = new Dictionary<ObjectInstance, (int Height, double Size)?>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<Frame>();
        done[o] = null;
        stack.Push(new(o, Children(o)));
        while (stack.TryPeek(out var frame))
        {
            if (frame.Next == frame.Children.Count)
            {
                stack.Pop();
                var result = (frame.Height + 1, frame.Size);
                done[frame.Value] = result;
                if (result.Item1 > Js.MaxDepth) return "Value is nested too deeply";
                if (result.Size > MaxChars) return "Invalid string length";
                if (stack.TryPeek(out var parent)) Add(parent, result);
                continue;
            }
            var child = frame.Children[frame.Next++];
            if (child is not ObjectInstance next) { frame.Size += child is JsString s ? s.Length + 3 : 4; continue; }
            if (done.TryGetValue(next, out var known)) { if (known is { } k) Add(frame, k); continue; }
            if (stack.Count > Js.MaxDepth) return "Value is nested too deeply";
            done[next] = null;
            stack.Push(new(next, Children(next)));
        }
        return null;

        static void Add(Frame frame, (int Height, double Size) child) { frame.Height = Math.Max(frame.Height, child.Height); frame.Size += child.Size + 1; }
    }

    // Accessors and proxies run script code when read, which the engine's own stack guard covers.
    static List<JsValue> Children(ObjectInstance o)
    {
        var values = new List<JsValue>();
        if (o is JsArray array)
        {
            for (uint i = 0; i < array.Length; i++) values.Add(array[i]);
            return values;
        }
        // Jint's proxy class is internal.
        if (o is Jint.Native.Function.Function || o.GetType().Name == "JsProxy") return values;
        foreach (var (_, property) in o.GetOwnProperties())
            if (property.Get is null && property.Set is null && property.Value is { } value) values.Add(value);
        return values;
    }
}
