/// <summary>A tool that gives a task to another agent with its own context, and returns only its answer.</summary>
public class Subagent : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterTool(new()
        {
            Name = "subagent", Description = "Gives a self-contained task to another agent, which can read files but not change them. It does not see this conversation. Returns its answer.",
            PromptSnippet = "Let another agent research something in a large code base", Parameters = S.Object(("task", S.String("Everything the agent needs to know"), true)),
            Execute = async (call, ctx, ct) =>
            {
                await using var agent = await tau.CreateAgentSessionAsync(new() { InMemory = true, Tools = ["read", "grep", "find", "ls"] }, ct);
                using var _ = agent.Subscribe(e => { if (e is ToolExecutionStartEvent t) call.OnUpdate(ToolResult.Text($"{t.ToolName} {t.Args.ToJsonString()}")); });
                await agent.PromptAsync((string)call.Arguments["task"]!, ct: ct);
                if (agent.LastError is { } error) throw new InvalidOperationException(error);
                var result = ToolResult.Text(agent.LastAssistantText ?? "(no answer)");
                result.Usage = agent.TotalUsage; // Counts toward this session's cost.
                return result;
            },
        });
        return Task.CompletedTask;
    }
}
