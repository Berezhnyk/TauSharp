using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Mcp;

/// <summary>Names of MCP tools and server namespaces as models and scripts see them.</summary>
public static partial class McpNaming
{
    public const string ToolPrefix = "mcp__";
    public const string ListResourcesTool = "list_mcp_resources";
    public const string ListResourceTemplatesTool = "list_mcp_resource_templates";
    public const string ReadResourceTool = "read_mcp_resource";

    /// <summary>Providers limit tool names to 64 characters.</summary>
    private const int MaxToolNameLength = 64;

    public static bool IsResourceTool(string name) => name is ListResourcesTool or ListResourceTemplatesTool or ReadResourceTool;

    public static bool IsMcpTool(string name) => name.StartsWith(ToolPrefix, StringComparison.Ordinal) || IsResourceTool(name);

    /// <summary>
    /// <c>mcp__&lt;server&gt;__&lt;tool&gt;</c> with everything but letters, digits and <c>_</c> replaced by <c>_</c>.
    /// Names that are too long or <paramref name="isTaken"/> by another tool end in a hash of the original names.
    /// </summary>
    public static string ToolName(string server, string tool, Func<string, bool>? isTaken = null)
    {
        var name = NotIdentifier().Replace($"{ToolPrefix}{server}__{tool}", "_");
        if (name.Length <= MaxToolNameLength && isTaken?.Invoke(name) != true) return name;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{server}\0{tool}")))[..8];
        return $"{name[..Math.Min(name.Length, MaxToolNameLength - hash.Length - 1)]}_{hash}";
    }

    /// <summary>Namespace of a server's tools. Servers that differ only in <c>-</c> and <c>_</c> share it.</summary>
    public static string Namespace(string server) => ToolPrefix + server.Replace('-', '_');

    /// <summary>
    /// One line on what a server offers: from its configured description, else its instructions. Heading lines that
    /// end in <c>:</c> are skipped when another line follows.
    /// </summary>
    public static string Summary(string? description, string? instructions)
    {
        var text = !string.IsNullOrWhiteSpace(description) ? description : instructions ?? "";
        var lines = text.Trim().Split('\n').Select(line => line.Trim()).ToArray();
        return lines.FirstOrDefault(line => line != "" && !line.EndsWith(':')) ?? lines[0];
    }

    /// <summary>Whether a name matches a pattern in which <c>*</c> stands for any characters.</summary>
    public static bool MatchesPattern(string pattern, string name) =>
        Regex.IsMatch(name, $"^{Regex.Escape(pattern).Replace("\\*", ".*")}\\z", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    [GeneratedRegex("[^A-Za-z0-9_]")]
    private static partial Regex NotIdentifier();
}
