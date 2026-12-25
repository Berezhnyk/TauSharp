/// <summary>Keeps the write and edit tools away from some files. Shell commands can still change them.</summary>
public class ProtectedPaths : IExtension
{
    static readonly string[] Protected = [".env", ".git/", "node_modules/"];

    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.On<ToolCallEvent>((e, ctx) =>
        {
            if (e.ToolName is not ("write" or "edit") || (string?)e.Input["path"] is not { } path) return Task.CompletedTask;
            var full = Path.GetFullPath(path, ctx.Cwd).Replace('\\', '/');
            if (Protected.FirstOrDefault(p => full.Contains("/" + p) || full.EndsWith("/" + p.TrimEnd('/'))) is { } hit) e.Block($"{path} is protected by the rule \"{hit}\"");
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }
}
