using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace TauSharp.Mcp;

/// <summary>Content a model can read.</summary>
public abstract record McpModelContent;
public sealed record McpText(string Text) : McpModelContent;
/// <param name="Data">Base64.</param>
public sealed record McpImage(string Data, string MimeType) : McpModelContent;

/// <summary>Saves data the model cannot get inline and returns the path where it can read it.</summary>
/// <param name="extension">With the dot, such as <c>.txt</c>.</param>
public delegate Task<string> McpOutputSaver(ReadOnlyMemory<byte> data, string extension);

/// <summary>An MCP result for the model, and whole for scripts.</summary>
/// <param name="Structured">The result as the server sent it, without <c>_meta</c>.</param>
/// <param name="FullOutputPath">File with the full text when <see cref="Content"/> was truncated.</param>
public sealed record McpConvertedResult(IReadOnlyList<McpModelContent> Content, JsonObject Structured, bool IsError, string? FullOutputPath);

/// <summary>Converts MCP results to model content.</summary>
public static partial class McpContent
{
    /// <summary>Longer text is cut in the middle.</summary>
    public const int MaxTextBytes = 20 * 1024;

    public static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Indented = new(Readable) { WriteIndented = true, NewLine = "\n" };

    /// <summary>Saves to a file in the temporary directory that only the user can read.</summary>
    public static async Task<string> SaveToTempFile(ReadOnlyMemory<byte> data, string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tausharp-mcp-{Guid.NewGuid():N}{extension}");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var file = new FileStream(path, options);
        await file.WriteAsync(data).ConfigureAwait(false);
        return path;
    }

    /// <param name="readableResources">Whether <c>read_mcp_resource</c> reaches the server, which resource links then name.</param>
    public static async Task<McpConvertedResult> ConvertAsync(string server, string tool, CallToolResult result, bool readableResources, McpOutputSaver? save = null)
    {
        save ??= SaveToTempFile;
        var structured = ToJson(result);
        var blocks = structured["content"] as JsonArray ?? [];
        var content = new List<McpModelContent>();
        foreach (var block in blocks) content.Add(await ConvertBlockAsync(server, (JsonObject)block!, readableResources, save).ConfigureAwait(false));
        if (blocks.Count == 0 && structured.TryGetPropertyValue("structuredContent", out var value))
            content.Add(new McpText(value?.ToJsonString(Indented) ?? "null"));
        var isError = result.IsError == true;
        if (isError && content.OfType<McpText>().All(text => text.Text == "")) content.Add(new McpText($"MCP tool {server}/{tool} returned an error"));
        var (limited, path) = await LimitAsync(content, save).ConfigureAwait(false);
        return new McpConvertedResult(limited, structured, isError, path);
    }

    /// <summary>Converts the contents of a read resource; several are labeled with their URIs.</summary>
    public static async Task<McpConvertedResult> ConvertResourceAsync(string server, string uri, ReadResourceResult result, McpOutputSaver? save = null)
    {
        save ??= SaveToTempFile;
        var contents = new JsonArray([.. result.Contents.Select(item => (JsonNode)ToJson(item))]);
        var content = new List<McpModelContent>();
        foreach (var item in contents)
        {
            if (contents.Count > 1) content.Add(new McpText($"{(string?)item!["uri"]}:"));
            var block = new JsonObject { ["type"] = "resource", ["resource"] = item!.DeepClone() };
            content.Add(await ConvertBlockAsync(server, block, false, save).ConfigureAwait(false));
        }
        if (content.Count == 0) content.Add(new McpText($"Resource {uri} is empty."));
        var (limited, path) = await LimitAsync(content, save).ConfigureAwait(false);
        return new McpConvertedResult(limited, new JsonObject { ["server"] = server, ["uri"] = uri, ["contents"] = contents }, false, path);
    }

    /// <summary>A protocol object as JSON without <c>_meta</c>.</summary>
    internal static JsonObject ToJson<T>(T value)
    {
        var json = (JsonObject)JsonSerializer.SerializeToNode(value, McpJsonUtilities.DefaultOptions)!;
        json.Remove("_meta");
        return json;
    }

    private static async Task<McpModelContent> ConvertBlockAsync(string server, JsonObject block, bool readableResources, McpOutputSaver save)
    {
        switch ((string?)block["type"])
        {
            case "text":
                return new McpText((string?)block["text"] ?? "");
            case "image":
                return new McpImage((string)block["data"]!, (string)block["mimeType"]!);
            case "audio":
                return new McpText($"[audio {(string?)block["mimeType"]} omitted]");
            case "resource_link":
                var details = new[] { (string?)block["mimeType"], block["size"] is { } size ? FormatSize((long)size) : null }.OfType<string>().ToArray();
                return new McpText(
                    $"[Resource {(string?)block["uri"]} \"{(string?)block["title"] ?? (string?)block["name"]}\""
                    + (details.Length > 0 ? $" ({string.Join(", ", details)})" : "")
                    + (block["description"] is { } description ? $": {(string?)description}" : "")
                    + (readableResources ? $". Read it with {McpNaming.ReadResourceTool} (server \"{server}\")" : "") + "]");
            case "resource" when block["resource"] is JsonObject resource:
                return await ConvertResourceContentsAsync(resource, save).ConfigureAwait(false);
            case var type:
                return new McpText($"[unsupported MCP content {type}]");
        }
    }

    private static async Task<McpModelContent> ConvertResourceContentsAsync(JsonObject resource, McpOutputSaver save)
    {
        if (resource["text"] is { } text) return new McpText((string)text!);
        var uri = (string?)resource["uri"] ?? "";
        var mimeType = (string?)resource["mimeType"];
        var blob = (string?)resource["blob"] ?? "";
        if (mimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true) return new McpImage(blob, mimeType);
        byte[] data;
        try
        {
            data = Convert.FromBase64String(blob);
        }
        catch (FormatException)
        {
            return new McpText($"[Binary resource {uri} is not valid base64]");
        }
        if (IsText(mimeType)) return new McpText(Encoding.UTF8.GetString(data));
        var kind = $"{mimeType ?? "unknown type"}, {FormatSize(data.Length)}";
        try
        {
            return new McpText($"[Binary resource {uri} ({kind}) saved to {await save(data, ExtensionOf(uri)).ConfigureAwait(false)}]");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new McpText($"[Binary resource {uri} ({kind}) could not be saved: {error.Message}]");
        }
    }

    /// <summary>
    /// Keep text within <see cref="MaxTextBytes"/>: longer text becomes one block with its middle cut out and the path
    /// of the full text. Images are kept.
    /// </summary>
    public static async Task<(IReadOnlyList<McpModelContent> Content, string? FullOutputPath)> LimitAsync(IReadOnlyList<McpModelContent> content, McpOutputSaver save)
    {
        var text = string.Join('\n', content.OfType<McpText>().Select(block => block.Text));
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= MaxTextBytes) return (content, null);
        var head = MaxTextBytes / 2;
        while (head > 0 && !IsBoundary(head)) head--;
        var tail = bytes.Length - MaxTextBytes / 2;
        while (!IsBoundary(tail)) tail++;
        var removed = Encoding.UTF8.GetString(bytes, head, tail - head).EnumerateRunes().Count();
        string? path = null;
        string where;
        try
        {
            path = await save(bytes, ".txt").ConfigureAwait(false);
            where = $"[Full output: {path} (read it with offset/limit)]";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            where = $"[Could not save the full output: {error.Message}]";
        }
        var lines = text.Count(character => character == '\n') + (text.EndsWith('\n') ? 0 : 1);
        var limited = $"Warning: truncated output (original token count: {(bytes.Length + 3) / 4})\nTotal output lines: {lines}\n\n"
            + $"{Encoding.UTF8.GetString(bytes, 0, head)}…{removed} chars truncated…{Encoding.UTF8.GetString(bytes, tail, bytes.Length - tail)}\n\n{where}";
        return ([new McpText(limited), .. content.OfType<McpImage>()], path);

        bool IsBoundary(int index) => index >= bytes.Length || (bytes[index] & 0xC0) != 0x80;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes}B",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1}KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):F1}MB"),
    };

    private static bool IsText(string? mimeType)
    {
        var type = mimeType?.Split(';', 2)[0].Trim().ToLowerInvariant();
        return type is not null && (type.StartsWith("text/", StringComparison.Ordinal) || type == "application/json"
            || type.EndsWith("+json", StringComparison.Ordinal) || type.EndsWith("+xml", StringComparison.Ordinal));
    }

    private static string ExtensionOf(string uri)
    {
        var path = Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ? parsed.AbsolutePath : uri;
        return FileExtension().Match(path) is { Success: true } match ? match.Value : ".bin";
    }

    [GeneratedRegex(@"\.[A-Za-z0-9]{1,8}\z")]
    private static partial Regex FileExtension();
}
