// A scripted MCP server over stdio. The first argument selects how it behaves.
using System.Text.Json.Nodes;

var mode = args.FirstOrDefault() ?? "normal";
if (mode == "crash")
{
    Console.Error.WriteLine("missing API key");
    return 3;
}
var tools = new JsonArray(Tool("echo"), Tool("env"), Tool("slow"), Tool("grow"), Tool("die"), Tool("fail"));
if (args.Contains("--startup-file")) File.AppendAllText(args[^1], "started\n");

while (Console.ReadLine() is { } line)
{
    var message = JsonNode.Parse(line)!;
    if (message["id"] is not { } id) continue;
    var parameters = message["params"];
    switch ((string?)message["method"])
    {
        case "initialize" when mode == "stateless":
            Error(id, -32601, "initialize is not supported");
            return 0;
        case "initialize" when mode == "ignore-initialize":
            break;
        case "initialize":
            Reply(id, new JsonObject
            {
                ["protocolVersion"] = mode == "old" ? "2024-11-05" : "2025-11-25",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true }, ["logging"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
                ["instructions"] = "Rules:\nEchoes things",
            });
            break;
        // Older servers never answer requests they do not know.
        case "server/discover" when mode != "stateless":
            break;
        case "server/discover":
            Reply(id, new JsonObject
            {
                ["resultType"] = "complete",
                ["supportedVersions"] = new JsonArray("2026-07-28"),
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } },
                ["ttlMs"] = 0,
                ["cacheScope"] = "private",
            });
            break;
        case "subscriptions/listen":
            tools.Add(Tool("late"));
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/tools/list_changed" });
            break;
        case "tools/list":
            Reply(id, new JsonObject { ["resultType"] = "complete", ["tools"] = tools.DeepClone(), ["ttlMs"] = 0, ["cacheScope"] = "private" });
            break;
        case "tools/call":
            Call(id, parameters!);
            break;
        default:
            Error(id, -32601, "Method not found");
            break;
    }
}
return 0;

void Call(JsonNode id, JsonNode parameters)
{
    var arguments = parameters["arguments"];
    switch ((string?)parameters["name"])
    {
        case "echo":
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/message", ["params"] = new JsonObject { ["level"] = "warning", ["logger"] = "echo", ["data"] = "called" } });
            Text(id, arguments?.ToJsonString() ?? "none");
            break;
        case "env":
            Text(id, Environment.GetEnvironmentVariable((string)arguments!["name"]!) ?? "unset");
            break;
        case "slow":
            // Longer than the timeout in total, but never silent for that long.
            for (var step = 1; step <= 4; step++)
            {
                Thread.Sleep(400);
                if (parameters["_meta"]?["progressToken"] is { } token && arguments?["quiet"] is null)
                    Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/progress", ["params"] = new JsonObject { ["progressToken"] = token.DeepClone(), ["progress"] = step, ["total"] = 4 } });
            }
            Text(id, "done");
            break;
        case "grow":
            tools.Add(Tool("grown"));
            tools.RemoveAt(0);
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/tools/list_changed" });
            Text(id, "ok");
            break;
        case "die":
            Console.Error.WriteLine("out of memory");
            Environment.Exit(1);
            break;
        default:
            Reply(id, new JsonObject { ["resultType"] = "complete", ["content"] = new JsonArray(), ["isError"] = true });
            break;
    }
}

static JsonNode Tool(string name) => new JsonObject { ["name"] = name, ["description"] = $"The {name} tool", ["inputSchema"] = new JsonObject { ["type"] = "object" } };
static void Text(JsonNode id, string text) => Reply(id, new JsonObject { ["resultType"] = "complete", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) });
static void Reply(JsonNode id, JsonNode result) => Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });
static void Error(JsonNode id, int code, string message) => Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });
static void Send(JsonNode message)
{
    Console.Out.Write(message.ToJsonString() + "\n");
    Console.Out.Flush();
}
