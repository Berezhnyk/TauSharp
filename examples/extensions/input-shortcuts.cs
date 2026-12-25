/// <summary>Rewrites what you type: <c>?question</c> asks for a short answer, and <c>now</c> on its own is answered without a model.</summary>
public class InputShortcuts : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.On<InputEvent>((e, ctx) =>
        {
            if (e.Text.StartsWith('?')) e.Text = "Answer in one or two sentences: " + e.Text[1..].Trim();
            else if (e.Text == "now") { ctx.UI.Notify(DateTime.Now.ToString("f")); e.Handled = true; }
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }
}
