using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Extensions.BuiltIn.Discovery;

namespace TauSharp.Extensions.BuiltIn;

/// <summary>
/// The <c>codemode</c> tool: the model writes JavaScript that calls other tools, and only the script's output reaches the model. It
/// starts turned off; enable it with <c>--tools</c> or the <c>defaultTools</c> setting. While it is active, the <c>codemode</c> section
/// of the system prompt lists the tools and namespaces that scripts can call.
/// </summary>
/// <remarks>
/// Settings: <c>codemode.mode</c> is <c>on</c> (default) or <c>only</c>, which hides the other tools from the model so that it reaches
/// them through scripts; <c>codemode.inlineBudget</c> is the estimated number of tokens to spend on declarations in the prompt (default 0).
/// </remarks>
public sealed class CodemodeExtension : IExtension
{
    public const string ToolName = "codemode";
    /// <summary>Session entries of this type hold what a script stored: <c>{ set: { key: value }, delete: [key] }</c>.</summary>
    public const string StoreEntryType = "codemode-store";
    internal static string DocsPath => Path.Combine(AppContext.BaseDirectory, "docs", "codemode.md");

    static readonly JsonObject TextOutput = S.String();

    // From pi's packages/codemode.
    static readonly string Description = """
        Run JavaScript in a sandbox: the input is the raw body of an async function (not JSON, no code fence). Tools are `await tools.<name>(args)`: the tools you are offered, and the tools and namespaces in the `codemode` section. Calls resolve to JSON values, or text for tools without an output type, and reject on failure, unless a tool with an output type resolves with a value reporting it (check its fields). Only what you `return` or `text()` comes back, so filter, join and count inside the script. The sandbox is plain JavaScript without Node or browser APIs (no `process`, `require`, `fs`, `fetch` or timers): reach files, commands and the network through tools.
        Before first use, `return await api(...)` shows APIs: a namespace (signatures, or its tool names when it is large), tools by name (with their whole documentation), or `{ query: "what you want to do", namespace? }` to search. Ask for everything you need in one call; "…" marks text cut short.
        Also: `console.log()`, `image(dataUrlOrImageBlock)`, `exit()`, `store(key, value)`/`load(key)` across calls, an optional first line `// @options: {"max_output_tokens": 10000, "timeout_ms": 60000}`.
        `models`: classifiers and image generation, described in the same file.
        """.ReplaceLineEndings("\n");

    IExtensionApi _tau = null!;
    // The direct tools that were active when the last prompt section was written. Mode "only" hides just these, because the section
    // lists no others, such as those of a server that connected meanwhile.
    HashSet<string>? _listed;

    public Task InitializeAsync(IExtensionApi tau)
    {
        _tau = tau;
        tau.RegisterTool(new ToolDefinition
        {
            Name = ToolName,
            Description = $"{Description} When a script does not work as described: {DocsPath}.",
            PromptSnippet = "Run JavaScript that calls other tools",
            PromptGuidelines = ["Use codemode to batch independent tool calls (Promise.allSettled), chain them, or filter large output, instead of many separate calls."],
            Parameters = S.Object(("code", S.String("Raw JavaScript source."), true)),
            ConstrainedSampling = new JsonObject { ["type"] = "grammar", ["variants"] = new JsonObject { ["openai_lark"] = Codemode.ScriptSource.Grammar } },
            ActiveByDefault = false,
            ReachesTools = true,
            PrepareLoadout = PrepareLoadout,
            DirectCallError = DirectCallError,
            Execute = (call, context, ct) => new Codemode.ScriptRun(tau, call, context).ExecuteAsync(ct),
            RenderCall = Codemode.CodemodeRenderer.Call,
            RenderResult = Codemode.CodemodeRenderer.Result,
        });
        tau.On<BeforeAgentStartEvent>((e, _) =>
        {
            var tools = tau.GetAllTools();
            _listed = tools.Where(IsActiveDirect).Select(t => t.Definition.Name).ToHashSet();
            var section = tools.Any(t => t.Active && t.Definition.Name == ToolName) ? Section(tools, tau.GetPendingNamespaces(), OnlyMode, InlineBudget) : null;
            if (section is null) e.SystemPrompt.Sections.Remove(ToolName);
            else e.SystemPrompt.Sections[ToolName] = section;
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }

    bool OnlyMode => _tau.GetSettings()["codemode"].Get("mode").Str() == "only";
    double InlineBudget => _tau.GetSettings()["codemode"].Get("inlineBudget").Num() is >= 0 and var budget ? budget : 0;

    static bool IsActiveDirect(ToolInfo t) => t is { Active: true, Definition: { Exposure: ToolExposure.Direct, ReachesTools: false } };

    /// <summary>Whether a script may call a tool: active direct tools, and every codemode or deferred tool.</summary>
    internal static bool IsCallable(ToolInfo t) => IsActiveDirect(t) || t.Definition is { Exposure: ToolExposure.Codemode or ToolExposure.Deferred, ReachesTools: false };

    /// <summary>What a script sees of a tool. Its description carries the prompt guidelines, which the system prompt only has for declared tools.</summary>
    internal static ToolDeclaration Declare(ToolDefinition t)
    {
        var bullets = t.PromptGuidelines.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => "- " + g.Trim()).ToList();
        return new(t.Name, bullets.Count > 0 ? $"{t.Description.Trim()}\n\n{string.Join("\n", bullets)}" : t.Description, t.Parameters, t.OutputSchema ?? TextOutput, t.Namespace?.Name);
    }

    internal static CatalogNamespace ToCatalog(ToolNamespace n, bool pending = false) => new(n.Name, n.Description, n.Instructions, n.Aliases, pending);

    /// <summary>
    /// The prompt section. It lists tools by exposure, not by the active set, so it stays the same when <c>tool_search</c> loads a tool.
    /// Deferred tools are not named, but their namespaces are. Mode "only" adds the active direct tools with their declarations.
    /// </summary>
    internal static string? Section(IReadOnlyList<ToolInfo> tools, IReadOnlyList<PendingNamespace> pending, bool only, double budget)
    {
        var listed = tools.Where(t => IsCallable(t) && (only || t.Definition.Exposure != ToolExposure.Direct)).Select(t => t.Definition).ToList();
        var namespaces = new Dictionary<string, CatalogNamespace>();
        foreach (var t in listed) if (t.Namespace is { } n) namespaces[n.Name] = ToCatalog(n);
        foreach (var p in pending) namespaces[p.Namespace.Name] = (namespaces.GetValueOrDefault(p.Namespace.Name) ?? ToCatalog(p.Namespace)) with { Pending = true };
        return new Catalog(listed.Where(t => t.Exposure != ToolExposure.Deferred).Select(Declare).ToList(), [.. namespaces.Values])
            .Section(budget, listed.Where(t => t.Exposure == ToolExposure.Direct).Select(t => t.Name).ToHashSet());
    }

    ToolLoadoutChanges PrepareLoadout(ToolLoadout loadout)
    {
        var callable = loadout.Callable.Select(t => t.Definition.Name).ToHashSet();
        var declared = loadout.Declared.Select(t => t.Definition).Where(t => callable.Contains(t.Name) && !t.ReachesTools).ToList();
        if (OnlyMode)
            return new(HiddenDeclarations: declared.Where(t => t.Exposure == ToolExposure.Direct && _listed?.Contains(t.Name) != false).Select(t => t.Name).ToList());
        var descriptions = new Dictionary<string, string>();
        foreach (var t in declared)
            if (Declarations.DescribeOutput(t.Name, t.OutputSchema ?? TextOutput) is { } output)
                descriptions[t.Name] = $"{t.Description.Trim()}\n\nCodemode: `tools.{Names.ToIdentifier(t.Name)}(args)` resolves to {output}.";
        return new(Descriptions: descriptions);
    }

    // Models call these tools directly because the prompt section names them. "Not found" would leave them retrying blind.
    static string? DirectCallError(string name, ToolLoadout loadout) =>
        loadout.Declared.Any(t => t.Definition.Name == name) || !loadout.Callable.Any(t => t.Definition.Name == name) ? null
            : $"Tool {name} is not available as a direct tool call: call it from a {ToolName} script, as `await tools.{Names.ToIdentifier(name)}(args)`";
}
