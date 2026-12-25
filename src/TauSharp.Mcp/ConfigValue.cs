using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Mcp;

/// <summary>
/// Values of <c>env</c>, <c>headers</c> and <c>clientSecret</c>: text with <c>$NAME</c> and <c>${NAME}</c> environment
/// variables (<c>$$</c> and <c>$!</c> escape), or <c>!command</c> whose output is the value.
/// </summary>
public static partial class ConfigValue
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Resolve a value. Throws when a variable is unset or the command fails, naming <paramref name="what"/>.</summary>
    public static async Task<string> ResolveAsync(string value, string what, CancellationToken cancellationToken = default)
    {
        if (value.StartsWith('!'))
        {
            return await RunAsync(value[1..], cancellationToken).ConfigureAwait(false)
                ?? throw new McpConfigException($"Failed to resolve {what} from shell command: {value[1..]}");
        }
        var missing = new List<string>();
        var resolved = Reference().Replace(value, match =>
        {
            if (match.Value is "$$" or "$!") return match.Value[1..];
            var name = match.Groups["name"].Value;
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } found) return found;
            missing.Add(name);
            return "";
        });
        return missing.Count == 0
            ? resolved
            : throw new McpConfigException($"Failed to resolve {what} from environment variable{(missing.Count > 1 ? "s" : "")}: {string.Join(", ", missing.Distinct())}");
    }

    private static async Task<string?> RunAsync(string command, CancellationToken cancellationToken)
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe") { Arguments = $"/d /s /c \"{command}\"" }
            : new ProcessStartInfo("/bin/sh", ["-c", command]);
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardOutputEncoding = Encoding.UTF8;
        start.CreateNoWindow = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        using var process = Process.Start(start);
        if (process is null) return null;
        try
        {
            process.StandardInput.Close();
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            var output = (await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false)).Trim();
            await errors.ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0 && output != "" ? output : null;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    [GeneratedRegex(@"\$\$|\$!|\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}|\$(?<name>[A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex Reference();
}
