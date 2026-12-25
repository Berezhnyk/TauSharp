using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Extensions.BuiltIn.Codemode;
using TauSharp.Extensions.BuiltIn.Discovery;

namespace TauSharp.Extensions.BuiltIn.Tests;

/// <summary>Codemode and tool_search as the host sees them. One class, because all scripts of a process share two workers.</summary>
public class ExtensionTests
{
    static readonly ToolNamespace GitHub = new("mcp__github", "GitHub server", "Repositories are owner/name.");

    static async Task<Host> NewHost(params ToolDefinition[] tools)
    {
        var host = new Host();
        foreach (var t in tools) host.Add(t);
        await new CodemodeExtension().InitializeAsync(host.Api);
        await new ToolSearchExtension().InitializeAsync(host.Api);
        return host;
    }

    static async Task<ToolResult> Run(Host host, string code, List<ToolResult>? updates = null, CancellationToken ct = default) =>
        await host.Tools["codemode"].Execute(new("call", new() { ["code"] = code }, r => updates?.Add(r)), host.Context, ct);

    /// <summary>The text without the header.</summary>
    static string Output(ToolResult r) => string.Join("\n", r.Content.OfType<TextContent>().Select(t => t.Text)).Split("Output:\n", 2)[^1].Trim();
    static CodemodeDetails Details(ToolResult r) => Json.FromNode<CodemodeDetails>(r.Details)!;

    static ToolDefinition[] Samples() =>
    [
        Host.Tool("read", a => ToolResult.Text("file " + a["path"].Str()), "Read a file.", S.Object(("path", S.String(), true)), guidelines: ["Prefer read."]),
        Host.Tool("bash", a => new() { Content = [new TextContent("failed")], StructuredContent = new JsonObject { ["output"] = "out", ["exitCode"] = 3 }, IsError = true }, "Run.", output: S.Object(("output", S.String(), true), ("exitCode", S.Number(), true))),
        Host.Tool("broken", _ => throw new InvalidOperationException("disk on fire")),
        Host.Tool("mcp__github__list-issues", _ => ToolResult.Text("issues"), "List issues of a repository.", exposure: ToolExposure.Codemode, ns: GitHub),
        Host.Tool("mcp__github__merge", _ => ToolResult.Text("merged"), "Merge a pull request.", exposure: ToolExposure.Deferred, ns: GitHub),
        Host.Tool("secret", _ => ToolResult.Text("no"), exposure: ToolExposure.Hidden),
    ];

    [Fact]
    public async Task ScriptsCallToolsAndGetTheirResults()
    {
        var host = await NewHost(Samples());
        var updates = new List<ToolResult>();
        var result = await Run(host, """
            const errors = [];
            for (const run of [() => tools.broken(), () => tools.read("x")]) try { await run(); } catch (e) { errors.push(e.message); }
            text(await tools.read({ path: "a" }));
            console.log("log");
            return { bash: await tools.bash({}), errors, mcp: await tools.mcp__github.list_issues(), merged: await tools.mcp__github__merge(), hidden: "secret" in tools, self: "codemode" in tools, search: "tool_search" in tools };
            """, updates);
        Assert.False(result.IsError);
        Assert.Matches(@"^Script completed\nWall time \d+\.\d seconds\nOutput:\n", ((TextContent)result.Content[0]).Text);
        var output = Output(result);
        Assert.Contains("==> text 1/2 <==\nfile a\n==> text 2/2 <==\n{\"bash\":{\"output\":\"out\",\"exitCode\":3},\"errors\":[\"disk on fire\",\"Tool \\\"read\\\" takes one object with its arguments\"],\"mcp\":\"issues\",\"merged\":\"merged\",\"hidden\":false,\"self\":false,\"search\":false}", output);
        Assert.EndsWith("<console_output>\nlog\n</console_output>", output);
        Assert.Equal(["broken:error", "read:error", "read:ok", "bash:error", "mcp__github__list-issues:ok", "mcp__github__merge:ok"], Details(result).Calls.Select(c => $"{c.Name}:{c.Status}"));
        Assert.True(updates.Count > 6);
    }

    [Fact]
    public async Task FailuresNameTheCallsAlreadyMade()
    {
        var host = await NewHost(Samples());
        var result = await Run(host, "text('partial');\nawait tools.read({ path: 'a' });\nthrow new Error('boom');");
        Assert.True(result.IsError);
        Assert.Matches(@"^partial\nScript error:\nError: boom\n {4}at .*codemode\.js:3[^\n]*\n\nTool calls made before the failure \(they are not undone\): read \(ok\)$", Output(result));
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => Run(host, "// @options: {\"x\": 1}\n1"));
        Assert.Contains("@options only supports", thrown.Message);
        Assert.Contains("Script timed out: Execution timed out after 200 ms", Output(await Run(host, "// @options: {\"timeout_ms\": 200}\nwhile (true);")));
    }

    [Fact]
    public async Task StoreLastsAcrossScripts()
    {
        var host = await NewHost();
        await Run(host, "store('a', { n: 1 }); store('b', 2);");
        await Run(host, "store('b', undefined); store('c', 'x'); throw new Error('rolled back');");
        Assert.Single(host.Entries);
        await Run(host, "store('b', undefined);");
        Assert.Equal("[{\"n\":1},null,null]", Output(await Run(host, "return [load('a'), load('b'), load('c')]")));
    }

    [Fact]
    public async Task LongOutputGoesToAFile()
    {
        var host = await NewHost();
        var result = await Run(host, "// @options: {\"max_output_tokens\": 10}\nreturn 'a'.repeat(100) + 'b'.repeat(100)");
        var path = Details(result).FullOutputPath!;
        Assert.Equal($"Warning: truncated output (original token count: 50)\nTotal output lines: 1\n\n{new string('a', 20)}…40 tokens truncated…{new string('b', 20)}\n\n[Full output: {path} (read with offset/limit)]", Output(result));
        Assert.Equal(200, new FileInfo(path).Length);
        File.Delete(path);
    }

    [Fact]
    public async Task ImagesAreShownAndSaved()
    {
        var host = await NewHost();
        var result = await Run(host, "image('data:image/png;base64,iVBORw0KGgo=')");
        Assert.Equal("image/png", Assert.Single(result.Content.OfType<ImageContent>()).MimeType);
        var path = System.Text.RegularExpressions.Regex.Match(Output(result), @"^\[Image saved to (.+\.png) \(image/png, 8B\)\]$").Groups[1].Value;
        Assert.Equal(8, new FileInfo(path).Length);
        File.Delete(path);
    }

    [Fact]
    public async Task ApiDescribesTools()
    {
        var host = await NewHost(Samples());
        var text = Output(await Run(host, "return await api('github', 'read')"));
        Assert.Contains("// mcp__github\n// Repositories are owner/name.\n// List issues of a repository.\ntools.mcp__github__list_issues(args: {}): Promise<string>;", text);
        Assert.Contains("// Read a file.\n// - Prefer read.\ntools.read(args: { path: string }): Promise<string>;", text);
    }

    [Fact]
    public async Task WaitsForPendingNamespaces()
    {
        var host = await NewHost();
        var ready = new TaskCompletionSource();
        host.Pending.Add(new(new("mcp__docs"), ready.Task));
        var failing = new TaskCompletionSource();
        host.Pending.Add(new(new("mcp__bad"), failing.Task));
        var run = Run(host, "const r = await Promise.allSettled([tools.mcp__docs.Search({ q: 1 }), tools.mcp__docs__nope(), tools.mcp__bad__x(), api('docs')]); return r.map((x) => x.value ?? x.reason.message);");
        await Task.Delay(200);
        host.Add(Host.Tool("mcp__docs__search", a => ToolResult.Text("found " + a["q"]), "Search.", exposure: ToolExposure.Codemode, ns: new("mcp__docs")));
        ready.SetResult();
        failing.SetException(new IOException("no such server"));
        var values = Js.Parse(Output(await run))!.AsArray().Select(v => v.Str()!).ToList();
        Assert.Equal("found 1", values[0]);
        Assert.Equal("Tool \"mcp__docs__nope\" is not available: mcp__docs has no such tool. Its tools: mcp__docs__search", values[1]);
        Assert.Equal("Tool \"mcp__bad__x\" is not available: mcp__bad failed to connect: no such server", values[2]);
        Assert.Contains("tools.mcp__docs__search(", values[3]);
    }

    [Fact]
    public async Task ScriptsUseModels()
    {
        var host = await NewHost();
        host.Models = [new() { Provider = "p", Id = "judge", Type = "classifier", Headers = new() { ["Authorization"] = "key" } }, new() { Provider = "p", Id = "chat" }, new() { Provider = "p", Id = "paint", Type = "image" }];
        var images = new List<ImageContent>();
        host.Classify = (m, s, q, i) => { images.AddRange(i ?? []); return Task.FromResult(new JsonObject { ["angry"] = new JsonObject { ["type"] = "bool", ["probability"] = 0.9 } }); };
        host.GenerateImages = (_, r) => Task.FromResult(new ImageResult([new ImageContent("iVBORw0KGgo=", "image/png")], new Usage { Input = 5, Cost = { Total = 0.02 } }));
        var result = await Run(host, """
            const [judge] = await models.getAvailableOfType("classifier");
            const ask = (m, c) => models.classify(m, c).catch((e) => e.message);
            const good = { state: { m: 1 }, questions: { angry: { type: "bool", instructions: "?", criteria: { true: "a", false: "b" } } } };
            const image = await models.generateImages(await models.getModelOfType("image", "p", "paint"), { input: [{ type: "text", text: "cat" }] });
            return [judge.headers, await ask(judge, good), await ask({ provider: "p", id: "chat" }, good), await ask(judge, { state: 1 }), await ask(judge, { ...good, images: [{ type: "image", data: "eA==", mimeType: "image/png" }] }), image.output.length, await models.getModelOfType("chat", "p", "none")];
            """);
        Assert.False(result.IsError, Output(result));
        var output = Output(result);
        var values = Js.Parse(output.Split('\n')[0])!.AsArray();
        Assert.Null(values[0]);
        Assert.Equal(0.9, values[1].Get("answers").Get("angry").Get("probability").Num());
        Assert.StartsWith("\"p/chat\" is a chat model, not a classifier model.", values[2].Str());
        Assert.Contains("context.state must be an object, got a number", values[3].Str());
        Assert.Equal("stop", values[4].Get("stopReason").Str());
        Assert.Equal("eA==", Assert.Single(images).Data);
        Assert.Contains("Note: models.generateImages() returned 1 image that the script did not show.", output);
        Assert.Equal(0.02, result.Usage?.Cost.Total);
        Assert.Equal(["models.generateImages", "models.classify", "models.classify"], Details(result).Calls.Select(c => c.Name));
    }

    [Fact]
    public async Task PromptSectionAndDeclarationsFollowTheMode()
    {
        var host = await NewHost(Samples());
        host.Active.Add("codemode");
        var codemode = host.Tools["codemode"];
        ToolLoadout Loadout()
        {
            var all = host.Api.GetAllTools();
            return new(all.Where(t => t.Active).ToList(), all.Where(CodemodeExtension.IsCallable).ToList());
        }
        async Task<string?> Section()
        {
            var options = new SystemPromptOptions();
            await host.EmitAsync(new BeforeAgentStartEvent("hi", [], options));
            return options.Sections.GetValueOrDefault("codemode");
        }
        Assert.Equal("Namespaces of tools scripts can call; a namespace is not a tool, api(\"<namespace>\") shows its tools:\n- mcp__github: GitHub server", await Section());
        var changes = codemode.PrepareLoadout!(Loadout());
        Assert.Equal("Run.\n\nCodemode: `tools.bash(args)` resolves to `{ output, exitCode }`.", Assert.Single(changes.Descriptions!).Value);

        host.Settings = new() { ["codemode"] = new JsonObject { ["mode"] = "only" } };
        Assert.Contains("### `read`", await Section());
        Assert.Equal(["read", "bash", "broken"], codemode.PrepareLoadout!(Loadout()).HiddenDeclarations!);
        Assert.Equal("Tool mcp__github__list-issues is not available as a direct tool call: call it from a codemode script, as `await tools.mcp__github__list_issues(args)`", codemode.DirectCallError!("mcp__github__list-issues", Loadout()));
        Assert.Null(codemode.DirectCallError!("unknown", Loadout()));

        host.Active.Remove("codemode");
        Assert.Null(await Section());
    }

    [Fact]
    public async Task ScriptsWaitForAFreeWorker()
    {
        var host = await NewHost();
        var release = new TaskCompletionSource();
        host.Add(new() { Name = "hold", Description = "", Execute = async (_, _, _) => { await release.Task; return ToolResult.Text("held"); } });
        var held = new[] { Run(host, "return await tools.hold()"), Run(host, "return await tools.hold()") };
        await Task.Delay(300);
        var waiting = Run(host, "return 3");
        Assert.Contains("Execution timed out after 50 ms while waiting for a free codemode worker", Output(await Run(host, "// @options: {\"timeout_ms\": 50}\nreturn 1")));
        using var abort = new CancellationTokenSource(50);
        Assert.EndsWith("The script did not start.", Output(await Run(host, "return 1", ct: abort.Token)));
        Assert.False(waiting.IsCompleted);
        // The wait counts toward the deadline, and the message names the script's own timeout.
        var late = Run(host, "// @options: {\"timeout_ms\": 3000}\nwhile (true);");
        await Task.Delay(300);
        release.SetResult();
        Assert.Contains("Script timed out: Execution timed out after 3000 ms", Output(await late));
        Assert.Equal("3", Output(await waiting));
        foreach (var r in await Task.WhenAll(held)) Assert.Equal("held", Output(r));
    }

    [Fact]
    public async Task ToolSearchLoadsMatches()
    {
        var host = await NewHost([.. Samples(), Host.Tool("mcp__github__bad", _ => ToolResult.Text(""), "Merge badly.", S.Object(("not ok!", S.String(), true)), exposure: ToolExposure.Deferred, ns: GitHub)]);
        async Task<ToolResult> Search(string query, JsonNode? limit = null) =>
            await host.Tools["tool_search"].Execute(new("s", new() { ["query"] = query, ["limit"] = limit }, _ => { }), host.Context, default);
        var result = await Search("merge pull request");
        Assert.Equal("Loaded 1 tool. They are available from your next call:\n- mcp__github__merge: Merge a pull request.", Output(result));
        Assert.Contains("mcp__github__merge", host.Active);
        Assert.Equal("No matching tools found.", Output(await Search("merge")));
        await Assert.ThrowsAsync<ArgumentException>(() => Search(" "));
        await Assert.ThrowsAsync<ArgumentException>(() => Search("x", 0));
    }

    [Fact]
    public void RendersCallsCostsAndOutput()
    {
        string Render(string output, JsonNode? details, bool expanded = true, int width = 200, bool error = false) => string.Join("\n", CodemodeRenderer.Result(
            new("codemode", [], new() { Content = [new TextContent(output)], Details = details, IsError = error }, false, expanded, new PlainTheme(), "/"))!.Render(width).Select(l => l.TrimEnd())).Trim();
        const string header = "Script completed\nWall time 0.1 seconds\nOutput:\n";
        Assert.Equal("✓ read {\"path\":\"a\"} 5ms\n\nhello\n\nTook 0.1s", Render(header + "hello", Js.Parse("""{"calls":[{"id":"1","name":"read","args":"{\"path\":\"a\"}","status":"ok","durationMs":5}]}""")));
        Assert.StartsWith("✓ models.classify j 5ms $0.000013\n✓ models.classify j 5ms $0.02\nModel calls: $0.02",
            Render(header, Js.Parse("""{"calls":[{"id":"1","name":"models.classify","args":"j","status":"ok","durationMs":5,"cost":0.000012936},{"id":"2","name":"models.classify","args":"j","status":"ok","durationMs":5,"cost":0.02}]}""")));
        Assert.Equal("The @options line", Render("The @options line", null, error: true));
        var lines = Render(header + new string('x', 1000), Js.Parse("""{"calls":[],"fullOutputPath":"/tmp/out.txt"}"""), false, 50).Split('\n');
        Assert.Equal(Enumerable.Repeat(new string('x', 50), 5), lines[..5]);
        Assert.StartsWith("... (15 more lines,", lines[5]);
        Assert.Equal("Full output: /tmp/out.txt", lines[6]);
    }
}
