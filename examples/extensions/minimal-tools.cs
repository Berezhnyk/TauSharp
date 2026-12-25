/// <summary>Shows calls of the built-in tools on one line and hides their output until you expand it (ctrl+o).</summary>
public class MinimalTools : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterToolRenderer(name => name is not ("read" or "bash" or "grep" or "find" or "ls") ? null : new(
            Call: c => new Text(c.Theme.Fg("toolTitle", c.ToolName) + " " + c.Theme.Fg("dim", (string?)(c.Arguments["command"] ?? c.Arguments["pattern"] ?? c.Arguments["path"]) ?? ""), 0, 0),
            Result: c => c.Expanded || c.Result?.IsError == true ? null : new Text("", 0, 0)));
        return Task.CompletedTask;
    }
}
