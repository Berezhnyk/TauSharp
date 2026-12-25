using TauSharp.Mcp;

namespace TauSharp.Extensions.Mcp;

/// <summary>The <c>mcp_servers</c> section of the system prompt.</summary>
public static class McpPrompt
{
    public const string Section = "mcp_servers";
    private const int MaxDescriptionChars = 250;
    private const int MaxSectionChars = 4096;

    /// <summary>Lists the servers whose tools are not declared to the model, with how to reach them. Null when there are none.</summary>
    public static string? Render(IEnumerable<(McpServerConfig Config, string Name, string? Instructions)> servers)
    {
        var listed = servers.Where(server => server.Config.Enabled && HasIndirectTools(server.Config)).OrderBy(server => server.Name, StringComparer.Ordinal)
            .Select(server =>
            {
                var codemode = server.Config.PossibleExposures.Contains(McpExposure.Codemode);
                return (Codemode: codemode, Head: $"- {McpNaming.Namespace(server.Name)} ({(codemode ? "codemode" : "tool_search")})", Summary: McpNaming.Summary(server.Config.Description, server.Instructions));
            }).ToArray();
        if (listed.Length == 0) return null;
        var intro = "MCP servers whose tools are not declared to you."
            + (listed.Any(server => server.Codemode) ? " Call the tools of `codemode` servers from codemode scripts." : "")
            + (listed.Any(server => !server.Codemode) ? " Load the tools of `tool_search` servers with `tool_search`." : "");
        var kept = listed.Length;
        while (kept > 0 && Size(kept) > MaxSectionChars) kept--;
        // Descriptions share the space that is left; each also takes ": ".
        var room = kept == 0 ? 0 : Math.Min(MaxDescriptionChars, (MaxSectionChars - Size(kept)) / kept - 2);
        var lines = listed.Take(kept).Select(server => Truncate(server.Summary, room) is { Length: > 0 } summary ? $"{server.Head}: {summary}" : server.Head);
        return string.Join('\n', [intro, .. lines, .. Omitted(kept)]);

        int Size(int count) => string.Join('\n', [intro, .. listed.Take(count).Select(server => server.Head), .. Omitted(count)]).Length;
        string[] Omitted(int count) => count == listed.Length ? [] : [$"- … {listed.Length - count} more server{(listed.Length - count == 1 ? "" : "s")}; find their tools with api()"];
    }

    internal static McpNamespace NamespaceOf(McpServerEntry entry, string? instructions) => new(
        McpNaming.Namespace(entry.Name), [entry.Name],
        Truncate(McpNaming.Summary(entry.Config.Description, instructions), MaxDescriptionChars) is { Length: > 0 } description ? description : null, instructions);

    internal static bool HasIndirectTools(McpServerConfig config) => config.PossibleExposures.Contains(McpExposure.Codemode) || config.PossibleExposures.Contains(McpExposure.Deferred);

    private static string Truncate(string text, int max)
    {
        if (text.Length <= max) return text;
        if (max <= 1) return "";
        var end = max - 1;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end].TrimEnd() + "…";
    }
}
