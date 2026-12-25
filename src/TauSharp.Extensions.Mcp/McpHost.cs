using System.Text.Json.Nodes;
using TauSharp.Mcp;

namespace TauSharp.Extensions.Mcp;

/// <summary>
/// What the MCP extension needs from the harness. The extension is written against this interface alone; an adapter
/// connects it to the harness's extension API.
/// </summary>
public interface IMcpHost
{
    /// <summary>Register a tool, or replace the one of that name.</summary>
    void RegisterTool(McpTool tool);
    /// <summary>Every registered tool, also those of other extensions.</summary>
    IReadOnlyList<McpHostTool> GetTools();
    IReadOnlyList<string> GetActiveTools();
    void SetActiveTools(IReadOnlyList<string> names);
    /// <summary>
    /// Announce a namespace whose tools are still being connected, so that scripts can wait for them.
    /// <paramref name="ready"/> fails with the reason when they will not come.
    /// </summary>
    void RegisterPendingNamespace(McpNamespace pending, Task ready);
    /// <summary>Servers registered by other extensions.</summary>
    IReadOnlyList<McpRegisteredServer> GetRegisteredServers();
    /// <summary>Current credential of a model provider.</summary>
    Task<string?> GetProviderTokenAsync(string provider, CancellationToken cancellationToken);
}

/// <summary>A registered tool as the extension needs to see it.</summary>
/// <param name="Reaches">For a tool that calls or loads other tools, such as codemode and tool search: the names it may reach with the given input, or null for all.</param>
public sealed record McpHostTool(string Name, Func<JsonObject, IReadOnlyList<string>?>? Reaches = null);

/// <param name="Extension">Path or name of the extension that registered the server.</param>
public sealed record McpRegisteredServer(string Name, JsonObject Config, string Extension);

/// <summary>Group of a server's tools for codemode and tool search.</summary>
public sealed record McpNamespace(string Name, IReadOnlyList<string> Aliases, string? Description, string? Instructions);

public sealed record McpToolAnnotations(bool? ReadOnly, bool? Destructive, bool? Idempotent, bool? OpenWorld);

/// <param name="Structured">The whole result, for scripts.</param>
public sealed record McpToolResult(IReadOnlyList<McpModelContent> Content, JsonObject Structured, bool IsError, string Server, string Tool, string? FullOutputPath);

/// <summary>A tool for the harness to register.</summary>
public sealed record McpTool
{
    public required string Name { get; init; }
    public required string Label { get; init; }
    public required string Description { get; init; }
    /// <summary>JSON Schema of the arguments, always an object schema.</summary>
    public required JsonObject Parameters { get; init; }
    public required JsonObject OutputSchema { get; init; }
    public required McpExposure Exposure { get; init; }
    /// <summary>False when providers reject the tool's parameter names: tool search must not declare it either.</summary>
    public bool Declarable { get; init; } = true;
    public McpNamespace? Namespace { get; init; }
    public McpToolAnnotations? Annotations { get; init; }
    /// <summary>Runs the tool. The callback receives progress lines. Exceptions are errors for the model.</summary>
    public required Func<JsonObject, Action<string>?, CancellationToken, Task<McpToolResult>> ExecuteAsync { get; init; }
}

public enum McpNoticeLevel { Info, Warning, Error }

/// <param name="Description">Shown next to the label.</param>
public sealed record McpChoice(string Value, string Label, string? Description = null);

/// <summary>The user interface of the current session.</summary>
public interface IMcpUi
{
    /// <summary>Whether the user can answer <see cref="SelectAsync"/> and <see cref="InputAsync"/>.</summary>
    bool IsInteractive { get; }
    void Notify(string message, McpNoticeLevel level = McpNoticeLevel.Info);
    /// <summary>Let the user pick one; null when cancelled.</summary>
    Task<McpChoice?> SelectAsync(string title, IReadOnlyList<McpChoice> choices, CancellationToken cancellationToken);
    /// <summary>Ask for a line of text; null when cancelled.</summary>
    Task<string?> InputAsync(string title, string placeholder, CancellationToken cancellationToken);
}
