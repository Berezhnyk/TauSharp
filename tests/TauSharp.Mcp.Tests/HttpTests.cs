using System.Net;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;

namespace TauSharp.Mcp.Tests;

public sealed class HttpTests : IDisposable
{
    private readonly Workspace workspace = new();
    public void Dispose() => workspace.Dispose();

    private McpServerConnection Connect(HttpServer server, string extra = "", string name = "test") => workspace.Connect($$"""{ "url": "{{server.Url}}" {{extra}} }""", name);

    /// <summary>A browser that approves at once. Records the authorization page's address.</summary>
    private static McpSignInPrompt Browser(List<Uri> opened) => new()
    {
        ShowAuthorizationUrl = url =>
        {
            opened.Add(url);
            _ = Task.Run(async () =>
            {
                using var browser = new HttpClient();
                return await browser.GetStringAsync(url);
            });
        },
    };

    [Fact]
    public async Task Sends_headers_and_survives_a_server_restart()
    {
        await using var server = await HttpServer.StartAsync();
        await using var connection = Connect(server, """, "headers": { "Authorization": "!echo Token abc" }""");
        Assert.Equal("Token abc", (await connection.CallToolAsync("whoami", [])).Text());
        Assert.Null(connection.OAuthUrl);
        server.Restart();
        Assert.Equal("Token abc", (await connection.CallToolAsync("whoami", [])).Text());
        Assert.Equal(2, server.Requests.Count(method => method == "initialize"));
        Assert.DoesNotContain("server/discover", server.Requests);
    }

    [Fact]
    public async Task Retries_transient_errors_but_not_tool_calls()
    {
        await using var server = await HttpServer.StartAsync();
        var failures = 0;
        server.Intercept = (_, message) => (string?)message["method"] is "initialize" or "resources/list" or "tools/call" && failures++ % 2 == 0 ? Results.StatusCode(503) : null;
        await using var connection = Connect(server);
        await connection.ConnectAsync();
        Assert.Equal("x://a", Assert.Single((await connection.ListResourcesAsync(null)).Resources).Uri);
        await Assert.ThrowsAsync<McpException>(() => connection.CallToolAsync("whoami", []));
        Assert.Single(server.Requests, "tools/call");
        Assert.Equal(McpServerState.Connected, connection.State);
    }

    [Fact]
    public async Task Signs_in_refreshes_and_signs_out()
    {
        await using var server = await HttpServer.StartAsync();
        server.RequireAuth = true;
        await using var connection = Connect(server);
        await Assert.ThrowsAsync<McpSignInRequiredException>(() => connection.ConnectAsync());
        Assert.Equal(McpServerState.NeedsAuth, connection.State);
        Assert.Equal(0, server.Registrations);

        var opened = new List<Uri>();
        await connection.SignInAsync(Browser(opened));
        await connection.ReconnectAsync();
        Assert.Equal($"Bearer {server.AccessToken}", (await connection.CallToolAsync("whoami", [])).Text());
        Assert.Contains("scope=read", opened[0].Query);
        Assert.Equal("tausharp", (string?)server.Registration!["client_name"]);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(workspace.App.CredentialsPath));

        // The server revokes the access token: it is refreshed without the user.
        server.AccessToken = "revoked";
        Assert.StartsWith("Bearer ", (await connection.CallToolAsync("whoami", [])).Text());
        Assert.Equal(1, server.Refreshes);

        // Another process with the stored credentials.
        server.AccessToken = "revoked";
        await using (var other = Connect(server)) await other.ConnectAsync();
        Assert.Equal(2, server.Refreshes);
        Assert.Equal(1, server.Registrations);
        Assert.Single(opened);

        Assert.True(await connection.SignOutAsync());
        Assert.Equal(McpServerState.NeedsAuth, connection.State);
        await Assert.ThrowsAsync<McpSignInRequiredException>(() => connection.ConnectAsync());
        Assert.False(await connection.SignOutAsync());
    }

    [Fact]
    public async Task Concurrent_connections_do_not_spend_a_refresh_token_twice()
    {
        await using var server = await HttpServer.StartAsync();
        server.RequireAuth = true;
        await using var first = Connect(server);
        await using var second = Connect(server);
        await first.SignInAsync(Browser([]));
        await Task.WhenAll(first.ConnectAsync(), second.ConnectAsync());
        for (var round = 0; round < 3; round++)
        {
            server.AccessToken = "revoked";
            await Task.WhenAll(first.CallToolAsync("whoami", []), second.CallToolAsync("whoami", []));
        }
        Assert.Equal(McpServerState.Connected, first.State);
        Assert.Equal(McpServerState.Connected, second.State);
    }

    [Fact]
    public async Task A_late_refresh_keeps_the_tokens_of_another_connection()
    {
        await using var server = await HttpServer.StartAsync();
        server.RequireAuth = true;
        await using var first = Connect(server);
        await using var second = Connect(server);
        await first.SignInAsync(Browser([]));
        await second.ConnectAsync();
        server.AccessToken = "revoked";

        // The first connection is told that its token is invalid, but gets to the refresh only after the second one did.
        var waiting = new TaskCompletionSource();
        var refreshed = new TaskCompletionSource();
        server.BeforeDiscovery = () =>
        {
            server.BeforeDiscovery = null;
            waiting.SetResult();
            return refreshed.Task;
        };
        var late = first.CallToolAsync("whoami", []);
        await waiting.Task;
        await second.CallToolAsync("whoami", []);
        var token = server.AccessToken;
        refreshed.SetResult();
        await late;
        Assert.Equal(1, server.Refreshes);
        Assert.Equal(token, server.AccessToken);
    }

    [Fact]
    public async Task An_authorization_server_outage_does_not_end_the_sign_in()
    {
        await using var server = await HttpServer.StartAsync();
        server.RequireAuth = true;
        await using var connection = Connect(server);
        await connection.SignInAsync(Browser([]));
        server.AccessToken = "revoked";
        server.RefreshFailure = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<McpException>(() => connection.ConnectAsync());
        Assert.Equal(McpServerState.Failed, connection.State);
        server.RefreshFailure = null;
        await connection.ConnectAsync();

        server.AccessToken = "revoked";
        server.RefreshFailure = HttpStatusCode.BadRequest;
        await Assert.ThrowsAsync<McpSignInRequiredException>(() => connection.CallToolAsync("whoami", []));
        Assert.Equal(McpServerState.NeedsAuth, connection.State);
    }

    [Fact]
    public async Task Asks_again_for_more_scope_with_the_same_client()
    {
        await using var server = await HttpServer.StartAsync();
        server.RequireAuth = true;
        await using var connection = Connect(server);
        await connection.SignInAsync(Browser([]));
        await connection.ConnectAsync();
        server.RequiredScope = "write";
        await Assert.ThrowsAsync<McpSignInRequiredException>(() => connection.CallToolAsync("whoami", []));
        var opened = new List<Uri>();
        await connection.SignInAsync(Browser(opened));
        await connection.ReconnectAsync();
        await connection.CallToolAsync("whoami", []);
        Assert.Contains("write", server.GrantedScope);
        Assert.Contains("read", server.GrantedScope);
        Assert.Equal(1, server.Registrations);
    }

    [Fact]
    public async Task Uses_configured_metadata_scope_name_and_port()
    {
        await using var server = await HttpServer.StartAsync();
        server.RequireAuth = true;
        server.AdvertiseAuth = false;
        await using var connection = Connect(server, $$""", "oauth": { "authServerMetadataUrl": "{{server.Origin}}/custom-metadata", "scope": "a b", "clientName": "Other", "callbackUrl": "http://localhost/cb" }""");
        var opened = new List<Uri>();
        await connection.SignInAsync(Browser(opened));
        await connection.ConnectAsync();
        Assert.Equal("a b", server.GrantedScope);
        Assert.Equal("Other", (string?)server.Registration!["client_name"]);
        Assert.Matches(@"^http://localhost:\d+/cb$", (string?)server.Registration["redirect_uris"]![0]);
    }

    [Fact]
    public async Task Accepts_a_pasted_redirect_and_can_be_cancelled()
    {
        await using var server = await HttpServer.StartAsync();
        server.RequireAuth = true;
        await using var connection = Connect(server);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.SignInAsync(new McpSignInPrompt { ShowAuthorizationUrl = _ => { }, PromptForRedirectUrl = _ => Task.FromResult<string?>("") }));
        Uri? page = null;
        await connection.SignInAsync(new McpSignInPrompt
        {
            ShowAuthorizationUrl = url => page = url,
            PromptForRedirectUrl = async _ =>
            {
                using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
                return (await browser.GetAsync(page)).Headers.Location!.AbsoluteUri;
            },
        });
        await connection.ConnectAsync();
        using var timeout = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.SignInAsync(new McpSignInPrompt { ShowAuthorizationUrl = _ => { } }, timeout.Token));
    }

    [Fact]
    public async Task Sends_the_current_provider_token()
    {
        await using var server = await HttpServer.StartAsync();
        server.RequireAuth = true;
        server.AccessToken = "one";
        var token = "one";
        await using var connection = workspace.Connect($$"""{ "url": "{{server.Url}}", "auth": { "provider": "acme" } }""", providerToken: (provider, _) => Task.FromResult<string?>(provider == "acme" ? token : null));
        Assert.Equal("Bearer one", (await connection.CallToolAsync("whoami", [])).Text());
        server.AccessToken = token = "two";
        Assert.Equal("Bearer two", (await connection.CallToolAsync("whoami", [])).Text());
        token = "expired";
        var error = await Assert.ThrowsAsync<McpSignInRequiredException>(() => connection.CallToolAsync("whoami", []));
        Assert.Contains("/login acme", error.Message);
    }

    [Fact]
    public async Task Reports_a_wrong_url()
    {
        await using var server = await HttpServer.StartAsync();
        await using var connection = workspace.Connect($$"""{ "url": "{{server.Origin}}/wrong" }""");
        await Assert.ThrowsAsync<McpException>(() => connection.ConnectAsync());
        Assert.Contains("404", connection.Error);
    }
}
