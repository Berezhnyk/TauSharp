using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TauSharp.Mcp;

/// <summary>Stored OAuth credentials of one server: its tokens and the client they were issued to.</summary>
public sealed record McpCredentials
{
    public required string AccessToken { get; init; }
    public string TokenType { get; init; } = "Bearer";
    public string? RefreshToken { get; init; }
    public int? ExpiresIn { get; init; }
    public required DateTimeOffset ObtainedAt { get; init; }
    public string? Scope { get; init; }
    public string? ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public string? TokenEndpointAuthMethod { get; init; }
    public string? AuthorizationServer { get; init; }
    /// <summary>Redirect URI the client was registered with; a sign-in with another one registers again.</summary>
    public string? RedirectUri { get; init; }
}

/// <summary>
/// OAuth credentials in <c>mcp-auth.json</c>, keyed by server name and URL so that servers sharing a URL keep separate
/// accounts. Safe to use from several processes.
/// </summary>
public sealed class McpCredentialStore(string path)
{
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(25);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<McpCredentials?> GetAsync(string server, Uri url, CancellationToken cancellationToken = default)
    {
        using var held = await LockAsync("", cancellationToken).ConfigureAwait(false);
        return Read().GetValueOrDefault(Key(server, url));
    }

    public async Task SetAsync(string server, Uri url, McpCredentials credentials, CancellationToken cancellationToken = default)
    {
        using var held = await LockAsync("", cancellationToken).ConfigureAwait(false);
        var all = Read();
        all[Key(server, url)] = credentials;
        Write(all);
    }

    /// <summary>Returns whether credentials were stored.</summary>
    public async Task<bool> RemoveAsync(string server, Uri url, CancellationToken cancellationToken = default)
    {
        using var held = await LockAsync("", cancellationToken).ConfigureAwait(false);
        var all = Read();
        if (!all.Remove(Key(server, url))) return false;
        Write(all);
        return true;
    }

    /// <summary>
    /// Serializes token refreshes of a server across processes: refresh tokens can often be used only once, so two
    /// refreshes at a time would lose the sign-in.
    /// </summary>
    internal Task<IDisposable> LockRefreshAsync(string server, Uri url, CancellationToken cancellationToken) =>
        LockAsync("." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key(server, url))))[..16], cancellationToken);

    private static string Key(string server, Uri url) => $"{McpNaming.Namespace(server)}|{url.AbsoluteUri}";

    private Dictionary<string, McpCredentials> Read()
    {
        if (!File.Exists(path)) return [];
        var text = File.ReadAllText(path);
        return string.IsNullOrWhiteSpace(text) ? [] : JsonSerializer.Deserialize<Dictionary<string, McpCredentials>>(text, Json) ?? [];
    }

    private void Write(Dictionary<string, McpCredentials> all) => AtomicFile.Write(path, JsonSerializer.Serialize(all, Json) + "\n", secret: true);

    /// <summary>Holds a lock file open. The system closes it when the process ends, so no lock is left behind.</summary>
    private async Task<IDisposable> LockAsync(string suffix, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var started = Environment.TickCount64;
        while (true)
        {
            try
            {
                return new FileStream($"{path}{suffix}.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 - started < LockWait.TotalMilliseconds)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
