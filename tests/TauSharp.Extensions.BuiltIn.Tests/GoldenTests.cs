using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;
using TauSharp.Extensions.BuiltIn.Codemode;
using TauSharp.Extensions.BuiltIn.Discovery;

namespace TauSharp.Extensions.BuiltIn.Tests;

/// <summary>Compares the port with answers recorded from pi's own code by <c>golden/generate.mjs</c>.</summary>
public partial class GoldenTests
{
    static readonly JsonObject Golden = Load();
    static JsonObject Load()
    {
        using var s = typeof(GoldenTests).Assembly.GetManifestResourceStream("golden.json")!;
        return (JsonObject)Js.Parse(new StreamReader(s).ReadToEnd())!;
    }

    static JsonArray Cases(string name) => (JsonArray)Golden[name]!;

    /// <summary>Checks every case, so that one run reports all differences.</summary>
    sealed class Differences
    {
        readonly List<string> _found = [];
        public void Compare(string what, string? expected, string? actual)
        {
            if (expected != actual) _found.Add($"{what}\n  pi:   {expected ?? "(none)"}\n  port: {actual ?? "(none)"}");
        }
        public void Check() => Assert.True(_found.Count == 0, $"{_found.Count} differences\n{string.Join("\n", _found.Select(f => f.Length > 1500 ? f[..1500] : f))}");
    }

    static string Attempt(Func<string?> run) { try { return run() ?? "(undefined)"; } catch (Exception e) { return "error: " + e.Message; } }

    [Fact]
    public void SchemasRenderLikePi()
    {
        var d = new Differences();
        foreach (var c in Cases("schemas"))
        {
            var schema = c!["schema"]!;
            var name = Js.Truncate(Js.Stringify(schema), 200);
            var tool = new ToolDeclaration("my-tool", " Does it. ", schema, schema);
            d.Compare("type of " + name, c["type"].Str(), Declarations.ToType(schema));
            d.Compare("short type of " + name, c["small"].Str(), Declarations.ToType(schema, 60));
            d.Compare("output of " + name, c["output"].Str(), Declarations.DescribeOutput("my-tool", schema));
            d.Compare("sample of " + name, c["sample"].Str(), Declarations.Sample(tool));
            d.Compare("search text of " + name, c["search"].Str(), Ranking.SearchText(tool with { Description = "Inspect records" }));
        }
        d.Check();
    }

    [Fact]
    public void RanksLikePi()
    {
        var d = new Differences();
        foreach (var c in Cases("tokens")) d.Compare("tokens of " + c!["text"].Str(), Js.Stringify(c["tokens"]), Js.Stringify(new JsonArray(Ranking.Tokenize(c["text"].Str()!).Select(t => (JsonNode)t!).ToArray())));
        var sets = Cases("documentSets").Select(s => s!.AsArray().Select(x => new SearchDocument(x!["name"].Str()!, x["text"].Str()!, x["namespaceText"].Str())).ToList()).ToList();
        foreach (var c in Cases("rankings"))
        {
            var set = sets[c!["set"].Int()!.Value];
            var names = Ranking.Rank(c["query"].Str()!, set, c["limit"].Int()!.Value).Select(i => (JsonNode)set[i].Name!).ToArray();
            d.Compare($"ranking of \"{c["query"]}\" in set {c["set"]}, limit {c["limit"]}", Js.Stringify(c["names"]), Js.Stringify(new JsonArray(names)));
        }
        d.Check();
    }

    [Fact]
    public void DiscoversLikePi()
    {
        var d = new Differences();
        var index = 0;
        foreach (var c in Cases("catalogs"))
        {
            var catalog = new Catalog(
                c!["catalog"]!["tools"]!.AsArray().Select(t => new ToolDeclaration(t!["name"].Str()!, t["description"].Str(), t["inputSchema"], t["outputSchema"], t["namespace"].Str())).ToList(),
                c["catalog"]!["namespaces"]!.AsArray().Select(n => new CatalogNamespace(n!["name"].Str()!, n["description"].Str(), n["instructions"].Str(), n["aliases"]?.AsArray().Select(a => a.Str()!).ToList(), n["pending"].Bool() == true)).ToList());
            foreach (var s in c["sections"]!.AsArray())
                d.Compare($"catalog {index}, section with budget {s!["budget"]}", s["text"].Str(), catalog.Section(s["budget"].Num()!.Value, s["inline"]!.AsArray().Select(i => i.Str()!).ToHashSet()));
            foreach (var call in c["calls"]!.AsArray())
            {
                var (global, args) = (call!["global"].Str()!, call["args"]!.AsArray());
                var what = $"catalog {index}, {global}({Js.Stringify(args)})";
                d.Compare(what, call["error"].Str() is { } e ? "error: " + e : call["result"] is { } r ? Js.Stringify(r) : "(undefined)", Attempt(() => catalog.Discover(global, args)));
                if (call["named"] is { } named) d.Compare(what + " names", Js.Stringify(named), Js.Stringify(new JsonArray(catalog.Named(global, args).Select(n => (JsonNode)n.Name!).ToArray())));
            }
            index++;
        }
        d.Check();
    }

    [Fact]
    public void ReadsScriptSourceLikePi()
    {
        var d = new Differences();
        foreach (var c in Cases("sources"))
        {
            string Describe(string? code, JsonNode? tokens, JsonNode? timeout) => $"{code} | {Js.Stringify(tokens)} | {Js.Stringify(timeout)}";
            // What follows is the JSON parser's own wording.
            static string? Cut(string? text) => text is not null && text.IndexOf("must be valid JSON", StringComparison.Ordinal) is > 0 and var at ? text[..at] : text;
            var r = c!["result"];
            d.Compare(Js.Quote(c["input"].Str()!), c["error"].Str() is { } e ? Cut("error: " + e) : Describe(r!["code"].Str(), r["options"]!["maxOutputTokens"], r["options"]!["timeoutMs"]),
                Cut(Attempt(() => { var s = ScriptSource.Parse(c["input"].Str()!); return Describe(s.Code, s.MaxOutputTokens, s.TimeoutMs); })));
        }
        d.Check();
    }

    [GeneratedRegex(@"\n {4}at [^\n]*")] private static partial Regex StackLine();

    [Fact]
    public async Task ScriptsBehaveLikeInPi()
    {
        var d = new Differences();
        foreach (var c in Cases("scripts"))
        {
            SandboxFunction Make(JsonNode? t) => new(t!["name"].Str()!, t["description"].Str() ?? "", (args, _) =>
            {
                if (t["error"].Str() is { } error) throw new InvalidOperationException(error);
                if (t["add"].Bool() == true) { var a = Js.Parse(args!); return Task.FromResult<string?>(Js.Stringify(new JsonObject { ["sum"] = a.Get("a").Num() + a.Get("b").Num() })); }
                return Task.FromResult(!((JsonObject)t).ContainsKey("returns") ? args : t["returns"] is { } r ? Js.Stringify(r) : null);
            }, t["spread"].Bool() == true);
            var result = await Sandbox.RunAsync(new SandboxRequest
            {
                Code = c!["code"].Str()!, Timeout = TimeSpan.FromSeconds(60),
                Tools = (c["tools"] as JsonArray ?? []).Select(Make).ToList(), Globals = (c["globals"] as JsonArray ?? []).Select(Make).ToList(),
                Store = (c["store"] as JsonObject ?? []).ToDictionary(s => s.Key, s => Js.Stringify(s.Value)),
                PendingNamespaces = (c["pending"] as JsonArray ?? []).Select(p => p.Str()!).ToList(),
                ExecutePending = (name, args, _) => Task.FromResult<string?>($"{{\"name\":{Js.Quote(name)},\"args\":{args ?? "null"}}}"),
            }, default);
            var output = c["summary"].Bool() == true
                ? new JsonObject { ["items"] = result.Output.Count, ["chars"] = result.Output.Sum(o => o.Data.Length) }
                : (JsonNode)new JsonArray(result.Output.Select(o => (JsonNode)(o.Kind == OutputKind.Image ? new JsonObject { ["image"] = o.MimeType, ["data"] = o.Data }
                    : new JsonObject { [o.Kind == OutputKind.Console ? "console" : "text"] = StackLine().Replace(o.Data, "") })).ToArray());
            var actual = new JsonObject { ["ok"] = result.Error is null, ["output"] = output };
            if (result.Error is { } e)
            {
                var error = new JsonObject { ["kind"] = e.Kind.ToString().ToLowerInvariant() };
                if (e.Name is not null) error["name"] = e.Name;
                error["message"] = e.Message;
                actual["error"] = error;
            }
            else
            {
                if (result.Value is not null) actual["value"] = Js.Parse(result.Value);
                actual["writes"] = new JsonObject
                {
                    ["set"] = new JsonObject(result.Writes.Where(w => w.Json is not null).Select(w => KeyValuePair.Create(w.Key, Js.Parse(w.Json!)))),
                    ["delete"] = new JsonArray(result.Writes.Where(w => w.Json is null).Select(w => (JsonNode)w.Key!).ToArray()),
                };
            }
            d.Compare(c["code"].Str()!, Js.Stringify(c["expected"]), Js.Stringify(actual));
        }
        d.Check();
    }
}
