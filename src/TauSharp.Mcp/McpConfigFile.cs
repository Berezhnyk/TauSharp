using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Mcp;

public enum McpScope { Global, Project, Extension }

/// <summary>A configured server and where it came from.</summary>
/// <param name="Source">Config file that defines the server, or the extension that registered it.</param>
public sealed record McpServerEntry(string Name, McpServerConfig Config, string Source, McpScope Scope)
{
    /// <summary>Project <c>mcp.json</c> that overrides settings of this global server.</summary>
    public string? Override { get; init; }
}

public sealed record LoadedMcpConfig(IReadOnlyList<McpServerEntry> Servers, IReadOnlyList<string> Errors)
{
    /// <summary>Activate codemode when a server with <c>codemode</c> exposure is enabled.</summary>
    public bool AutoEnableCodemode { get; init; } = true;
    /// <summary>The trusted project's <c>mcp.json</c>, where project overrides are saved.</summary>
    public string? ProjectConfig { get; init; }
}

/// <summary>Settings changed from <c>/mcp</c> or the desktop app. Null leaves a setting as it is.</summary>
/// <param name="ToolExposure">Replaces the exposures of all single tools.</param>
public sealed record McpServerPatch(bool? Enabled = null, McpExposure? Exposure = null, IReadOnlyList<KeyValuePair<string, McpExposure>>? ToolExposure = null);

/// <summary>Reads and edits <c>mcp.json</c> files.</summary>
public static partial class McpConfigFile
{
    private static readonly string[] OverrideKeys = ["enabled", "exposure", "toolExposure"];
    private static readonly JsonDocumentOptions ReadOptions = new() { AllowDuplicateProperties = false };

    /// <summary>
    /// Load the global and, for trusted projects, the project configuration. Project entries replace global ones, or
    /// override some of their settings. Invalid entries are reported and skipped; disabled servers are included.
    /// </summary>
    public static LoadedMcpConfig Load(McpApp app, string cwd, bool projectTrusted)
    {
        var servers = new List<McpServerEntry>();
        var errors = new List<string>();
        bool? autoEnable = null;
        Read(app.GlobalConfigPath, McpScope.Global);
        var project = projectTrusted ? app.ProjectConfigPath(cwd) : null;
        if (project is not null) Read(project, McpScope.Project);
        return new LoadedMcpConfig(servers, errors) { AutoEnableCodemode = autoEnable ?? true, ProjectConfig = project };

        void Read(string path, McpScope scope)
        {
            JsonObject root;
            try
            {
                if (!File.Exists(path)) return;
                root = Parse(path, File.ReadAllText(path));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or McpConfigException)
            {
                errors.Add(error is McpConfigException ? error.Message : $"{path}: {error.Message}");
                return;
            }
            if (root["autoEnableCodemode"] is JsonValue value && value.TryGetValue<bool>(out var auto)) autoEnable = auto;
            else if (root["autoEnableCodemode"] is not null) errors.Add($"{path}: autoEnableCodemode must be a boolean");
            foreach (var (name, node) in root["mcpServers"] as JsonObject ?? [])
            {
                try
                {
                    Add(path, scope, name, node);
                }
                catch (McpConfigException error)
                {
                    errors.Add($"{path}: {error.Message}");
                }
            }
        }

        void Add(string path, McpScope scope, string name, JsonNode? node)
        {
            var allowDocument = app.ClientMetadataDocument is not null;
            var index = servers.FindIndex(server => server.Name == name);
            if (scope == McpScope.Project && node is JsonObject entry && McpServerConfig.IsOverride(entry))
            {
                if (index < 0) throw new McpConfigException($"server \"{name}\" needs \"command\" or \"url\", or a global server to override");
                if (entry.Any(item => !OverrideKeys.Contains(item.Key)))
                    throw new McpConfigException($"server \"{name}\": an override can only set {string.Join(", ", OverrideKeys)}");
                var merged = (JsonObject)servers[index].Config.Raw.DeepClone();
                foreach (var (key, value) in entry) merged[key] = value?.DeepClone();
                servers[index] = servers[index] with { Config = McpServerConfig.Parse(name, merged, allowDocument), Override = path };
                return;
            }
            var config = McpServerConfig.Parse(name, node, allowDocument);
            if (servers.Find(other => other.Name != name && McpNaming.Namespace(other.Name) == McpNaming.Namespace(name)) is { } clash)
                throw new McpConfigException($"server \"{name}\" conflicts with \"{clash.Name}\"");
            if (scope == McpScope.Project && config is McpHttpServerConfig { AuthProvider: not null })
                throw new McpConfigException($"server \"{name}\": auth is only allowed in the global mcp.json");
            var added = new McpServerEntry(name, config, path, scope);
            if (index < 0) servers.Add(added);
            else servers[index] = added;
        }
    }

    /// <summary>
    /// Change a server's settings in the file that defines it. With <paramref name="asOverride"/>, a missing entry is
    /// added as a project override. Settings equal to the default are removed, except in overrides.
    /// </summary>
    public static void Update(string path, string name, McpServerPatch patch, bool asOverride = false) => Edit(path, root =>
    {
        var servers = root["mcpServers"] as JsonObject;
        if (servers?[name] is null && asOverride)
        {
            if (servers is null) root["mcpServers"] = servers = [];
            servers[name] = new JsonObject();
        }
        if (servers?[name] is not JsonObject server) throw new McpConfigException($"{path} does not define MCP server \"{name}\"");
        var keepDefaults = McpServerConfig.IsOverride(server);
        if (patch.Enabled is { } enabled) Set("enabled", enabled, enabled);
        if (patch.Exposure is { } exposure) Set("exposure", exposure.ToName(), exposure == McpExposure.Codemode);
        if (patch.ToolExposure is { } tools) Set("toolExposure", new JsonObject(tools.Select(tool => KeyValuePair.Create(tool.Key, (JsonNode?)tool.Value.ToName()))), tools.Count == 0);
        return true;

        void Set(string key, JsonNode value, bool isDefault)
        {
            if (isDefault && !keepDefaults) server.Remove(key);
            else server[key] = value;
        }
    });

    /// <summary>Add or replace a server, creating the file when missing. Returns whether an entry was replaced.</summary>
    public static bool Add(string path, string name, McpServerConfig config)
    {
        var replaced = false;
        Edit(path, root =>
        {
            if (root["mcpServers"] is not JsonObject servers) root["mcpServers"] = servers = [];
            replaced = servers.ContainsKey(name);
            servers[name] = config.Raw.DeepClone();
            return true;
        });
        return replaced;
    }

    /// <summary>Change a server's entry in its place, also under a new name.</summary>
    public static void Replace(string path, string name, string newName, McpServerConfig config) => Edit(path, root =>
    {
        if (root["mcpServers"] is not JsonObject servers || servers.IndexOf(name) is not (>= 0 and var index)) throw new McpConfigException($"{path} does not define MCP server \"{name}\"");
        if (newName != name && servers.ContainsKey(newName)) throw new McpConfigException($"{path} already defines MCP server \"{newName}\"");
        servers.RemoveAt(index);
        servers.Insert(index, newName, config.Raw.DeepClone());
        return true;
    });

    /// <summary>Remove a server. Returns false when the file does not define it.</summary>
    public static bool Remove(string path, string name)
    {
        if (!File.Exists(path)) return false;
        var removed = false;
        Edit(path, root => removed = root["mcpServers"] is JsonObject servers && servers.Remove(name));
        return removed;
    }

    private static JsonObject Parse(string path, string text)
    {
        if (JsonNode.Parse(text, documentOptions: ReadOptions) is JsonObject root && root["mcpServers"] is null or JsonObject) return root;
        throw new McpConfigException($"{path}: expected an object with an \"mcpServers\" object");
    }

    /// <summary>Rewrite a config file with its indentation when <paramref name="edit"/> returns true. Other content is kept.</summary>
    private static void Edit(string path, Func<JsonObject, bool> edit)
    {
        var text = File.Exists(path) ? File.ReadAllText(path) : null;
        var root = text is null ? [] : Parse(path, text);
        if (!edit(root)) return;
        var indent = text is null ? "" : Indentation().Match(text).Groups[1].Value;
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            IndentCharacter = indent.StartsWith('\t') ? '\t' : ' ',
            IndentSize = indent == "" ? 2 : Math.Min(indent.Length, 127),
            NewLine = "\n",
            // The file is read by people and other JSON tools, never embedded in HTML.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        AtomicFile.Write(path, root.ToJsonString(options) + "\n");
    }

    [GeneratedRegex(@"^([ \t]+)\S", RegexOptions.Multiline)]
    private static partial Regex Indentation();
}
