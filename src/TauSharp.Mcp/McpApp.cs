namespace TauSharp.Mcp;

/// <summary>Identity and directories of the application that hosts the MCP client.</summary>
/// <param name="AgentDir">User-level directory holding <c>mcp.json</c>, <c>mcp-auth.json</c> and <c>mcp.log</c>.</param>
public sealed record McpApp(string AgentDir)
{
    /// <summary>Name sent to servers and authorization servers, and used in command hints.</summary>
    public string Name { get; init; } = "tausharp";

    public string Version { get; init; } = typeof(McpApp).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Project directory that holds the project's <c>mcp.json</c>.</summary>
    public string ProjectDirName { get; init; } = ".tausharp";

    /// <summary>
    /// The application's OAuth Client ID Metadata Document. Without one, clients are registered dynamically and
    /// <c>"clientRegistration": "cimd"</c> is refused.
    /// </summary>
    public Uri? ClientMetadataDocument { get; init; }

    public string GlobalConfigPath => Path.Combine(AgentDir, "mcp.json");
    public string CredentialsPath => Path.Combine(AgentDir, "mcp-auth.json");
    public string LogPath => Path.Combine(AgentDir, "mcp.log");
    public string ProjectConfigPath(string cwd) => Path.Combine(cwd, ProjectDirName, "mcp.json");
}
