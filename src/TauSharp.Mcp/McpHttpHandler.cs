using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Mcp;

/// <summary>The server needs the user to sign in.</summary>
public sealed class McpSignInRequiredException(string message) : Exception(message);

/// <summary>What the server asked for when it last rejected a request's authorization.</summary>
/// <param name="Header">The <c>WWW-Authenticate</c> header.</param>
public sealed partial record McpChallenge(AuthenticationHeaderValue Header)
{
    public string? Scope => Parameter(ScopePattern());
    public string? ResourceMetadata => Parameter(MetadataPattern());

    private string? Parameter(Regex pattern) => pattern.Match(Header.Parameter ?? "") is { Success: true } match ? match.Groups[1].Value : null;

    [GeneratedRegex("""(?:^|[\s,])scope="([^"]*)["]""", RegexOptions.IgnoreCase)]
    private static partial Regex ScopePattern();
    [GeneratedRegex("""(?:^|[\s,])resource_metadata="([^"]*)["]""", RegexOptions.IgnoreCase)]
    private static partial Regex MetadataPattern();
}

/// <summary>
/// HTTP handler of one connection. It sits below the MCP SDK's OAuth support and adds what the SDK leaves to
/// applications: connections that never open a browser on their own, provider tokens, refreshes serialized across
/// processes, and a configured authorization server.
/// </summary>
internal sealed class McpHttpHandler : DelegatingHandler
{
    public required string Server { get; init; }
    public required McpHttpServerConfig Config { get; init; }
    public required McpCredentialStore Credentials { get; init; }
    /// <summary>Reads the token of <see cref="McpHttpServerConfig.AuthProvider"/>, on every request so that refreshes apply.</summary>
    public Func<string, CancellationToken, Task<string?>>? ProviderToken { get; init; }
    /// <summary>Set while the user signs in: authorization is then requested even if the server accepts the request without it.</summary>
    public bool Interactive { get; init; }
    public Action<McpChallenge>? OnChallenge { get; init; }
    /// <summary>The challenge that made the sign-in necessary.</summary>
    public McpChallenge? KnownChallenge { get; init; }
    private volatile string? resourceMetadata;
    /// <summary>Access tokens that the server no longer accepts.</summary>
    private readonly ConcurrentDictionary<string, bool> rejectedTokens = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri == Config.Url) return await SendToServerAsync(request, cancellationToken).ConfigureAwait(false);
        if (Config.OAuth?.AuthServerMetadataUrl is { } metadata && request.Method == HttpMethod.Get
            && await AnswerDiscoveryAsync(request, metadata, cancellationToken).ConfigureAwait(false) is { } answer) return answer;
        if (request.Method == HttpMethod.Post && request.Content is FormUrlEncodedContent)
        {
            var form = Form.Parse(await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (form.GetValueOrDefault("grant_type") == "refresh_token")
                return await RefreshAsync(request, form.GetValueOrDefault("refresh_token"), cancellationToken).ConfigureAwait(false);
        }
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendToServerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Config.AuthProvider is { } provider)
        {
            var token = ProviderToken is null ? null : await ProviderToken(provider, cancellationToken).ConfigureAwait(false);
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var challenge = ChallengeOf(response);
        if (challenge is not null)
        {
            resourceMetadata = challenge.ResourceMetadata;
            if (response.StatusCode == HttpStatusCode.Unauthorized && request.Headers.Authorization?.Parameter is { } rejected) rejectedTokens[rejected] = true;
            OnChallenge?.Invoke(challenge);
        }
        if (!Config.UsesOAuth)
        {
            if (challenge is null || Config.AuthProvider is null) return response;
            response.Dispose();
            throw new McpSignInRequiredException($"MCP server \"{Server}\" rejected the credentials of provider \"{Config.AuthProvider}\"");
        }
        if (Interactive)
        {
            if (challenge is not null || request.Headers.Authorization is not null || !response.IsSuccessStatusCode) return response;
            // The server lets this request through but asked for a sign-in later, for example on a tool call.
            response.Dispose();
            var unauthorized = new HttpResponseMessage(HttpStatusCode.Unauthorized) { RequestMessage = request };
            unauthorized.Headers.WwwAuthenticate.Add(KnownChallenge?.Header ?? new AuthenticationHeaderValue("Bearer"));
            resourceMetadata = KnownChallenge?.ResourceMetadata;
            return unauthorized;
        }
        // Only a refresh token helps without the user. Stopping here also avoids registering a client for nothing.
        if (challenge is not null && (response.StatusCode == HttpStatusCode.Forbidden
            || (await Credentials.GetAsync(Server, Config.Url, cancellationToken).ConfigureAwait(false))?.RefreshToken is null))
        {
            response.Dispose();
            throw new McpSignInRequiredException($"MCP server \"{Server}\" requires sign-in");
        }
        return response;
    }

    private static McpChallenge? ChallengeOf(HttpResponseMessage response)
    {
        var bearer = response.Headers.WwwAuthenticate.FirstOrDefault(header => header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase));
        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new McpChallenge(bearer ?? new AuthenticationHeaderValue("Bearer")),
            HttpStatusCode.Forbidden when bearer?.Parameter?.Contains("insufficient_scope", StringComparison.OrdinalIgnoreCase) == true => new McpChallenge(bearer),
            _ => null,
        };
    }

    /// <summary>
    /// Refresh the tokens while no other connection or process does, and save them before the lock is released. When another
    /// one refreshed meanwhile, its tokens are the answer: a second refresh could end the access token it is about to use.
    /// </summary>
    private async Task<HttpResponseMessage> RefreshAsync(HttpRequestMessage request, string? refreshToken, CancellationToken cancellationToken)
    {
        using var held = await Credentials.LockRefreshAsync(Server, Config.Url, cancellationToken).ConfigureAwait(false);
        var stored = await Credentials.GetAsync(Server, Config.Url, cancellationToken).ConfigureAwait(false);
        var age = stored is null ? 0 : (int)(DateTimeOffset.UtcNow - stored.ObtainedAt).TotalSeconds;
        // The SDK may have read the new refresh token already, so its access token has to be compared too.
        if (stored?.RefreshToken is not null && (stored.RefreshToken != refreshToken
            || (!rejectedTokens.ContainsKey(stored.AccessToken) && !(stored.ExpiresIn <= age))))
        {
            return JsonResponse(request, new JsonObject
            {
                ["access_token"] = stored.AccessToken,
                ["token_type"] = stored.TokenType,
                ["refresh_token"] = stored.RefreshToken,
                ["expires_in"] = stored.ExpiresIn is { } lifetime ? Math.Max(0, lifetime - age) : null,
                ["scope"] = stored.Scope,
            });
        }
        // Once sent, the old refresh token may be spent, so the answer is awaited and saved even if the caller gives up.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var response = await base.SendAsync(request, limit.Token).ConfigureAwait(false);
        // An outage does not end the sign-in.
        if ((int)response.StatusCode is 408 or 429 or >= 500)
        {
            response.Dispose();
            throw new HttpRequestException($"The authorization server of MCP server \"{Server}\" is unavailable", null, response.StatusCode);
        }
        if (!response.IsSuccessStatusCode || stored is null) return response;
        await response.Content.LoadIntoBufferAsync(limit.Token).ConfigureAwait(false);
        if (await ParseAsync(response, limit.Token).ConfigureAwait(false) is { } tokens && Text(tokens, "access_token") is { } accessToken)
        {
            await Credentials.SetAsync(Server, Config.Url, stored with
            {
                AccessToken = accessToken,
                RefreshToken = Text(tokens, "refresh_token") ?? stored.RefreshToken,
                ExpiresIn = tokens["expires_in"] is JsonValue value && value.TryGetValue<int>(out var seconds) ? seconds : null,
                ObtainedAt = DateTimeOffset.UtcNow,
                Scope = Text(tokens, "scope") ?? stored.Scope,
            }, CancellationToken.None).ConfigureAwait(false);
        }
        return response;
    }

    /// <summary>Answer discovery requests from the configured <c>authServerMetadataUrl</c>, for servers that advertise a wrong one or none.</summary>
    private async Task<HttpResponseMessage?> AnswerDiscoveryAsync(HttpRequestMessage request, Uri metadataUrl, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!;
        var isResource = url.AbsoluteUri == resourceMetadata || url.AbsolutePath.StartsWith("/.well-known/oauth-protected-resource", StringComparison.Ordinal);
        var isServer = url.AbsolutePath.Contains("/.well-known/oauth-authorization-server", StringComparison.Ordinal)
            || url.AbsolutePath.Contains("/.well-known/openid-configuration", StringComparison.Ordinal);
        if (!isResource && !isServer) return null;
        using var fetch = new HttpRequestMessage(HttpMethod.Get, metadataUrl);
        using var response = await base.SendAsync(fetch, cancellationToken).ConfigureAwait(false);
        var metadata = response.IsSuccessStatusCode ? await ParseAsync(response, cancellationToken).ConfigureAwait(false) : null;
        if (metadata is null || Text(metadata, "issuer") is not { } issuer)
            throw new McpConfigException($"{metadataUrl} is not an authorization server metadata document (HTTP {(int)response.StatusCode})");
        return JsonResponse(request, isServer ? metadata : new JsonObject
        {
            ["resource"] = Config.Url.AbsoluteUri,
            ["authorization_servers"] = new JsonArray(issuer),
            ["scopes_supported"] = metadata["scopes_supported"]?.DeepClone(),
        });
    }

    private static async Task<JsonObject?> ParseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject json, string key) => json[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static HttpResponseMessage JsonResponse(HttpRequestMessage request, JsonObject body)
    {
        foreach (var key in body.Where(item => item.Value is null).Select(item => item.Key).ToArray()) body.Remove(key);
        return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}

/// <summary>Parses <c>application/x-www-form-urlencoded</c> text, which is also the shape of URL queries.</summary>
internal static class Form
{
    public static Dictionary<string, string> Parse(string text)
    {
        var fields = new Dictionary<string, string>();
        foreach (var pair in text.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            fields[WebUtility.UrlDecode(parts[0])] = parts.Length > 1 ? WebUtility.UrlDecode(parts[1]) : "";
        }
        return fields;
    }
}
