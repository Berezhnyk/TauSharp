/// <summary>
/// A to-do list for the agent. The state is in the details of the tool results, so it follows the conversation: going back
/// in the session tree also goes back to the list as it was there.
/// </summary>
public class Todo : IExtension
{
    sealed record Item(string Text, bool Done);
    List<Item> _items = [];

    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterTool(new()
        {
            Name = "todo", Description = "Keeps a to-do list. Actions: list, add (needs text), toggle (needs number)", PromptSnippet = "Track the steps of longer work",
            Parameters = S.Object(("action", S.Enum(null, "list", "add", "toggle"), true), ("text", S.String(), false), ("number", S.Integer("Position in the list, from 1"), false)),
            ExecutionMode = ToolExecutionMode.Sequential,
            Execute = (call, ctx, ct) =>
            {
                switch ((string?)call.Arguments["action"])
                {
                    case "add": _items.Add(new((string?)call.Arguments["text"] ?? throw new ArgumentException("text is missing"), false)); break;
                    case "toggle":
                        var i = ((int?)call.Arguments["number"] ?? 0) - 1;
                        if (i < 0 || i >= _items.Count) throw new ArgumentException("There is no item with this number");
                        _items[i] = _items[i] with { Done = !_items[i].Done }; break;
                }
                Show(ctx);
                var details = new JsonArray([.. _items.Select(x => new JsonObject { ["text"] = x.Text, ["done"] = x.Done })]);
                return Task.FromResult(ToolResult.Text(_items.Count == 0 ? "The list is empty" : string.Join('\n', Lines()), details));
            },
            RenderResult = c => c.Result is null || c.Result.IsError ? null : new Text(string.Join('\n', _items.Select(x => x.Done ? c.Theme.Fg("success", "✓ ") + c.Theme.Fg("dim", x.Text) : "○ " + x.Text)), 0, 0),
        });
        tau.RegisterCommand("todos", new() { Description = "Show the agent's to-do list", Handler = (_, ctx) => { ctx.UI.Notify(_items.Count == 0 ? "The list is empty" : string.Join('\n', Lines())); return Task.CompletedTask; } });
        tau.On<SessionStartEvent>((_, ctx) => Restore(ctx));
        tau.On<SessionTreeEvent>((_, ctx) => Restore(ctx));
        return Task.CompletedTask;
    }

    IEnumerable<string> Lines() => _items.Select((x, i) => $"{i + 1}. [{(x.Done ? 'x' : ' ')}] {x.Text}");

    Task Restore(IExtensionContext ctx)
    {
        var last = ctx.Session.GetBranch().Select(e => e["message"] as JsonObject).LastOrDefault(m => (string?)m?["toolName"] == "todo" && m["details"] is JsonArray);
        _items = last?["details"]!.AsArray().Select(x => new Item((string)x!["text"]!, (bool)x["done"]!)).ToList() ?? [];
        Show(ctx);
        return Task.CompletedTask;
    }

    void Show(IExtensionContext ctx) => ctx.UI.SetStatus("todo", _items.Count == 0 ? null : $"{_items.Count(x => x.Done)}/{_items.Count} done");
}
