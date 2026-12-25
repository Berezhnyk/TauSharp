using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Tui;

namespace TauSharp.Extensibility;

/// <summary>How the model reaches a tool.</summary>
public enum ToolExposure
{
    /// <summary>Declared to the model.</summary>
    Direct,
    /// <summary>Not declared until <c>tool_search</c> loads it; also callable from codemode.</summary>
    Deferred,
    /// <summary>Only callable from codemode scripts.</summary>
    Codemode,
    /// <summary>Not reachable by the model at all.</summary>
    Hidden,
}

/// <summary>Groups related tools, for example those of one MCP server.</summary>
public sealed record ToolNamespace(string Name, string? Description = null, string? Instructions = null, IReadOnlyList<string>? Aliases = null);

public sealed record ToolAnnotations(bool? ReadOnly = null, bool? Destructive = null, bool? Idempotent = null, bool? OpenWorld = null, string? Title = null);

public delegate Task<ToolResult> ToolExecute(ToolInvocation call, IExtensionContext context, CancellationToken ct);

/// <summary>State passed to custom tool renderers.</summary>
public sealed record ToolRenderContext(string ToolName, JsonObject Arguments, ToolResult? Result, bool IsPartial, bool Expanded, ITheme Theme, string Cwd);

/// <summary>Draws a tool. A null function, and a null result, leave the standard look.</summary>
public sealed record ToolRenderer(Func<ToolRenderContext, IComponent?>? Call = null, Func<ToolRenderContext, IComponent?>? Result = null);

/// <summary>A tool that an extension registers. Registering a name again replaces the earlier tool, built-in ones included.</summary>
public sealed class ToolDefinition
{
    public required string Name { get; init; }
    public string? Label { get; init; }
    public required string Description { get; init; }
    /// <summary>JSON Schema of the arguments. See <see cref="TauSharp.Ai.S"/> for a small builder.</summary>
    public JsonObject Parameters { get; init; } = TauSharp.Ai.S.Object();
    public JsonObject? OutputSchema { get; init; }
    public required ToolExecute Execute { get; init; }

    public ToolExposure Exposure { get; init; } = ToolExposure.Direct;
    public ToolNamespace? Namespace { get; init; }
    public ToolAnnotations? Annotations { get; init; }
    /// <summary>False registers the tool turned off; users enable it with <c>--tools</c> or <c>defaultTools</c>.</summary>
    public bool ActiveByDefault { get; init; } = true;
    /// <summary>True for tools that call other tools, such as codemode and tool_search.</summary>
    public bool ReachesTools { get; init; }
    public ToolExecutionMode? ExecutionMode { get; init; }
    public JsonNode? ConstrainedSampling { get; init; }

    /// <summary>One line for the tool list of the system prompt. Tools without it are declared but not listed.</summary>
    public string? PromptSnippet { get; init; }
    /// <summary>Rules added to the system prompt while the tool is active.</summary>
    public IReadOnlyList<string> PromptGuidelines { get; init; } = [];
    public Func<JsonObject, JsonObject>? PrepareArguments { get; init; }

    /// <summary>Runs while this tool is active, before each request, and changes how the active tools are declared. For tools that offer other tools.</summary>
    public Func<ToolLoadout, ToolLoadoutChanges>? PrepareLoadout { get; init; }
    /// <summary>Explains to the model why it cannot call a tool directly, given the tool's name. Null leaves the default message.</summary>
    public Func<string, ToolLoadout, string?>? DirectCallError { get; init; }

    /// <summary>Custom rendering of the call line. Return null for the default.</summary>
    public Func<ToolRenderContext, IComponent?>? RenderCall { get; init; }
    /// <summary>Custom rendering of the result. Return null for the default.</summary>
    public Func<ToolRenderContext, IComponent?>? RenderResult { get; init; }
}

/// <summary>A registered tool as seen by extensions.</summary>
public sealed record ToolInfo(ToolDefinition Definition, bool Active, string Source);

/// <param name="Declared">Tools declared to the model.</param>
/// <param name="Callable">Tools that other tools may call, whatever their exposure except hidden.</param>
public sealed record ToolLoadout(IReadOnlyList<ToolInfo> Declared, IReadOnlyList<ToolInfo> Callable);
/// <param name="HiddenDeclarations">Names of active tools to leave out of the request.</param>
/// <param name="Descriptions">Replacement descriptions by tool name.</param>
public sealed record ToolLoadoutChanges(IReadOnlyCollection<string>? HiddenDeclarations = null, IReadOnlyDictionary<string, string>? Descriptions = null);
