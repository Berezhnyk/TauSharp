/// <summary>Summarizes with another model when the context is full. Set <c>"summaryModel": "provider/model"</c> in settings.json.</summary>
public class CustomCompaction : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.On<SessionBeforeCompactEvent>(async (e, ctx) =>
        {
            if ((string?)tau.GetSettings()["summaryModel"] is not { } key || key.Split('/', 2) is not [var provider, var id] || ctx.Models.Find(provider, id) is not { } model) return;
            var text = string.Join("\n\n", e.MessagesToSummarize.Select(m => m switch
            {
                UserMessage u => "User: " + u.Content.PlainText(), AssistantMessage a => "Assistant: " + a.Text, ToolResultMessage r => $"Result of {r.ToolName}: {r.Content.PlainText()}", _ => "",
            }).Where(t => t.Length > 0));
            var prompt = $"Summarize this conversation so that work can go on without it. Keep goals, decisions, changed files and open steps.\n\n{(e.PreviousSummary is { } p ? $"Earlier summary:\n{p}\n\n" : "")}{e.Instructions}\n\n{text}";
            var answer = await ctx.Models.Stream(model, [new UserMessage(prompt)], ct: e.Signal).Result;
            // Without a summary, the standard one is made.
            if (answer.ErrorMessage is { } error) ctx.UI.Notify($"{key} could not summarize: {error}", NotifyLevel.Warning);
            else { e.Summary = answer.Text; e.Usage = answer.Usage; }
        });
        return Task.CompletedTask;
    }
}
