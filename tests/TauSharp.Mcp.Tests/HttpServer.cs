using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TauSharp.Mcp.Tests;

/// <summary>A streamable HTTP MCP server with its own OAuth authorization server, scripted for tests.</summary>
public sealed class HttpServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly ConcurrentDictionary<string, string> challenges = new();
    private string refreshToken = "";
    private readonly ConcurrentDictionary<string, bool> sessions = new();

    public string Url { get; }
    public string Origin { get; }
    public ConcurrentQueue<string> Requests { get; } = new();
    /// <summary>Answers before the server handles an MCP request.</summary>
    public Func<HttpContext, JsonNode, IResult?>? Intercept { get; set; }
    public bool RequireAuth { get; set; }
    public string? AccessToken { get; set; }
    public string? RequiredScope { get; set; }
    public string GrantedScope { get; private set; } = "";
    public bool AdvertiseAuth { get; set; } = true;
    public int ExpiresIn { get; set; } = 3600;
    public int Registrations { get; private set; }
    public int Refreshes { get; private set; }
    public HttpStatusCode? RefreshFailure { get; set; }
    /// <summary>Runs before the server answers a request for its OAuth metadata.</summary>
    public Func<Task>? BeforeDiscovery { get; set; }
    public JsonNode? Registration { get; private set; }

    private HttpServer(WebApplication app, int port)
    {
        this.app = app;
        Origin = $"http://127.0.0.1:{port}";
        Url = $"{Origin}/mcp";
    }

    public static async Task<HttpServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        HttpServer server = null!;
        app.MapPost("/mcp", (Delegate)((HttpContext context) => server.HandleAsync(context)));
        app.MapGet("/.well-known/oauth-protected-resource/mcp", async () =>
        {
            if (server.BeforeDiscovery is { } before) await before();
            return server.AdvertiseAuth ? Json(new JsonObject { ["resource"] = server.Url, ["authorization_servers"] = new JsonArray(server.Origin + "/auth"), ["scopes_supported"] = new JsonArray("read") }) : Results.NotFound();
        });
        app.MapGet("/.well-known/oauth-authorization-server/auth", () => server.AdvertiseAuth ? server.Metadata() : Results.NotFound());
        app.MapGet("/custom-metadata", () => server.Metadata());
        app.MapPost("/auth/register", async (HttpRequest request) =>
        {
            server.Registrations++;
            server.Registration = await JsonNode.ParseAsync(request.Body);
            return Json(new JsonObject { ["client_id"] = $"client-{server.Registrations}", ["redirect_uris"] = server.Registration!["redirect_uris"]!.DeepClone(), ["token_endpoint_auth_method"] = "none" });
        });
        app.MapGet("/auth/authorize", (HttpRequest request) =>
        {
            var code = Guid.NewGuid().ToString("N");
            server.challenges[code] = request.Query["code_challenge"]!;
            server.GrantedScope = request.Query["scope"]!;
            return Results.Redirect($"{request.Query["redirect_uri"]}?code={code}&state={request.Query["state"]}");
        });
        app.MapPost("/auth/token", async (HttpRequest request) => server.Token(await request.ReadFormAsync()));
        await app.StartAsync();
        server = new HttpServer(app, new Uri(app.Urls.First()).Port);
        return server;
    }

    private static IResult Json(JsonNode body, int status = 200) => Results.Text(body.ToJsonString(), "application/json", statusCode: status);

    private IResult Metadata() => Json(new JsonObject
    {
        ["issuer"] = Origin + "/auth",
        ["authorization_endpoint"] = Origin + "/auth/authorize",
        ["token_endpoint"] = Origin + "/auth/token",
        ["registration_endpoint"] = Origin + "/auth/register",
        ["response_types_supported"] = new JsonArray("code"),
        ["code_challenge_methods_supported"] = new JsonArray("S256"),
        ["token_endpoint_auth_methods_supported"] = new JsonArray("none"),
    });

    private IResult Token(IFormCollection form)
    {
        lock (challenges)
        {
            if (form["grant_type"] == "refresh_token")
            {
                Refreshes++;
                if (RefreshFailure is { } failure) return Results.StatusCode((int)failure);
                // Refresh tokens can be used once.
                if (form["refresh_token"] != refreshToken) return Json(new JsonObject { ["error"] = "invalid_grant" }, 400);
            }
            else
            {
                var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]!))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                if (!challenges.TryRemove(form["code"]!, out var expected) || expected != challenge) return Json(new JsonObject { ["error"] = "invalid_grant" }, 400);
            }
            AccessToken = Guid.NewGuid().ToString("N");
            refreshToken = Guid.NewGuid().ToString("N");
            return Json(new JsonObject { ["access_token"] = AccessToken, ["token_type"] = "Bearer", ["refresh_token"] = refreshToken, ["expires_in"] = ExpiresIn, ["scope"] = GrantedScope });
        }
    }

    private async Task<IResult> HandleAsync(HttpContext context)
    {
        var message = (await JsonNode.ParseAsync(context.Request.Body))!;
        var method = (string)message["method"]!;
        Requests.Enqueue(method);
        if (Intercept?.Invoke(context, message) is { } answer) return answer;
        if (RequireAuth && context.Request.Headers.Authorization != $"Bearer {AccessToken}")
        {
            context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{Origin}/.well-known/oauth-protected-resource/mcp\"";
            return Results.StatusCode(401);
        }
        if (message["id"] is not { } id) return Results.Accepted();
        if (method == "initialize")
        {
            var session = Guid.NewGuid().ToString("N");
            sessions[session] = true;
            context.Response.Headers["Mcp-Session-Id"] = session;
        }
        else if (!sessions.ContainsKey(context.Request.Headers["Mcp-Session-Id"].ToString())) return Results.NotFound();
        if (method == "tools/call" && RequiredScope is { } scope && !GrantedScope.Split(' ').Contains(scope))
        {
            context.Response.Headers.WWWAuthenticate = $"Bearer error=\"insufficient_scope\", scope=\"{scope}\"";
            return Results.StatusCode(403);
        }
        JsonNode result = method switch
        {
            "initialize" => new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject(), ["resources"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "http", ["version"] = "1" },
            },
            "tools/list" => new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "whoami", ["inputSchema"] = new JsonObject { ["type"] = "object" } }) },
            "tools/call" => new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = context.Request.Headers.Authorization.ToString() }) },
            "resources/list" => new JsonObject { ["resources"] = new JsonArray(new JsonObject { ["uri"] = "x://a", ["name"] = "a" }) },
            _ => new JsonObject(),
        };
        return Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });
    }

    /// <summary>Makes the server forget its sessions, as after a restart.</summary>
    public void Restart() => sessions.Clear();

    public ValueTask DisposeAsync() => app.DisposeAsync();
}
