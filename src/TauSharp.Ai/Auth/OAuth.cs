using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace TauSharp.Ai;

public enum LoginPromptKind { Text, Secret, Select, /** <summary>Paste of a code or redirect URL; cancelled when the browser callback arrives first.</summary> */ ManualCode }
public sealed record LoginOption(string Id, string Label, string? Description = null);
public sealed record LoginPrompt(LoginPromptKind Kind, string Message, string? Placeholder = null, IReadOnlyList<LoginOption>? Options = null);

/// <summary>What a login flow needs from the user interface.</summary>
public interface ILoginInteraction
{
    /// <summary>Returns the entered text or the id of the selected option. Throws <see cref="OperationCanceledException"/> on cancel.</summary>
    Task<string> PromptAsync(LoginPrompt prompt, CancellationToken ct);
    void ShowUrl(string url, string? instructions = null);
    void ShowDeviceCode(string userCode, string verificationUri, string? completeUri = null);
    void Progress(string message);
}

/// <summary>How one request authenticates.</summary>
public sealed record RequestAuth(string? ApiKey = null, IReadOnlyDictionary<string, string?>? Headers = null, string? BaseUrl = null, IReadOnlyDictionary<string, string>? Env = null, string? Source = null);

/// <summary>An OAuth login. Refreshes run under the credential store's lock.</summary>
public interface IOAuthFlow
{
    string Name { get; }
    string LoginLabel => $"Sign in with {Name}";
    bool IsSubscription => false;
    Task<Credential> LoginAsync(ILoginInteraction ui, CancellationToken ct);
    Task<Credential> RefreshAsync(Credential credential, CancellationToken ct);
    RequestAuth ToAuth(Credential credential) => new(credential.Access, Source: "OAuth");
}

public static class OAuthTools
{
    public static string Random(int bytes = 32) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static (string Verifier, string Challenge) Pkce()
    {
        var v = Random();
        return (v, Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(v))).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
    }

    public static string Query(IEnumerable<KeyValuePair<string, string?>> values) =>
        string.Join('&', values.Where(v => v.Value is not null).Select(v => Uri.EscapeDataString(v.Key) + "=" + Uri.EscapeDataString(v.Value!)));

    public static Dictionary<string, string> ParseQuery(string q)
    {
        var r = new Dictionary<string, string>();
        foreach (var part in q.TrimStart('?', '#').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            r[Uri.UnescapeDataString(kv[0].Replace('+', ' '))] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
        }
        return r;
    }

    public static async Task<JsonNode> PostFormAsync(string url, IEnumerable<KeyValuePair<string, string?>> form, CancellationToken ct, bool allowError = false)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form.Where(f => f.Value is not null)!) };
        req.Headers.Accept.ParseAdd("application/json");
        using var res = await ProviderHttp.Client().SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        JsonNode? body = null;
        try { body = JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { }
        if (body is JsonObject && (res.IsSuccessStatusCode || allowError)) return body;
        throw new ProviderException($"OAuth request failed ({(int)res.StatusCode}): {ProviderHttp.Summarize(text)}", (int)res.StatusCode);
    }

    /// <summary>
    /// Waits for the browser redirect on a loopback port, or for the user to paste the redirect URL. Returns its query parameters.
    /// </summary>
    public static async Task<Dictionary<string, string>> AuthorizeAsync(LoopbackServer server, string authorizeUrl, string? state, ILoginInteraction ui, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ui.ShowUrl(authorizeUrl, "Complete the sign-in in your browser. If the browser runs on another machine, paste the final redirect URL here.");
        var callback = server.WaitAsync(state, cts.Token);
        var manual = ui.PromptAsync(new(LoginPromptKind.ManualCode, "Paste the authorization code or redirect URL:", server.RedirectUri), cts.Token);
        try
        {
            var first = await Task.WhenAny(callback, manual);
            Dictionary<string, string> q;
            if (first == callback) q = await callback;
            else
            {
                var input = (await manual).Trim();
                if (input.Length == 0) throw new ProviderException("Missing authorization code");
                var at = input.IndexOf('?');
                if (at >= 0) q = ParseQuery(input[(at + 1)..].Split('#')[0]);
                else if (input.Contains("code=")) q = ParseQuery(input);
                else { var p = input.Split('#', 2); q = new() { ["code"] = p[0] }; if (p.Length > 1) q["state"] = p[1]; }
                if (state is not null && q.TryGetValue("state", out var s) && s != state) throw new ProviderException("OAuth state mismatch");
            }
            if (q.TryGetValue("error", out var error)) throw new ProviderException($"Authorization failed: {q.GetValueOrDefault("error_description", error)}");
            if (!q.ContainsKey("code")) throw new ProviderException("Missing authorization code");
            return q;
        }
        finally { await cts.CancelAsync(); _ = callback.ContinueWith(t => t.Exception, TaskScheduler.Default); _ = manual.ContinueWith(t => t.Exception, TaskScheduler.Default); }
    }

    /// <summary>Polls a device-code token endpoint as RFC 8628 describes.</summary>
    public static async Task<JsonNode> PollDeviceAsync(Func<Task<JsonNode>> poll, double intervalSeconds, double expiresSeconds, CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(expiresSeconds);
        var interval = Math.Max(1, intervalSeconds);
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            var r = await poll();
            switch (r.Get("error").Str())
            {
                case null: return r;
                case "authorization_pending": break;
                case "slow_down": interval = r.Get("interval").Num() is > 0 and var i ? i : interval + 5; break;
                case var e: throw new ProviderException("Device login failed: " + (r.Get("error_description").Str() ?? e));
            }
        }
        throw new TimeoutException("Device login timed out");
    }

    public static Credential FromTokenResponse(JsonNode token, string? oldRefresh = null)
    {
        var access = token.Get("access_token").Str() ?? throw new ProviderException("OAuth response has no access token");
        return Credential.OAuth(access, token.Get("refresh_token").Str() ?? oldRefresh, token.Get("expires_in").Num() is { } s ? DateTimeOffset.UtcNow.AddSeconds(s) : null);
    }
}

/// <summary>A one-shot HTTP listener on the loopback interface for OAuth redirects.</summary>
public sealed class LoopbackServer : IDisposable
{
    readonly TcpListener _listener;
    readonly string _path;
    public string RedirectUri { get; }

    /// <param name="port">0 picks a free port.</param>
    public LoopbackServer(int port = 0, string path = "/callback", string host = "127.0.0.1")
    {
        _path = path;
        _listener = new TcpListener(IPAddress.Loopback, port);
        try { _listener.Start(); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse) { throw new ProviderException($"Port {port} is in use, probably by an unfinished login. Cancel that login and try again."); }
        RedirectUri = $"http://{host}:{((IPEndPoint)_listener.LocalEndpoint).Port}{path}";
    }

    public async Task<Dictionary<string, string>> WaitAsync(string? state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await _listener.AcceptTcpClientAsync(ct);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(TimeSpan.FromSeconds(5)); // browsers open spare connections that never send a request
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                var line = await reader.ReadLineAsync(stop.Token) ?? "";
                while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                var target = line.Split(' ') is { Length: >= 2 } p && p[0] == "GET" ? p[1] : "";
                var at = target.IndexOf('?');
                var q = at < 0 ? [] : OAuthTools.ParseQuery(target[(at + 1)..]);
                var ok = (at < 0 ? target : target[..at]) == _path;
                var good = ok && (state is null || q.GetValueOrDefault("state") == state) && (q.ContainsKey("code") || q.ContainsKey("error"));
                var text = !ok ? "Not found." : !good ? "This sign-in link is not valid here." : q.ContainsKey("error") ? "The sign-in was not completed. You can close this page." : "Signed in. You can close this page.";
                var html = $"<!doctype html><meta charset=utf-8><title>tausharp</title><body style='font:16px system-ui;margin:20vh auto;max-width:30em;text-align:center'>{text}";
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {(good ? "200 OK" : ok ? "400 Bad Request" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(html)}\r\nConnection: close\r\n\r\n{html}"), stop.Token);
                if (good) return q;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
        }
    }

    public void Dispose() => _listener.Stop();
}

/// <summary>
/// A login configured by data, for providers that issued you a client id. Set as <c>oauth</c> of a <c>models.json</c> provider:
/// <c>{"clientId", "authorizeUrl" or "deviceUrl", "tokenUrl", "scope", "redirectPort", "redirectPath", "params", "clientSecret"}</c>.
/// </summary>
public sealed class ConfiguredOAuthFlow(string name, JsonObject config) : IOAuthFlow
{
    public string Name => config.Get("name").Str() ?? name;
    public bool IsSubscription => config.Get("subscription").Bool() ?? false;

    string Need(string key) => config.Get(key).Str() is { } v ? ConfigValue.ResolveOrThrow(v, $"oauth.{key} of {name}") : throw new ProviderException($"oauth.{key} is missing for provider {name}");
    string? Maybe(string key) => config.Get(key).Str() is null ? null : Need(key);
    IEnumerable<KeyValuePair<string, string?>> Params() => (config.Get("params") as JsonObject ?? []).Select(p => KeyValuePair.Create(p.Key, p.Value.Str()));

    public async Task<Credential> LoginAsync(ILoginInteraction ui, CancellationToken ct)
    {
        if (Maybe("deviceUrl") is { } deviceUrl)
        {
            var d = await OAuthTools.PostFormAsync(deviceUrl, [new("client_id", Need("clientId")), new("scope", Maybe("scope")), .. Params()], ct);
            var code = d.Get("device_code").Str() ?? throw new ProviderException("Device authorization response has no device_code");
            ui.ShowDeviceCode(d.Get("user_code").Str() ?? "", d.Get("verification_uri").Str() ?? d.Get("verification_url").Str() ?? "", d.Get("verification_uri_complete").Str());
            var token = await OAuthTools.PollDeviceAsync(() => OAuthTools.PostFormAsync(Need("tokenUrl"),
                [new("grant_type", "urn:ietf:params:oauth:grant-type:device_code"), new("client_id", Need("clientId")), new("client_secret", Maybe("clientSecret")), new("device_code", code)], ct, true),
                d.Get("interval").Num() ?? 5, d.Get("expires_in").Num() ?? 900, ct);
            return OAuthTools.FromTokenResponse(token);
        }
        var (verifier, challenge) = OAuthTools.Pkce();
        var state = OAuthTools.Random();
        using var server = new LoopbackServer(config.Get("redirectPort").Int() ?? 0, config.Get("redirectPath").Str() ?? "/callback", config.Get("redirectHost").Str() ?? "127.0.0.1");
        var url = Need("authorizeUrl") + "?" + OAuthTools.Query([new("response_type", "code"), new("client_id", Need("clientId")), new("redirect_uri", server.RedirectUri),
            new("scope", Maybe("scope")), new("state", state), new("code_challenge", challenge), new("code_challenge_method", "S256"), .. Params()]);
        var q = await OAuthTools.AuthorizeAsync(server, url, state, ui, ct);
        ui.Progress("Exchanging the authorization code for tokens...");
        return OAuthTools.FromTokenResponse(await OAuthTools.PostFormAsync(Need("tokenUrl"), [new("grant_type", "authorization_code"), new("client_id", Need("clientId")),
            new("client_secret", Maybe("clientSecret")), new("code", q["code"]), new("code_verifier", verifier), new("redirect_uri", server.RedirectUri)], ct));
    }

    public async Task<Credential> RefreshAsync(Credential c, CancellationToken ct) =>
        OAuthTools.FromTokenResponse(await OAuthTools.PostFormAsync(Need("tokenUrl"), [new("grant_type", "refresh_token"), new("client_id", Need("clientId")),
            new("client_secret", Maybe("clientSecret")), new("refresh_token", c.Refresh ?? throw new ProviderException("No refresh token; log in again"))], ct), c.Refresh);
}

/// <summary>OpenRouter's public PKCE flow. It yields a permanent, user-controlled API key.</summary>
public sealed class OpenRouterOAuth : IOAuthFlow
{
    public string Name => "OpenRouter";
    public async Task<Credential> LoginAsync(ILoginInteraction ui, CancellationToken ct)
    {
        var (verifier, challenge) = OAuthTools.Pkce();
        // OpenRouter sends no state, so an unguessable path keeps stray requests from completing the login.
        using var server = new LoopbackServer(0, "/oauth/callback/" + Guid.NewGuid());
        var q = await OAuthTools.AuthorizeAsync(server, "https://openrouter.ai/auth?" + OAuthTools.Query([new("callback_url", server.RedirectUri), new("code_challenge", challenge), new("code_challenge_method", "S256")]), null, ui, ct);
        using var content = new StringContent(new JsonObject { ["code"] = q["code"], ["code_verifier"] = verifier, ["code_challenge_method"] = "S256" }.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await ProviderHttp.Client().PostAsync("https://openrouter.ai/api/v1/auth/keys", content, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new ProviderException($"OpenRouter key exchange failed ({(int)res.StatusCode}): {ProviderHttp.Summarize(text)}");
        return Credential.OAuth(JsonNode.Parse(text).Get("key").Str() ?? throw new ProviderException("OpenRouter returned no key"), null, null);
    }
    public Task<Credential> RefreshAsync(Credential c, CancellationToken ct) => Task.FromResult(c);
}

/// <summary>Sign in with ChatGPT for the public OpenAI API. Each login registers its own client, so no client id is built in.</summary>
public sealed class ChatGptOAuth(Func<string> deviceId) : IOAuthFlow
{
    const string Token = "https://auth.openai.com/api/accounts/oauth/token", Resource = "https://api.openai.com/v1", Direct = "chatgpt.tokens.use.direct";
    public string Name => "OpenAI (ChatGPT subscription)";
    public string LoginLabel => "Sign in with ChatGPT";
    public bool IsSubscription => true;

    public async Task<Credential> LoginAsync(ILoginInteraction ui, CancellationToken ct)
    {
        var (verifier, challenge) = OAuthTools.Pkce();
        var state = OAuthTools.Random();
        using var server = new LoopbackServer(1455, "/auth/callback");
        var q = await OAuthTools.AuthorizeAsync(server, "https://auth.openai.com/api/accounts/authorize?" + OAuthTools.Query([
            new("client_id", "dynamic_agent_client"), new("agent_name_hint", "tausharp"), new("ext_agent_host_id", "urn:uuid:" + deviceId()), new("response_type", "code"),
            new("redirect_uri", server.RedirectUri), new("resource", Resource), new("scope", "openid profile email offline_access resource.invoke " + Direct),
            new("state", state), new("code_challenge", challenge), new("code_challenge_method", "S256"), new("nonce", OAuthTools.Random())]), state, ui, ct);
        var client = q.GetValueOrDefault("client_id") ?? throw new ProviderException("The callback did not contain an issued client id. Paste the full redirect URL.");
        ui.Progress("Exchanging the authorization code for tokens...");
        return Make(await OAuthTools.PostFormAsync(Token, [new("grant_type", "authorization_code"), new("client_id", client), new("code", q["code"]),
            new("code_verifier", verifier), new("redirect_uri", server.RedirectUri), new("resource", Resource)], ct), client, null);
    }

    public async Task<Credential> RefreshAsync(Credential c, CancellationToken ct)
    {
        var client = c.GetExtra("clientId") ?? throw new ProviderException("The stored credential has no client id; log in again");
        return Make(await OAuthTools.PostFormAsync(Token, [new("grant_type", "refresh_token"), new("client_id", client), new("refresh_token", c.Refresh), new("resource", Resource)], ct), client, c.Refresh);
    }

    static Credential Make(JsonNode token, string client, string? refresh)
    {
        if (token.Get("scope").Str()?.Split(' ').Contains(Direct) != true) throw new ProviderException($"The grant did not include {Direct}");
        var c = OAuthTools.FromTokenResponse(token, refresh);
        c.SetExtra("clientId", client);
        return c;
    }
}
