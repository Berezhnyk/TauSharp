using System.Diagnostics;
using TauSharp.Extensions.BuiltIn.Codemode;

namespace TauSharp.Extensions.BuiltIn.Tests;

/// <summary>
/// The sandbox measures its memory limit on the heap of the whole process. These tests fill that heap on purpose, so they run
/// while no other test does; otherwise they end the scripts of the others with "out of memory".
/// </summary>
[CollectionDefinition(nameof(SandboxTests), DisableParallelization = true)]
public class SandboxCollection;

[Collection(nameof(SandboxTests))]
public class SandboxTests
{
    static Task<ScriptResult> Run(string code, double seconds = 20, CancellationToken ct = default, params SandboxFunction[] tools) =>
        Sandbox.RunAsync(new SandboxRequest { Code = code, Timeout = TimeSpan.FromSeconds(seconds), Tools = tools }, ct);

    [Theory]
    [InlineData("while (true) {}")]
    [InlineData("for (;;);")]
    [InlineData("while (true) await null")]
    [InlineData("[1, 2].sort(function f() { while (true); })")]
    [InlineData("try { while (true) {} } catch {} finally { while (true) {} }")]
    [InlineData("const g = (function* () { while (true) yield 1; })(); for (const x of g);")]
    [InlineData("const o = { get a() { while (true); } }; JSON.stringify(o)")]
    [InlineData("const f = () => Promise.resolve().then(f); await f()")]
    public async Task StopsEndlessScripts(string code)
    {
        var exited = new TaskCompletionSource();
        var time = Stopwatch.StartNew();
        var result = await Sandbox.RunAsync(new SandboxRequest { Code = code, Timeout = TimeSpan.FromMilliseconds(500), OnExit = exited.SetResult }, default);
        Assert.Equal(ScriptErrorKind.Timeout, result.Error?.Kind);
        Assert.InRange(time.ElapsedMilliseconds, 0, 5000);
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // Each of these would end the whole process if native code recursed or allocated without a limit.
    [Theory]
    [InlineData("let a = []; for (let i = 0; i < 100000; i++) a = [a]; return JSON.stringify(a).length", "RangeError")]
    [InlineData("let a = {}; for (let i = 0; i < 100000; i++) a = { a }; return a", "RangeError")]
    [InlineData("let a = []; for (let i = 0; i < 100000; i++) a = [a]; return String(a)", "RangeError")]
    [InlineData("let a = []; for (let i = 0; i < 100000; i++) a = [a]; return `${a}`", "RangeError")]
    [InlineData("let a = []; for (let i = 0; i < 100000; i++) a = [a]; return a.flat(Infinity).length", "RangeError")]
    [InlineData("let a = []; for (let i = 0; i < 100000; i++) a = [a]; return a.join()", "RangeError")]
    [InlineData("let a = []; for (let i = 0; i < 100000; i++) a = [a]; return [a] + ''", "RangeError")]
    [InlineData("let a = []; for (let i = 0; i < 100000; i++) a = [a]; return a.toLocaleString()", "RangeError")]
    [InlineData("let a = []; for (let i = 0; i < 100000; i++) a = [a]; return structuredClone(a)", "ReferenceError")]
    [InlineData("return JSON.parse('['.repeat(100000) + ']'.repeat(100000))", "SyntaxError|RangeError")]
    [InlineData("return eval('('.repeat(100000) + ')'.repeat(100000))", "SyntaxError|RangeError|InternalError")]
    [InlineData("return new RegExp('('.repeat(100000) + ')'.repeat(100000)).test('a')", "SyntaxError|RangeError|InternalError|")]
    [InlineData("return eval('1' + '+1'.repeat(200000))", "SyntaxError|RangeError|InternalError|")]
    [InlineData("let f = () => 1; for (let i = 0; i < 100000; i++) f = f.bind(null); return f()", "RangeError|InternalError|")]
    [InlineData("let p = {}; for (let i = 0; i < 100000; i++) p = new Proxy(p, {}); return p.x", "RangeError|InternalError|")]
    [InlineData("let p = {}; for (let i = 0; i < 100000; i++) p = Object.create(p); return p.x", "RangeError|InternalError|")]
    [InlineData("const o = { toString() { return String(o); } }; return String(o)", "RangeError")]
    [InlineData("const o = { toJSON() { return JSON.stringify(o); } }; return JSON.stringify(o)", "RangeError")]
    [InlineData("const p = new Proxy({}, { get(t, k, r) { return r[k]; } }); return p.x", "RangeError")]
    [InlineData("const f = async () => { await f(); }; await f()", "RangeError")]
    [InlineData("class A { constructor() { new A(); } } new A()", "RangeError")]
    [InlineData("return 'x'.repeat(2 ** 30)", "RangeError")]
    [InlineData("return 'x'.padEnd(2 ** 30).length", "RangeError")]
    [InlineData("return new Array(2 ** 31).fill(0).length", "RangeError")]
    [InlineData("return new ArrayBuffer(2 ** 40)", "RangeError")]
    public async Task SurvivesDeepAndHugeValues(string code, string errors)
    {
        var result = await Run(code);
        Assert.True(result.Error is null ? errors.EndsWith('|') : result.Error.Kind == ScriptErrorKind.Script && errors.Split('|').Contains(result.Error.Name), $"{result.Error}, value {result.Value}");
    }

    [Theory]
    [InlineData("const a = []; for (;;) a.push('x'.repeat(100000) + a.length)")]
    [InlineData("const a = []; for (;;) a.push({ a: 1, b: [1, 2, 3] })")]
    [InlineData("let s = 'x'; for (;;) s += s + 'y'")]
    [InlineData("const a = []; for (;;) a.push(new Uint8Array(10000000))")]
    public async Task EndsScriptsThatUseTooMuchMemory(string code)
    {
        var result = await Sandbox.RunAsync(new SandboxRequest { Code = code, Timeout = TimeSpan.FromSeconds(50), MemoryLimitBytes = 128 << 20 }, default);
        Assert.Contains(result.Error?.Name, new[] { "InternalError", "RangeError" });
    }

    // Several sessions share one process, so what others hold or allocate must not count for a script.
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "for (;;) kept.push('y'.repeat(100000) + kept.length);")]
    public async Task BlamesScriptsOnlyForTheirOwnMemory(bool busy, string leak)
    {
        const long limit = 128 << 20;
        // Garbage of earlier tests would hide the growth.
        GC.Collect();
        var held = new List<byte[]>();
        using var end = new CancellationTokenSource();
        var other = Task.CompletedTask;
        var grow = new SandboxFunction("grow", "", (_, _) =>
        {
            for (var i = 0; i < 300; i++) held.Add(new byte[1 << 20]);
            if (busy) other = Task.Run(async () => { while (!end.IsCancellationRequested) { lock (held) held.Add(new byte[1 << 20]); _ = new byte[4 << 20]; await Task.Delay(5); } });
            return Task.FromResult<string?>(null);
        });
        var code = $"const kept = []; await tools.grow(); let n = 0; for (let i = 0; i < 5000; i++) n += ('x'.repeat(100000) + i).length; {leak} return n > 0;";
        var result = await Sandbox.RunAsync(new SandboxRequest { Code = code, Timeout = TimeSpan.FromSeconds(50), MemoryLimitBytes = limit, Tools = [grow] }, default);
        await end.CancelAsync();
        await other;
        Assert.True(held.Count >= 300);
        if (leak.Length == 0) Assert.True(result.Value == "true", result.ToString());
        else Assert.Equal("InternalError", result.Error?.Name);
    }

    [Fact]
    public async Task EndsRegularExpressionsThatBacktrackForever()
    {
        var result = await Run("return /^(a+)+$/.test('a'.repeat(40) + 'b')");
        Assert.True(result.Error is not null || result.Value == "false", result.ToString());
    }

    [Theory]
    [InlineData("return typeof System + typeof TauSharp + typeof importNamespace", "\"undefinedundefinedundefined\"")]
    [InlineData("try { await import('node:fs'); return 'imported'; } catch { return 'refused'; }", "\"refused\"")]
    [InlineData("return typeof (class {}).GetType + typeof 'x'.GetType + typeof tools.GetType", null)]
    [InlineData("return [typeof tools.echo.constructor('return this')().System, typeof text.Target, typeof Object.getPrototypeOf(text).Engine]", "[\"undefined\",\"undefined\",\"undefined\"]")]
    public async Task HasNoWayToTheHost(string code, string? value)
    {
        var result = await Run(code, tools: new SandboxFunction("echo", "", (a, _) => Task.FromResult(a)));
        if (value is null) Assert.Contains("tools.GetType does not exist", result.Error?.Message);
        else Assert.True(value == result.Value, result.ToString());
    }

    [Fact]
    public async Task ReportsLinesOfTheScript()
    {
        var syntax = (await Run("const a = 1;\nconst b = ;\nreturn a")).Error!;
        Assert.Equal("SyntaxError", syntax.Name);
        Assert.Contains("2", syntax.Stack);
        var thrown = await Run("console.log(new Error('inner'));\nthrow new RangeError('outer')");
        Assert.Matches(@"^RangeError: outer\n {4}at .*codemode\.js:2", thrown.Error!.Stack);
        Assert.Matches(@"^Error: inner\n {4}at .*codemode\.js:1", thrown.Output[0].Data);
        Assert.DoesNotContain("prelude", thrown.Error.Stack + thrown.Output[0].Data);
    }

    [Fact]
    public async Task CancelsCallsWhenTheScriptEnds()
    {
        foreach (var how in new[] { "return", "abort", "timeout" })
        {
            var started = new TaskCompletionSource();
            var cancelled = new TaskCompletionSource();
            var hang = new SandboxFunction("hang", "", async (_, ct) => { ct.Register(cancelled.SetResult); started.SetResult(); await Task.Delay(-1, ct); return null; });
            using var abort = new CancellationTokenSource();
            var run = Run(how == "return" ? "tools.hang(); return 'early'" : "await tools.hang(); return 'never'", how == "timeout" ? 1 : 20, abort.Token, hang);
            await started.Task;
            if (how == "abort") await abort.CancelAsync();
            var result = await run;
            Assert.Equal(how switch { "return" => null, "abort" => ScriptErrorKind.Aborted, _ => ScriptErrorKind.Timeout }, result.Error?.Kind);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RunsScriptsSideBySide()
    {
        var results = await Task.WhenAll(Run("globalThis.shared = 'a'; await null; return globalThis.shared"), Run("globalThis.shared = 'b'; await null; return globalThis.shared"), Run("return typeof globalThis.shared"));
        Assert.Equal(["\"a\"", "\"b\"", "\"undefined\""], results.Select(r => r.Value));
    }

    [Fact]
    public async Task StartsCallsInOrderAndRunsThemTogether()
    {
        var order = new List<string?>();
        int running = 0, most = 0;
        var slow = new SandboxFunction("slow", "", async (a, _) => { order.Add(a); most = Math.Max(most, Interlocked.Increment(ref running)); await Task.Delay(100); Interlocked.Decrement(ref running); return a; });
        var result = await Run("return await Promise.all([...Array(20).keys()].map((i) => tools.slow(i)))", tools: slow);
        Assert.Equal(Enumerable.Range(0, 20).Select(i => (string?)i.ToString()), order);
        Assert.Equal(20, most);
        Assert.StartsWith("[0,1,2", result.Value);
    }
}
