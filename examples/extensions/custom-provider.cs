/// <summary>Adds a server that speaks an API TauSharp knows, and asks it for its models. For a new protocol, implement <c>IChatApi</c> and call <c>RegisterChatApi</c>.</summary>
public class CustomProvider : IExtension
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    public async Task InitializeAsync(IExtensionApi tau)
    {
        var url = Environment.GetEnvironmentVariable("MY_SERVER_URL") ?? "http://localhost:8000/v1";
        JsonArray models;
        try { models = [.. JsonNode.Parse(await Http.GetStringAsync(url + "/models"))!["data"]!.AsArray().Select(m => new JsonObject { ["id"] = (string)m!["id"]!, ["contextWindow"] = 128_000 })]; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return; } // The server is not running.
        tau.RegisterProvider("my-server", new JsonObject { ["name"] = "My server", ["baseUrl"] = url, ["api"] = "openai-completions", ["models"] = models });
    }
}
