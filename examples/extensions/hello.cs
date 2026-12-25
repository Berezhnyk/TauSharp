/// <summary>The smallest useful extension: one tool.</summary>
public class Hello : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterTool(new()
        {
            Name = "hello", Description = "Greets someone by name", PromptSnippet = "Greet people",
            Parameters = S.Object(("name", S.String("Who to greet"), true)),
            Execute = (call, ctx, ct) => Task.FromResult(ToolResult.Text($"Hello, {call.Arguments["name"]}!")),
        });
        return Task.CompletedTask;
    }
}
