using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TauSharp.Mcp;

/// <summary>
/// Appends log messages of servers to one file, which moves to <c>.1</c> after it grows past 5 MB. Errors are ignored:
/// logging must not break tools.
/// </summary>
public sealed class McpServerLog(string path)
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private readonly Lock gate = new();

    /// <param name="message">Parameters of a <c>notifications/message</c>.</param>
    public void Write(string server, JsonNode? message)
    {
        var line = Format(server, message, DateTimeOffset.UtcNow);
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                if (new FileInfo(path) is { Exists: true, Length: > MaxBytes }) File.Move(path, path + ".1", overwrite: true);
                // Other TauSharp processes append to the same file.
                using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                file.Write(Encoding.UTF8.GetBytes(line));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary><c>&lt;time&gt; [&lt;server&gt;] &lt;level&gt; &lt;logger&gt;: &lt;message&gt;</c>; continuation lines are indented.</summary>
    public static string Format(string server, JsonNode? message, DateTimeOffset time)
    {
        var fields = message as JsonObject;
        var data = fields is null ? message : fields["data"];
        var text = Text(data) ?? data?.ToJsonString(McpContent.Readable) ?? "null";
        var logger = Text(fields?["logger"]) is { Length: > 0 } name ? $" {name}:" : "";
        return $"{time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)} [{server}] {Text(fields?["level"]) ?? "info"}{logger} "
            + text.ReplaceLineEndings("\n    ") + "\n";
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}
