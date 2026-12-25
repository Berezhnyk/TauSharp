using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Extensions.BuiltIn.Discovery;

namespace TauSharp.Extensions.BuiltIn;

/// <summary>
/// The <c>tool_search</c> tool: ranks tools that are not declared to the model and loads the matches for its next call. It starts
/// turned off; enable it with <c>--tools</c> or the <c>defaultTools</c> setting. Loading goes through the active tool set, so it is
/// recorded in the transcript like any other tool change.
/// </summary>
public sealed partial class ToolSearchExtension : IExtension
{
    public const string ToolName = "tool_search";
    const int DefaultLimit = 8;

    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterTool(new ToolDefinition
        {
            Name = ToolName,
            Description = $"# Tool discovery\n\nSearches over deferred tool metadata with BM25 and exposes matching tools for the next model call.\n\nSome of the tools, such as tools of MCP servers, may not have been provided to you upfront, and you should use this tool (`{ToolName}`) to search for the required tools. For MCP tool discovery, always use `{ToolName}`.",
            PromptSnippet = "Search for tools that are not loaded yet and load the matches",
            Parameters = S.Object(("query", S.String("Search query for deferred tools."), true), ("limit", S.Number($"Maximum number of tools to return. Defaults to {DefaultLimit}."), false)),
            ActiveByDefault = false,
            ReachesTools = true,
            ExecutionMode = ToolExecutionMode.Sequential,
            Execute = (call, _, _) => Task.FromResult(Execute(tau, call.Arguments)),
        });
        return Task.CompletedTask;
    }

    static ToolResult Execute(IExtensionApi tau, JsonObject args)
    {
        var query = args["query"].Str() ?? "";
        if (query.Trim().Length == 0) throw new ArgumentException("query must not be empty");
        var limit = args["limit"] is { } l ? l.Num() ?? 0 : DefaultLimit;
        if (limit <= 0 || limit != Math.Floor(limit)) throw new ArgumentException("limit must be a positive integer");

        var active = tau.GetActiveTools();
        // A tool whose parameter names providers reject would fail every request once declared.
        var candidates = tau.GetAllTools().Select(t => t.Definition)
            .Where(t => t.Exposure is ToolExposure.Codemode or ToolExposure.Deferred && !active.Contains(t.Name) && IsDeclarable(t.Parameters)).ToList();
        var catalog = new Catalog(
            candidates.Select(t => new ToolDeclaration(t.Name, t.Description, t.Parameters, null, t.Namespace?.Name)).ToList(),
            candidates.Select(t => t.Namespace).OfType<ToolNamespace>().DistinctBy(n => n.Name).Select(n => new CatalogNamespace(n.Name, n.Description, n.Instructions, n.Aliases)).ToList());
        var found = catalog.Search(query, (int)Math.Min(limit, int.MaxValue));
        if (found.Count > 0) tau.SetActiveTools([.. active, .. found.Select(t => t.Name)]);

        var text = found.Count == 0 ? "No matching tools found."
            : $"Loaded {found.Count} tool{(found.Count == 1 ? "" : "s")}. They are available from your next call:\n"
              + string.Join("\n", found.Select(t => $"- {t.Name}: {(t.Description ?? "").Trim().Split('\n')[0].TrimEnd('\r')}"));
        return ToolResult.Text(text, new JsonObject { ["loaded"] = new JsonArray(found.Select(t => (JsonNode)t.Name!).ToArray()) });
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_.-]{1,64}\z")] private static partial Regex PropertyName();

    /// <summary>Whether every property name in the schema, at any depth, is one that all providers accept.</summary>
    internal static bool IsDeclarable(JsonNode? schema) => schema switch
    {
        JsonArray a => a.All(IsDeclarable),
        JsonObject o => o.All(p => p is { Key: "properties", Value: JsonObject properties } ? properties.All(q => PropertyName().IsMatch(q.Key) && IsDeclarable(q.Value))
            : p.Key is "const" or "enum" or "default" or "examples" || IsDeclarable(p.Value)),
        _ => true,
    };
}
