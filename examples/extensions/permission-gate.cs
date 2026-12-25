using System.Text.RegularExpressions;

/// <summary>Asks before shell commands that can destroy something. Without a user interface they are blocked.</summary>
public class PermissionGate : IExtension
{
    static readonly Regex Dangerous = new(@"\brm\s+-\w*[rf]|\bsudo\b|\bgit\s+(push\s+.*--force|reset\s+--hard|clean\b)|Remove-Item\b.*-Recurse", RegexOptions.IgnoreCase);

    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.On<ToolCallEvent>(async (e, ctx) =>
        {
            if (e.ToolName is not ("bash" or "powershell") || (string?)e.Input["command"] is not { } command || !Dangerous.IsMatch(command)) return;
            if (!ctx.HasUI) e.Block("Dangerous command, and nobody is there to allow it");
            else if (!await ctx.UI.ConfirmAsync("Run this command?", command)) e.Block("The user did not allow this command");
        });
        return Task.CompletedTask;
    }
}
