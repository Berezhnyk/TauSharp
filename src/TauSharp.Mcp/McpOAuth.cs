using System.Net;
using System.Net.Sockets;
using System.Text;
using ModelContextProtocol.Authentication;

namespace TauSharp.Mcp;

/// <summary>How a sign-in talks to the user.</summary>
public sealed record McpSignInPrompt
{
    /// <summary>Show the authorization page's address and open it in a browser.</summary>
    public required Action<Uri> ShowAuthorizationUrl { get; init; }

    /// <summary>
    /// Ask for the address the browser was redirected to, for when it cannot reach this machine, such as over SSH.
    /// Cancelled once the browser gets through. Null cancels the sign-in. When not set, only the browser can finish it.
    /// </summary>
    public Func<CancellationToken, Task<string?>>? PromptForRedirectUrl { get; init; }
}

/// <summary>OAuth settings of the MCP SDK for a server, with tokens kept in the credential store.</summary>
internal static class McpOAuth
{
    private static readonly Uri DefaultRedirect = new("http://127.0.0.1/callback");

    /// <summary>Options for connections, which use and refresh stored tokens but never start a sign-in.</summary>
    public static ClientOAuthOptions ForConnection(McpApp app, string server, McpHttpServerConfig config, string? clientSecret, McpCredentialStore store) =>
        Create(app, config, clientSecret, DefaultRedirect, new TokenCache(store, server, config.Url, null), null,
            (_, _) => throw new McpSignInRequiredException($"MCP server \"{server}\" requires sign-in"));

    /// <summary>Options for a sign-in through the browser.</summary>
    public static ClientOAuthOptions ForSignIn(McpApp app, McpHttpServerConfig config, string? clientSecret, TokenCache cache, McpChallenge? challenge, LoopbackCallback callback, McpSignInPrompt prompt) =>
        Create(app, config, clientSecret, callback.RedirectUri, cache, challenge, (context, cancellationToken) => callback.AuthorizeAsync(context.AuthorizationUri, prompt, cancellationToken));

    private static ClientOAuthOptions Create(
        McpApp app, McpHttpServerConfig config, string? clientSecret, Uri redirect, TokenCache cache, McpChallenge? challenge,
        Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>> authorize)
    {
        var oauth = config.OAuth ?? new McpOAuthConfig();
        var useDocument = oauth.ClientRegistration == McpClientRegistration.Cimd
            || (oauth.ClientRegistration == McpClientRegistration.Auto && oauth.ClientName is null && McpServerConfig.IsMetadataDocumentCallback(redirect));
        return new ClientOAuthOptions
        {
            RedirectUri = redirect,
            ClientId = oauth.ClientId,
            ClientSecret = clientSecret,
            ClientMetadataDocumentUri = useDocument ? app.ClientMetadataDocument : null,
            DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = oauth.ClientName ?? app.Name },
            ScopeSelector = advertised =>
            {
                var requested = Split(challenge?.Scope);
                var scopes = oauth.Scope is { } configured ? Split(configured).Concat(requested) : (advertised ?? []).Concat(requested);
                // Scopes granted before stay granted when the server asks for more.
                return [.. scopes.Concat(Split(cache.PreviousScope)).Distinct()];
            },
            AuthorizationCallbackHandler = (context, cancellationToken) => authorize(context, cancellationToken),
            TokenCache = cache,
        };
    }

    private static string[] Split(string? scopes) => scopes?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
}

/// <summary>
/// The SDK's view of a server's stored credentials. During a sign-in (<paramref name="signInRedirect"/> set) it holds back the
/// old tokens, so that the user is asked again, but still offers the registered client when its redirect URI fits.
/// </summary>
internal sealed class TokenCache(McpCredentialStore store, string server, Uri url, Uri? signInRedirect) : ITokenCache
{
    /// <summary>Whether a sign-in stored new tokens.</summary>
    public bool Stored { get; private set; }
    public string? PreviousScope { get; init; }

    public async ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
    {
        if (await store.GetAsync(server, url, cancellationToken).ConfigureAwait(false) is not { } stored) return null;
        var hold = signInRedirect is not null && !Stored;
        if (hold && stored.RedirectUri != signInRedirect!.OriginalString) return null;
        return new TokenContainer
        {
            TokenType = stored.TokenType,
            AccessToken = hold ? "" : stored.AccessToken,
            RefreshToken = hold ? null : stored.RefreshToken,
            ExpiresIn = hold ? 0 : stored.ExpiresIn,
            ObtainedAt = stored.ObtainedAt,
            Scope = stored.Scope,
            ClientId = stored.ClientId,
            ClientSecret = stored.ClientSecret,
            TokenEndpointAuthMethod = stored.TokenEndpointAuthMethod,
            AuthorizationServer = stored.AuthorizationServer,
        };
    }

    public async ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        // Connections only refresh, and the HTTP handler saved those tokens while it held the refresh lock.
        if (signInRedirect is null) return;
        await store.SetAsync(server, url, new McpCredentials
        {
            TokenType = tokens.TokenType,
            AccessToken = tokens.AccessToken,
            RefreshToken = tokens.RefreshToken,
            ExpiresIn = tokens.ExpiresIn,
            ObtainedAt = tokens.ObtainedAt,
            Scope = tokens.Scope,
            ClientId = tokens.ClientId,
            ClientSecret = tokens.ClientSecret,
            TokenEndpointAuthMethod = tokens.TokenEndpointAuthMethod,
            AuthorizationServer = tokens.AuthorizationServer,
            RedirectUri = signInRedirect.OriginalString,
        }, cancellationToken).ConfigureAwait(false);
        Stored = true;
    }
}

/// <summary>Listens on the loopback redirect URI for the browser's return from the authorization page.</summary>
internal sealed class LoopbackCallback : IDisposable
{
    private readonly TcpListener listener;

    public Uri RedirectUri { get; }

    private LoopbackCallback(TcpListener listener, Uri redirectUri) => (this.listener, RedirectUri) = (listener, redirectUri);

    /// <param name="previous">Redirect URI of the last sign-in, whose port is used again when it is free.</param>
    public static LoopbackCallback Listen(McpOAuthConfig? oauth, string? previous)
    {
        var configured = oauth?.CallbackUrl;
        var template = new Uri(configured ?? "http://127.0.0.1/callback");
        // `IsDefaultPort` cannot tell an explicit port 80 from none.
        var hasPort = configured is not null && System.Text.RegularExpressions.Regex.IsMatch(configured, @"^http://(\[::1\]|[^:/]+):\d+");
        var fixedPort = hasPort ? template.Port : oauth?.CallbackPort;
        var address = template.Host == "[::1]" ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        if (fixedPort is null && previous is not null && Uri.TryCreate(previous, UriKind.Absolute, out var last)
            && last.Host == template.Host && last.AbsolutePath == template.AbsolutePath)
        {
            try
            {
                return Start(last.Port, last);
            }
            catch (SocketException)
            {
                // Taken by another program; use a free port.
            }
        }
        return Start(fixedPort ?? 0, hasPort ? template : null);

        LoopbackCallback Start(int port, Uri? exact)
        {
            var listener = new TcpListener(address, port);
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            return new LoopbackCallback(listener, exact ?? new Uri($"http://{template.Host}:{port}{template.AbsolutePath}"));
        }
    }

    /// <summary>Send the user to the authorization page and wait for the redirect or its pasted address.</summary>
    public async Task<AuthorizationResult?> AuthorizeAsync(Uri authorizationUrl, McpSignInPrompt prompt, CancellationToken cancellationToken)
    {
        var state = Form.Parse(authorizationUrl.Query).GetValueOrDefault("state");
        using var done = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var browser = AcceptAsync(state, done.Token);
        prompt.ShowAuthorizationUrl(authorizationUrl);
        Task<Dictionary<string, string>>? pasted = prompt.PromptForRedirectUrl is { } ask ? PastedAsync(ask, done.Token) : null;
        try
        {
            Task<Dictionary<string, string>>[] answers = pasted is null ? [browser] : [browser, pasted];
            var first = await Task.WhenAny(answers).ConfigureAwait(false);
            var fields = await first.ConfigureAwait(false);
            if (fields.TryGetValue("error", out var error))
                throw new InvalidOperationException($"the authorization server answered {error}{(fields.GetValueOrDefault("error_description") is { Length: > 0 } text ? $": {text}" : "")}");
            return new AuthorizationResult { Code = fields.GetValueOrDefault("code"), State = fields.GetValueOrDefault("state"), Iss = fields.GetValueOrDefault("iss") };
        }
        finally
        {
            await done.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(browser, pasted ?? Task.CompletedTask).ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
        }
    }

    private static async Task<Dictionary<string, string>> PastedAsync(Func<CancellationToken, Task<string?>> ask, CancellationToken cancellationToken)
    {
        var text = (await ask(cancellationToken).ConfigureAwait(false))?.Trim();
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(text)) throw new OperationCanceledException("Sign-in cancelled");
        return Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Query != ""
            ? Form.Parse(url.Query)
            : throw new InvalidOperationException("the pasted text is not the address the browser was redirected to");
    }

    private async Task<Dictionary<string, string>> AcceptAsync(string? state, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var target = (await reader.ReadLineAsync(limit.Token).ConfigureAwait(false))?.Split(' ') is ["GET", var path, ..] ? path : "";
                while (await reader.ReadLineAsync(limit.Token).ConfigureAwait(false) is { Length: > 0 })
                {
                }
                var query = target.Split('?', 2);
                var fields = query.Length > 1 ? Form.Parse(query[1]) : [];
                // Anything can request this address; only the authorization server's answer carries the state.
                var accepted = query[0] == RedirectUri.AbsolutePath && fields.GetValueOrDefault("state") == state
                    && (fields.ContainsKey("code") || fields.ContainsKey("error"));
                var (status, message) = !accepted ? ("404 Not Found", "Nothing here.")
                    : fields.ContainsKey("error") ? ("200 OK", "Sign-in failed. Return to the terminal for details.")
                    : ("200 OK", "Signed in to the MCP server. You can close this page.");
                var body = $"<!doctype html><meta charset=\"utf-8\"><title>MCP sign-in</title><p style=\"font:16px system-ui;margin:3em\">{message}</p>";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}"), limit.Token).ConfigureAwait(false);
                if (accepted) return fields;
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is IOException or OperationCanceledException)
            {
                // A connection that sends no request, such as a browser's preconnect.
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    public void Dispose() => listener.Dispose();
}
