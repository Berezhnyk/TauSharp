namespace TauSharp.Ai;

/// <summary>Marks a provider as a server that the user runs, reached at an address instead of through an account.</summary>
public sealed class LocalServerInfo
{
    /// <summary>Where the server listens unless changed, without <c>/v1</c>. Null when there is no usual address.</summary>
    public string? DefaultUrl { get; init; }
    /// <summary>The environment variable for the address, and its name in the stored credential's <c>env</c>.</summary>
    public required string UrlVariable { get; init; }
    /// <summary>A path that a running server answers quickly.</summary>
    public string ProbePath { get; init; } = "/v1/models";

    /// <summary>The address that the user configured. Null when there is none or it is not valid.</summary>
    public string? ConfiguredUrl(Credential? stored)
    {
        var url = stored?.Env?.GetValueOrDefault(UrlVariable) is { } own && !string.IsNullOrWhiteSpace(own) ? own : Environment.GetEnvironmentVariable(UrlVariable);
        if (string.IsNullOrWhiteSpace(url)) return null;
        try { return NormalizeUrl(url); } catch (ArgumentException) { return null; }
    }

    /// <summary>The configured address, or else the usual one.</summary>
    public string? ResolveUrl(Credential? stored) => ConfiguredUrl(stored) ?? DefaultUrl;

    /// <summary>Whether something answers at the address. Gives up after a second; only cancellation throws.</summary>
    public async Task<bool> IsRunningAsync(string url, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, NormalizeUrl(url) + ProbePath);
            using var response = await ProviderHttp.Client().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            // A server that wants a key is running too.
            return response.IsSuccessStatusCode || (int)response.StatusCode is 401 or 403;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or ArgumentException || e is OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    /// <summary>The server's root: <c>http://</c> is added when missing, and <c>/v1</c>, the query and trailing slashes are removed.</summary>
    /// <exception cref="ArgumentException">The text is not a web address.</exception>
    public static string NormalizeUrl(string value)
    {
        value = value.Trim();
        if (!value.Contains("://")) value = "http://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException($"Not a server address: {value}. It looks like http://127.0.0.1:1234.");
        var url = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.UserInfo | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
        return url.EndsWith("/v1", StringComparison.Ordinal) ? url[..^3].TrimEnd('/') : url;
    }
}
