/// <summary>A model that sends short questions to a small model and everything else to a large one.</summary>
public class Router : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterVirtualModel(new("router", "auto", "Small or large", (request, ctx) =>
        {
            var usable = ctx.Models.Available.Where(m => m.Type == "chat" && m.Provider != "router").OrderBy(m => m.Cost.Output).ToList();
            if (usable.Count == 0) throw new InvalidOperationException("Sign in to a provider first");
            var question = request.Messages.OfType<UserMessage>().LastOrDefault()?.Content.PlainText() ?? "";
            var large = question.Length > 200 || request.Messages.Count > 20;
            return Task.FromResult(new VirtualModelRoute(large ? usable[^1] : usable[usable.Count / 4]));
        }));
        return Task.CompletedTask;
    }
}
